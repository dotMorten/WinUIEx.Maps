using Microsoft.Data.Sqlite;
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Geolocation;
using WinUIEx.Maps;

namespace MapSample.Providers;

// A source-layer name is independent of the filename, so adjacent files share a style.
internal sealed record GeoPackageTable(string Table, int MinZoom = 0, int FilterBelowZoom = 0,
    string? ClassColumn = null, ImmutableArray<int> Classes = default,
    ImmutableArray<string> LineAttributes = default,
    (string Column, Func<double, string> Classify)? PolygonBand = null);

internal sealed class GeoPackageTileLayer : TileLayerBase
{
    private readonly Func<TileRequest, CancellationToken, ValueTask> _readTile;
    private readonly Func<FeatureRequest, CancellationToken, ValueTask>? _readFeatures;
    private readonly string? _style;

    internal GeoPackageTileLayer(GeoPackageRasterSource source)
    {
        _readTile = source.ReadTile;
        Bounds = source.Bounds;
        TileSize = source.TileSize;
        MinSourceZoom = source.Levels.Keys.Min();
        MaxSourceZoom = source.Levels.Keys.Max();
    }

    internal GeoPackageTileLayer(ImmutableArray<GeoPackage> packages, string styleJson,
        Func<int, GeoPackage?>? overviewAtZoom = null)
    {
        if (packages.IsDefaultOrEmpty)
            throw new ArgumentException("Select at least one GeoPackage.", nameof(packages));
        ArgumentException.ThrowIfNullOrWhiteSpace(styleJson);
        _style = styleJson;
        var sources = new ConcurrentDictionary<string, GeoPackage>();
        foreach (var package in packages)
            package.RegisterSources(sources);
        _readFeatures = (request, token) => sources[request.Source].ReadFeatures(request, token);
        Bounds = new TileLayerBounds(packages.Min(p => p.Bounds.West), packages.Min(p => p.Bounds.South),
            packages.Max(p => p.Bounds.East), packages.Max(p => p.Bounds.North));
        _readTile = (request, token) =>
        {
            var builder = request.CreateVectorTileBuilder();
            if (overviewAtZoom?.Invoke(request.Zoom) is { } overview)
            {
                overview.RegisterSources(sources);
                overview.ReadTile(request, builder, token);
                return ValueTask.CompletedTask;
            }
            foreach (var package in packages)
            {
                token.ThrowIfCancellationRequested();
                package.ReadTile(request, builder, token);
            }
            return ValueTask.CompletedTask;
        };
    }

    protected override string? GetStyleJson() => _style;

    protected override Func<TileRequest, CancellationToken, ValueTask> CreateTileRequestHandler() => _readTile;
    protected override Func<FeatureRequest, CancellationToken, ValueTask>? CreateFeatureRequestHandler() => _readFeatures;
}

// Geographic or Web Mercator feature tables. Prefer the standard R-tree over the NGA index.
internal sealed class GeoPackage
{
    private const double Radius = 6378137;
    private sealed record Query(GeoPackageTable Layer, string Geometry, int Srs, string Sql, string Filter)
    {
        // Adjacent packages can have identical table names and row IDs.
        internal string Source { get; } = Guid.NewGuid().ToString("N");
    }
    private readonly ImmutableArray<Query> _queries;
    internal string Path { get; }
    internal TileLayerBounds Bounds { get; }

    private GeoPackage(string path, TileLayerBounds bounds, ImmutableArray<Query> queries)
    {
        Path = path;
        Bounds = bounds;
        _queries = queries;
    }

    internal static SqliteConnection Connect(string path) => new(new SqliteConnectionStringBuilder
    {
        DataSource = path,
        Mode = SqliteOpenMode.ReadOnly,
        Pooling = false,
    }.ToString());

    internal static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";

    internal static GeoPackage Open(string path, TileLayerBounds bounds,
        ImmutableArray<GeoPackageTable> layers, CancellationToken token)
    {
        using var db = Connect(path);
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA trusted_schema = OFF";
        command.ExecuteNonQuery();
        var queries = ImmutableArray.CreateBuilder<Query>();
        foreach (var layer in layers)
        {
            token.ThrowIfCancellationRequested();
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$table", layer.Table);
            command.CommandText = """
                SELECT column_name, srs_id FROM gpkg_geometry_columns
                WHERE table_name = $table COLLATE NOCASE AND srs_id IN (4269, 4326, 3857)
                  AND geometry_type_name IN ('POINT', 'LINESTRING', 'POLYGON', 'MULTIPOINT',
                      'MULTILINESTRING', 'MULTIPOLYGON', 'GEOMETRYCOLLECTION', 'GEOMETRY', 'MULTICURVE')
                """;
            string geometry;
            int srs;
            using (var metadata = command.ExecuteReader())
            {
                if (!metadata.Read())
                    continue;
                geometry = metadata.GetString(0);
                srs = metadata.GetInt32(1);
            }
            string index = $"rtree_{layer.Table}_{geometry}";
            string table = Quote(layer.Table);
            string column = Quote(geometry);
            string fields = $"f.rowid, f.{column}";
            if (!layer.LineAttributes.IsDefaultOrEmpty)
                foreach (string name in layer.LineAttributes)
                    fields += $", f.{Quote(name)}";
            if (layer.PolygonBand is { } band)
                fields += $", f.{Quote(band.Column)}";
            command.Parameters.AddWithValue("$index", index);
            command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name=$index COLLATE NOCASE";
            string sql;
            if (command.ExecuteScalar() is not null)
            {
                sql = $"""
                    SELECT {fields} FROM {Quote(index)} AS r CROSS JOIN {table} AS f ON f.rowid = r.id
                    WHERE r.minx <= $east AND r.maxx >= $west AND r.miny <= $north AND r.maxy >= $south
                    """;
            }
            else
            {
                command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='nga_geometry_index'";
                bool hasNga = command.ExecuteScalar() is not null;
                command.CommandText = "SELECT 1 FROM nga_geometry_index WHERE table_name=$table LIMIT 1";
                if (hasNga && command.ExecuteScalar() is not null)
                {
                    sql = $"""
                        SELECT {fields} FROM nga_geometry_index AS r CROSS JOIN {table} AS f ON f.rowid = r.geom_id
                        WHERE r.table_name=$table AND r.min_x <= $east AND r.max_x >= $west
                          AND r.min_y <= $north AND r.max_y >= $south
                        """;
                }
                else
                {
                    // Permit tiny unindexed datasets, never a full scan of a large package per tile.
                    command.CommandText = $"SELECT count(*) > 64 OR sum(n) > 262144 FROM (SELECT length({column}) n FROM {table} LIMIT 65)";
                    if (command.ExecuteScalar() is 1L)
                        throw new InvalidDataException("Large feature tables require a spatial index.");
                    sql = $"SELECT {fields} FROM {table} AS f WHERE f.{column} IS NOT NULL";
                }
            }
            string filter = "";
            if (layer.ClassColumn is not null && !layer.Classes.IsDefaultOrEmpty)
                filter = $" AND f.{Quote(layer.ClassColumn)} IN ({string.Join(",", layer.Classes)})";
            // Validate each configured index and column before replacing a working layer.
            command.CommandText = sql + filter + " LIMIT 0";
            command.Prepare();
            queries.Add(new(layer, geometry, srs, sql, filter));
        }
        if (queries.Count == 0)
            throw new InvalidDataException("No supported feature tables found in the GeoPackage.");
        return new(path, bounds, queries.ToImmutable());
    }

    internal void ReadTile(TileRequest request, VectorTileBuilder builder, CancellationToken token)
    {
        var area = request.Bounds;
        if (Bounds.West >= area.East || Bounds.East <= area.West ||
            Bounds.South >= area.North || Bounds.North <= area.South)
            return;
        using var db = Connect(Path);
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA trusted_schema = OFF";
        command.ExecuteNonQuery();
        var west = command.Parameters.Add("$west", SqliteType.Real);
        var east = command.Parameters.Add("$east", SqliteType.Real);
        var north = command.Parameters.Add("$north", SqliteType.Real);
        var south = command.Parameters.Add("$south", SqliteType.Real);
        var table = command.Parameters.Add("$table", SqliteType.Text);
        bool? projected = null;
        foreach (var query in _queries)
        {
            token.ThrowIfCancellationRequested();
            if (request.Zoom < query.Layer.MinZoom)
                continue;
            bool mercator = query.Srs == 3857;
            if (projected != mercator)
            {
                projected = mercator;
                west.Value = mercator ? Radius * area.West * Math.PI / 180 : area.West;
                east.Value = mercator ? Radius * area.East * Math.PI / 180 : area.East;
                north.Value = mercator ? ProjectY(area.North) : area.North;
                south.Value = mercator ? ProjectY(area.South) : area.South;
            }
            table.Value = query.Layer.Table;
            command.CommandText = request.Zoom < query.Layer.FilterBelowZoom
                ? query.Sql + query.Filter : query.Sql;
            using var reader = command.ExecuteReader();
            var attributes = new KeyValuePair<string, string>[reader.FieldCount - (query.Layer.PolygonBand.HasValue ? 3 : 2)];
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                if (reader.IsDBNull(1))
                    continue;
                for (int i = 0; i < attributes.Length; i++)
                    attributes[i] = new(query.Layer.LineAttributes[i], reader.IsDBNull(i + 2) ? "" :
                        reader.GetFieldType(i + 2) == typeof(double)
                            ? reader.GetDouble(i + 2).ToString(CultureInfo.InvariantCulture)
                            : reader.GetString(i + 2).Trim());
                string polygonLayer = query.Layer.PolygonBand is { } band && !reader.IsDBNull(attributes.Length + 2)
                    ? band.Classify(reader.GetDouble(attributes.Length + 2)) : query.Layer.Table;
                var id = new TileFeatureId(reader.GetInt64(0), query.Source);
                using var data = new BinaryReader(reader.GetStream(1));
                ReadGeometry(data, query, new(builder, id), attributes, polygonLayer, token);
            }
        }
    }

    private static double ProjectY(double latitude) => Radius * Math.Asinh(Math.Tan(latitude * Math.PI / 180));

    internal void RegisterSources(ConcurrentDictionary<string, GeoPackage> sources)
    {
        foreach (var query in _queries)
            sources.TryAdd(query.Source, this);
    }

    internal ValueTask ReadFeatures(FeatureRequest request, CancellationToken token)
    {
        var query = _queries.Single(q => q.Source == request.Source);
        using var db = Connect(Path);
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA trusted_schema = OFF";
        command.ExecuteNonQuery();
        foreach (var ids in request.Ids.Chunk(900))
        {
            token.ThrowIfCancellationRequested();
            command.Parameters.Clear();
            var parameters = new string[ids.Length];
            for (int i = 0; i < ids.Length; i++)
            {
                parameters[i] = $"$id{i}";
                command.Parameters.AddWithValue(parameters[i], ids[i]);
            }
            command.CommandText = $"SELECT rowid, * FROM {Quote(query.Layer.Table)} WHERE rowid IN ({string.Join(",", parameters)})";
            using var reader = command.ExecuteReader();
            int geometry = reader.GetOrdinal(query.Geometry);
            var missing = new HashSet<long>(ids);
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                long id = reader.GetInt64(0);
                var attributes = new Dictionary<string, object?>(StringComparer.Ordinal);
                for (int i = 1; i < reader.FieldCount; i++)
                    if (i != geometry)
                        attributes.Add(reader.GetName(i), reader.IsDBNull(i) ? null : reader.GetValue(i));
                MapGeometry? shape = null;
                if (!reader.IsDBNull(geometry))
                {
                    using var data = new BinaryReader(reader.GetStream(geometry));
                    FeatureGeometryWriter writer = new();
                    ReadGeometry(data, query, writer, [], query.Layer.Table, token);
                    shape = writer.Build();
                }
                request.SetFeature(id, new(shape, attributes));
                missing.Remove(id);
            }
            foreach (long id in missing)
                request.SetFeature(id, null);
        }
        return ValueTask.CompletedTask;
    }

    private static void ReadGeometry(BinaryReader data, Query query, FeatureGeometryWriter builder,
        KeyValuePair<string, string>[] attributes, string polygonLayer, CancellationToken token)
    {
        string table = query.Layer.Table;
        if (data.ReadUInt16() != 0x5047 || data.ReadByte() != 0)
            throw new InvalidDataException("Invalid GeoPackage geometry.");
        byte flags = data.ReadByte();
        if (ReadUInt32((flags & 1) != 0) != query.Srs)
            throw new InvalidDataException("Geometry and table coordinate systems differ.");
        if ((flags & 16) != 0)
            return;
        int envelope = ((flags >> 1) & 7) switch
        {
            0 => 0, 1 => 32, 2 or 3 => 48, 4 => 64,
            _ => throw new InvalidDataException("Invalid GeoPackage envelope."),
        };
        data.BaseStream.Seek(envelope, SeekOrigin.Current);
        ReadWkb(0, 0);

        uint ReadUInt32(bool little) => little ? data.ReadUInt32() : BinaryPrimitives.ReverseEndianness(data.ReadUInt32());
        double ReadDouble(bool little) => little ? data.ReadDouble() :
            BitConverter.Int64BitsToDouble(BinaryPrimitives.ReverseEndianness(data.ReadInt64()));

        BasicGeoposition ReadPosition(uint type, bool little)
        {
            token.ThrowIfCancellationRequested();
            double x = ReadDouble(little), y = ReadDouble(little);
            if (query.Srs == 3857)
            {
                x = x / Radius * 180 / Math.PI;
                y = Math.Atan(Math.Sinh(y / Radius)) * 180 / Math.PI;
            }
            double altitude = type is >= 1000 and < 2000 or >= 3000 ? ReadDouble(little) : 0;
            if (type >= 2000)
                data.ReadDouble(); // M
            return new BasicGeoposition { Longitude = x, Latitude = y, Altitude = altitude };
        }

        void ReadWkb(uint expected, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (depth > 16)
                throw new InvalidDataException("Geometry collection nesting is too deep.");
            // Each child WKB has its own byte order, independent of the GeoPackage header.
            bool little = data.ReadByte() switch
            {
                0 => false, 1 => true, _ => throw new InvalidDataException("Invalid WKB byte order."),
            };
            uint type = ReadUInt32(little);
            uint kind = type % 1000;
            // MultiCurve with straight LineString children has the same layout as MultiLineString.
            if (kind == 11 && type <= 3011)
            {
                kind = 5;
                type -= 6;
            }
            if (type > 3007 || kind is < 1 or > 7 || (expected != 0 && kind != expected))
                throw new InvalidDataException("Invalid or unsupported WKB geometry.");
            if (kind == 1)
            {
                var point = ReadPosition(type, little);
                if (!double.IsNaN(point.Longitude) || !double.IsNaN(point.Latitude))
                    builder.AddPoint(table, point);
                return;
            }
            uint count = ReadUInt32(little);
            if (count == 0)
                return;
            if (kind >= 4)
            {
                for (uint i = 0; i < count; i++)
                    ReadWkb(kind == 7 ? 0 : kind - 3, depth + 1);
                return;
            }
            if (kind == 3)
            {
                const int maximumPoints = 500_000;
                if (count > maximumPoints / 4)
                    throw new InvalidDataException("Too many polygon rings.");
                var rings = new ReadOnlyMemory<BasicGeoposition>[count];
                int remaining = maximumPoints;
                for (int i = 0; i < rings.Length; i++)
                {
                    uint size = ReadUInt32(little);
                    if (size < 4 || size > remaining)
                        throw new InvalidDataException("Invalid polygon ring size.");
                    remaining -= (int)size;
                    var ring = new BasicGeoposition[size];
                    for (int j = 0; j < ring.Length; j++)
                        ring[j] = ReadPosition(type, little);
                    rings[i] = ring;
                }
                builder.AddPolygon(polygonLayer, rings);
                return;
            }
            if (count == 1)
                throw new InvalidDataException("Expected a line geometry.");

            if (!builder.IsTile)
            {
                if (count > (data.BaseStream.Length - data.BaseStream.Position) / 16)
                    throw new InvalidDataException("Truncated line geometry.");
                var path = new BasicGeoposition[checked((int)count)];
                for (int i = 0; i < path.Length; i++)
                    path[i] = ReadPosition(type, little);
                builder.AddLine(table, path, attributes);
                return;
            }

            // Bound temporary storage even for a single very long feature.
            var points = ArrayPool<BasicGeoposition>.Shared.Rent((int)Math.Min(count, 4096));
            try
            {
                int used = 0;
                for (uint i = 0; i < count; i++)
                {
                    points[used++] = ReadPosition(type, little);
                    if (used == points.Length)
                    {
                        builder.AddLine(table, points.AsSpan(0, used), attributes);
                        points[0] = points[used - 1];
                        used = 1;
                    }
                }
                if (used > 1)
                    builder.AddLine(table, points.AsSpan(0, used), attributes);
            }
            finally
            {
                ArrayPool<BasicGeoposition>.Shared.Return(points);
            }
        }
    }
}
