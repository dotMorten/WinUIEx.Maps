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

namespace WinUIEx.Maps.Extras;

/// <summary>Visits one indexed row. The GeoPackage geometry blob and attribute spans
/// are borrowed only for this call. Attributes follow the selected column order.</summary>
public delegate void GeoPackageFeatureVisitor(string table, long id, ReadOnlySpan<byte> geometry,
    ReadOnlySpan<KeyValuePair<string, string>> attributes);

/// <summary>Derives a style attribute from one column. The transform receives a trimmed invariant
/// string (empty for SQL null) and must be safe to call concurrently on worker threads.</summary>
public sealed record GeoPackageComputedAttribute(string Name, string Column, Func<string, string> Transform);

/// <summary>Configures which features and attributes to read from a GeoPackage feature table.</summary>
/// <param name="Table">Table name, also used as the style's source-layer name.</param>
/// <param name="MinZoom">First source zoom at which to query the table.</param>
/// <param name="FilterBelowZoom">Exclusive upper source zoom for the class filter.</param>
/// <param name="ClassColumn">Column containing the integer feature class.</param>
/// <param name="Classes">Class values to include while the filter is active.</param>
/// <param name="Attributes">Columns to expose as string properties on rendered points, lines and polygons.</param>
/// <param name="PolygonBand">Numeric column and thread-safe function mapping its values to polygon source-layer names.</param>
public sealed record GeoPackageTable(string Table, int MinZoom = 0, int FilterBelowZoom = 0,
    string? ClassColumn = null, ImmutableArray<int> Classes = default,
    ImmutableArray<string> Attributes = default,
    (string Column, Func<double, string> Classify)? PolygonBand = null)
{
    /// <summary>Skip indexed shapes smaller than this many tile pixels in both dimensions.
    /// Leave at zero for points and mixed geometry.</summary>
    public double MinimumSize { get; init; }

    /// <summary>Style attributes appended after <see cref="Attributes"/>. Source columns are not
    /// exposed unless separately selected. Original feature lookup is unaffected.</summary>
    public ImmutableArray<GeoPackageComputedAttribute> ComputedAttributes { get; init; } = [];
}

/// <summary>GeoPackage contents and an optional selection of tables for rendering.</summary>
/// <remarks>
/// <para><see cref="FeatureTables"/> and <see cref="RasterTables"/> list all tables declared in
/// <c>gpkg_contents</c>. Listing them does not load tiles or validate projection and grid support.
/// <see cref="SelectTables"/> validates a selection and returns a new source without changing the
/// catalog. Feature tables support EPSG:4326, 4269 and 3857, and local IDs whose WKT declares
/// OGC CRS84 (longitude, latitude).</para>
/// <para>Opening a GeoPackage does not build spatial indexes. On a worker thread, open the
/// catalog and build any missing indexes before selecting feature tables for rendering:</para>
/// <code language="csharp">
/// var catalog = GeoPackageSource.Open(path, token: cancellationToken);
/// if (!catalog.HasIndex)
/// {
///     catalog.BuildIndex(progress, cancellationToken);
/// }
///
/// var source = catalog.SelectTables(tables, token: cancellationToken);
/// </code>
/// <para>The reader prefers a GeoPackage R-tree and falls back to the NGA geometry index.
/// <see cref="BuildIndex"/> creates missing R-trees in a separate file in local application
/// data without modifying the GeoPackage. Subsequent opens reuse this file while the source remains
/// unchanged. Without a spatial index, selecting a feature table with more than 64 rows or more
/// than 256 KiB of geometry throws <see cref="InvalidDataException"/> to avoid scanning the entire
/// table for each tile. Raster tables do not require a spatial index.</para>
/// <para>Select only the attributes needed for styling. Feature lookup retrieves full attributes
/// and original geometry on demand in batches by file, table and row ID. For custom tile processing,
/// <see cref="ReadTileFeatures"/> provides the original geometry blobs and selected attributes.
/// Copy any spans needed after the callback returns.</para>
/// </remarks>
public sealed partial class GeoPackageSource : IVectorFeatureSource
{
    private const double Radius = 6378137;
    private sealed record Query(GeoPackageTable Layer, string Geometry, int Srs, string Sql, string FilteredSql,
        ImmutableArray<string> Fields)
    {
        // Adjacent packages can have identical table names and row IDs.
        internal string Source { get; } = Guid.NewGuid().ToString("N");
    }
    private readonly ImmutableArray<Query> _queries;
    private readonly int _minZoom;
    private readonly string? _attachedIndex;
    /// <summary>Gets the file path supplied when opening the GeoPackage.</summary>
    public string Path { get; }
    /// <summary>All feature tables declared in gpkg_contents, including unselected tables.</summary>
    public ImmutableArray<string> FeatureTables { get; }
    /// <summary>All tile tables declared in gpkg_contents. Grid compatibility is checked on selection.</summary>
    public ImmutableArray<string> RasterTables { get; }
    internal TileLayerBounds Bounds { get; }
    /// <inheritdoc/>
    public IEnumerable<(string Layer, ImmutableArray<string> Fields)> StyleLayers =>
        _queries.Select(q => (q.Layer.Table, q.Fields));
    TileLayerBounds IVectorFeatureSource.Bounds => Bounds;
    internal GeoPackageRasterTable? Raster { get; }

    private GeoPackageSource(string path, ImmutableArray<string> featureTables, ImmutableArray<string> rasterTables,
        TileLayerBounds bounds, ImmutableArray<Query> queries, GeoPackageRasterTable? raster,
        string? attachedIndex)
    {
        Path = path;
        FeatureTables = featureTables;
        RasterTables = rasterTables;
        Bounds = bounds;
        _queries = queries;
        _minZoom = queries.IsEmpty ? int.MaxValue : queries.Min(query => query.Layer.MinZoom);
        Raster = raster;
        _attachedIndex = attachedIndex;
    }

    internal static SqliteConnection Connect(string path) => new(new SqliteConnectionStringBuilder
    {
        DataSource = path,
        Mode = SqliteOpenMode.ReadOnly,
        Pooling = false,
    }.ToString());

    internal static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";

    /// <summary>
    /// Opens a GeoPackage on a worker thread. If you know the table names, supply
    /// <paramref name="layers"/> or <paramref name="rasterTable"/> to prepare them for rendering.
    /// Otherwise, call <c>Open(path)</c> to read only the catalog, inspect <see cref="FeatureTables"/>
    /// and <see cref="RasterTables"/>, then call <see cref="SelectTables"/>.
    /// </summary>
    public static GeoPackageSource Open(string path, TileLayerBounds? bounds = null,
        ImmutableArray<GeoPackageTable> layers = default, string? rasterTable = null, CancellationToken token = default)
        => OpenCore(path, null, bounds, layers, rasterTable, token);

    /// <summary>
    /// Returns a new source prepared to render the feature tables or raster table you chose
    /// after inspecting the catalog. The original source is unchanged. Skip this step if you
    /// already selected the tables in <see cref="Open"/>.
    /// </summary>
    /// <remarks>Call on a worker thread. Bounds apply to features; raster bounds come from the tile matrix.</remarks>
    public GeoPackageSource SelectTables(ImmutableArray<GeoPackageTable> layers = default, string? rasterTable = null,
        TileLayerBounds? bounds = null, CancellationToken token = default)
    {
        if (layers.IsDefaultOrEmpty && string.IsNullOrWhiteSpace(rasterTable))
            throw new ArgumentException("Select at least one feature or raster table.");
        return OpenCore(Path, this, bounds ?? Bounds, layers, rasterTable, token);
    }

    private static GeoPackageSource OpenCore(string path, GeoPackageSource? catalog, TileLayerBounds? bounds,
        ImmutableArray<GeoPackageTable> layers, string? rasterTable, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var db = Connect(path);
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA trusted_schema = OFF";
        command.ExecuteNonQuery();
        ImmutableArray<string> featureTables, rasterTables;
        if (catalog is null)
        {
            var features = ImmutableArray.CreateBuilder<string>();
            var rasters = ImmutableArray.CreateBuilder<string>();
            command.CommandText = """
                SELECT table_name, data_type FROM gpkg_contents
                WHERE data_type IN ('features', 'tiles') ORDER BY table_name
                """;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                var tables = reader.GetString(1) == "features" ? features : rasters;
                tables.Add(reader.GetString(0));
            }
            featureTables = features.ToImmutable();
            rasterTables = rasters.ToImmutable();
        }
        else
        {
            featureTables = catalog.FeatureTables;
            rasterTables = catalog.RasterTables;
        }
        var queries = ImmutableArray.CreateBuilder<Query>();
        string? attachedIndex = null;
        foreach (var layer in layers.IsDefault ? ImmutableArray<GeoPackageTable>.Empty : layers)
        {
            token.ThrowIfCancellationRequested();
            if (!featureTables.Contains(layer.Table, StringComparer.OrdinalIgnoreCase))
                continue;
            if (GetTableInfo(db, layer.Table) is not { } info)
                continue;
            var (geometry, srs, kind) = info;
            string index = $"rtree_{layer.Table}_{geometry}";
            string table = Quote(layer.Table);
            string column = Quote(geometry);
            string fields = $"f.rowid, f.{column}";
            if (!layer.Attributes.IsDefaultOrEmpty)
                foreach (string name in layer.Attributes)
                    fields += $", f.{Quote(name)}";
            var names = layer.Attributes.IsDefault ? ImmutableArray<string>.Empty : layer.Attributes;
            if (!layer.ComputedAttributes.IsDefaultOrEmpty)
            {
                var selected = names.ToBuilder();
                foreach (var attribute in layer.ComputedAttributes)
                {
                    ArgumentNullException.ThrowIfNull(attribute);
                    ArgumentException.ThrowIfNullOrWhiteSpace(attribute.Name);
                    ArgumentException.ThrowIfNullOrWhiteSpace(attribute.Column);
                    ArgumentNullException.ThrowIfNull(attribute.Transform);
                    if (selected.Contains(attribute.Name, StringComparer.OrdinalIgnoreCase))
                        throw new ArgumentException($"Duplicate style attribute '{attribute.Name}'.", nameof(layers));
                    fields += $", f.{Quote(attribute.Column)}";
                    selected.Add(attribute.Name);
                }
                names = selected.ToImmutable();
            }
            if (layer.PolygonBand is { } band)
                fields += $", f.{Quote(band.Column)}";
            if (kind == IndexKind.None && attachedIndex is null)
            {
                var candidate = GetIndexPath(path);
                if (File.Exists(candidate))
                {
                    AttachIndex(db, candidate);
                    attachedIndex = candidate;
                }
            }
            string sql;
            if (!double.IsFinite(layer.MinimumSize) || layer.MinimumSize < 0)
                throw new ArgumentOutOfRangeException(nameof(layers), "Minimum size must be finite and nonnegative.");
            if (kind == IndexKind.RTree || (kind == IndexKind.None && attachedIndex is not null))
            {
                var schema = kind == IndexKind.RTree ? "main" : "spatial";
                sql = $"""
                    SELECT {fields} FROM {schema}.{Quote(index)} AS r CROSS JOIN main.{table} AS f ON f.rowid = r.id
                    WHERE r.minx <= $east AND r.maxx >= $west AND r.miny <= $north AND r.maxy >= $south
                    """;
                if (layer.MinimumSize > 0)
                    sql += " AND (r.maxx-r.minx >= $size OR r.maxy-r.miny >= $size)";
            }
            else if (kind == IndexKind.Nga)
            {
                sql = $"""
                    SELECT {fields} FROM main.nga_geometry_index AS r CROSS JOIN main.{table} AS f ON f.rowid = r.geom_id
                    WHERE r.table_name=$table AND r.min_x <= $east AND r.max_x >= $west
                      AND r.min_y <= $north AND r.max_y >= $south
                    """;
                if (layer.MinimumSize > 0)
                    sql += " AND (r.max_x-r.min_x >= $size OR r.max_y-r.min_y >= $size)";
            }
            else
            {
                // Permit tiny unindexed datasets, never a full scan of a large package per tile.
                command.CommandText = $"SELECT count(*) > 64 OR sum(n) > 262144 FROM (SELECT length({column}) n FROM {table} LIMIT 65)";
                if (command.ExecuteScalar() is 1L)
                    throw new InvalidDataException("Large feature tables require a spatial index. Open the catalog and call BuildIndex before SelectTables.");
                sql = $"SELECT {fields} FROM {table} AS f WHERE f.{column} IS NOT NULL";
            }
            string filter = "";
            if (layer.ClassColumn is not null && !layer.Classes.IsDefaultOrEmpty)
                filter = $" AND f.{Quote(layer.ClassColumn)} IN ({string.Join(",", layer.Classes)})";
            // Validate each configured index and column before replacing a working layer.
            string filteredSql = sql + filter;
            command.CommandText = filteredSql + " LIMIT 0";
            command.Prepare();
            queries.Add(new(layer, geometry, srs, sql, filteredSql, names));
        }
        if (!layers.IsDefaultOrEmpty && queries.Count == 0)
            throw new InvalidDataException("No supported feature tables found in the GeoPackage.");
        var raster = rasterTable is null ? null : GeoPackageRasterTable.Open(db, path, rasterTable, token);
        return new(path, featureTables, rasterTables, bounds ?? TileLayerBounds.World, queries.ToImmutable(), raster,
            attachedIndex);
    }

    /// <summary>Returns up to 200 distinct style strings for a feature table column, including empty
    /// strings for nulls. Pass NextAfter as after for the next page until it is null. Call on a worker.</summary>
    public (ImmutableArray<string> Values, string? NextAfter) GetUniqueValues(string layer, string field,
        string? after = null, CancellationToken token = default) =>
        ReadUniqueValues(layer, field, null, null, after, token);

    /// <summary>Gets distinct values for a logical subset of a table. The predicate receives
    /// the normalized style string for the filter column before deduplication and paging.</summary>
    public (ImmutableArray<string> Values, string? NextAfter) GetUniqueValues(string layer, string field,
        string filterColumn, Func<string, bool> include, string? after = null, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filterColumn);
        ArgumentNullException.ThrowIfNull(include);
        return ReadUniqueValues(layer, field, filterColumn, include, after, token);
    }

    private (ImmutableArray<string> Values, string? NextAfter) ReadUniqueValues(string layer, string field,
        string? filterColumn, Func<string, bool>? include, string? after, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!FeatureTables.Contains(layer, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("Unknown feature table.", nameof(layer));
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        var computed = _queries.FirstOrDefault(q => string.Equals(q.Layer.Table, layer,
            StringComparison.OrdinalIgnoreCase))?.Layer.ComputedAttributes ?? [];
        GeoPackageComputedAttribute? Resolve(string name) => computed.IsDefaultOrEmpty ? null :
            computed.FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase));
        var attribute = Resolve(field);
        field = attribute?.Column ?? field;
        using var db = Connect(Path);
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA trusted_schema = OFF";
        command.ExecuteNonQuery();
        command.CommandText = """
            SELECT 1 FROM pragma_table_info($table) AS p
            WHERE p.name=$field COLLATE NOCASE AND upper(p.type) <> 'BLOB'
              AND NOT EXISTS (SELECT 1 FROM gpkg_geometry_columns
                              WHERE table_name=$table COLLATE NOCASE AND column_name=p.name COLLATE NOCASE)
            """;
        command.Parameters.AddWithValue("$table", layer);
        var column = command.Parameters.AddWithValue("$field", field);
        if (command.ExecuteScalar() is null)
            throw new ArgumentException("Expected a non-geometry attribute column.", nameof(field));

        static string StyleValue(object? value, GeoPackageComputedAttribute? attribute)
        {
            string text = Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim() ?? "";
            return attribute is null ? text : attribute.Transform(text);
        }
        string filter = "";
        if (include is not null && filterColumn is not null)
        {
            var filterAttribute = Resolve(filterColumn);
            filterColumn = filterAttribute?.Column ?? filterColumn;
            column.Value = filterColumn;
            if (command.ExecuteScalar() is null)
                throw new ArgumentException("Expected a non-geometry attribute column.", nameof(filterColumn));
            db.CreateFunction("include_row", (object? value) => include(StyleValue(value, filterAttribute)));
            filter = $" AND include_row(f.{Quote(filterColumn)})";
        }
        db.CreateFunction<object?, string>("style_value", value => StyleValue(value, attribute), isDeterministic: true);
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$after", (object?)after ?? DBNull.Value);
        command.CommandText = $"""
            SELECT DISTINCT style_value(f.{Quote(field)}) AS item FROM {Quote(layer)} AS f
            WHERE ($after IS NULL OR style_value(f.{Quote(field)}) > $after){filter}
            ORDER BY item LIMIT {IVectorFeatureSource.PageSize + 1}
            """;
        using var interrupt = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle));
        try
        {
            token.ThrowIfCancellationRequested();
            using var reader = command.ExecuteReader();
            var values = ImmutableArray.CreateBuilder<string>();
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                if (values.Count == IVectorFeatureSource.PageSize)
                    return (values.ToImmutable(), values[^1]);
                values.Add(reader.GetString(0));
            }
            return (values.ToImmutable(), null);
        }
        catch (SqliteException) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
    }

    /// <summary>Visits selected feature rows intersecting a tile for custom geometry processing.
    /// Call on a worker. The optional predicate runs once per eligible table before querying it.</summary>
    public void ReadTileFeatures(TileRequest request, GeoPackageFeatureVisitor visitor,
        Func<string, bool>? includeTable = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(visitor);
        ReadRows(request, null, visitor, includeTable, token);
    }

    void IVectorFeatureSource.ReadTile(TileRequest request, VectorTileBuilder builder, CancellationToken token) =>
        ReadRows(request, builder, null, null, token);

    internal void ReadTile(TileRequest request, VectorTileBuilder builder, GeoPackageLayer.PolygonRules optimizePolygon, CancellationToken token) =>
        ReadRows(request, builder, null, null, token, optimizePolygon);

    private void ReadRows(TileRequest request, VectorTileBuilder? builder, GeoPackageFeatureVisitor? visitor,
        Func<string, bool>? includeTable, CancellationToken token, GeoPackageLayer.PolygonRules? optimizePolygon = null)
    {
        token.ThrowIfCancellationRequested();
        var area = request.Bounds;
        if (request.Zoom < _minZoom)
            return;
        using var db = Connect(Path);
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA trusted_schema = OFF";
        command.ExecuteNonQuery();
        if (_attachedIndex is not null)
        {
            if (_attachedIndex != GetIndexPath(Path))
                throw new InvalidDataException("The GeoPackage changed. Reopen it and rebuild its index.");
            AttachIndex(db, _attachedIndex);
        }
        var west = command.Parameters.Add("$west", SqliteType.Real);
        var east = command.Parameters.Add("$east", SqliteType.Real);
        var north = command.Parameters.Add("$north", SqliteType.Real);
        var south = command.Parameters.Add("$south", SqliteType.Real);
        var table = command.Parameters.Add("$table", SqliteType.Text);
        var size = command.Parameters.Add("$size", SqliteType.Real);
        bool? projected = null;
        foreach (var query in _queries)
        {
            token.ThrowIfCancellationRequested();
            if (request.Zoom < query.Layer.MinZoom || includeTable?.Invoke(query.Layer.Table) == false)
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
            size.Value = query.Layer.MinimumSize * (mercator ? request.Resolution : (area.East - area.West) / request.TileSize);
            command.CommandText = request.Zoom < query.Layer.FilterBelowZoom
                ? query.FilteredSql : query.Sql;
            using var reader = command.ExecuteReader();
            var attributes = new KeyValuePair<string, string>[query.Fields.Length];
            int directCount = query.Layer.Attributes.IsDefault ? 0 : query.Layer.Attributes.Length;
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                if (reader.IsDBNull(1))
                    continue;
                for (int i = 0; i < attributes.Length; i++)
                {
                    string text = reader.IsDBNull(i + 2) ? "" :
                        reader.GetFieldType(i + 2) == typeof(double)
                            ? reader.GetDouble(i + 2).ToString(CultureInfo.InvariantCulture)
                            : reader.GetString(i + 2).Trim();
                    if (i >= directCount)
                        text = query.Layer.ComputedAttributes[i - directCount].Transform(text);
                    attributes[i] = new(query.Fields[i], text);
                }
                if (visitor is not null)
                {
                    visitor(query.Layer.Table, reader.GetInt64(0), SQLitePCL.raw.sqlite3_column_blob(reader.Handle, 1), attributes);
                    continue;
                }
                string polygonLayer = query.Layer.PolygonBand is { } band && !reader.IsDBNull(attributes.Length + 2)
                    ? band.Classify(reader.GetDouble(attributes.Length + 2)) : query.Layer.Table;
                var id = new TileFeatureId(reader.GetInt64(0), query.Source);
                ReadGeometry(reader, 1, query, new(builder!, id), attributes, polygonLayer, token, request, optimizePolygon);
            }
        }
    }

    private static double ProjectY(double latitude) => Radius * Math.Asinh(Math.Tan(latitude * Math.PI / 180));

    void IVectorFeatureSource.RegisterSources(ConcurrentDictionary<string, IVectorFeatureSource> sources)
    {
        if (_queries.IsEmpty)
            throw new ArgumentException("Select feature tables when opening a vector source.");
        foreach (var query in _queries)
            sources.TryAdd(query.Source, this);
    }

    ValueTask IVectorFeatureSource.ReadFeatures(FeatureRequest request, CancellationToken token)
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
                    FeatureGeometryWriter writer = new();
                    ReadGeometry(reader, geometry, query, writer, [], query.Layer.Table, token);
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

    private ref struct GeometryReader(ReadOnlySpan<byte> bytes)
    {
        private ReadOnlySpan<byte> _remaining = bytes;
        internal int Remaining => _remaining.Length;

        internal ReadOnlySpan<byte> Take(int length)
        {
            if (length > _remaining.Length)
                throw new InvalidDataException("Truncated GeoPackage geometry.");
            var value = _remaining[..length];
            _remaining = _remaining[length..];
            return value;
        }

        internal byte ReadByte() => Take(1)[0];
        internal uint ReadUInt32(bool little) => little
            ? BinaryPrimitives.ReadUInt32LittleEndian(Take(4)) : BinaryPrimitives.ReadUInt32BigEndian(Take(4));
        internal double ReadDouble(bool little) => little
            ? BinaryPrimitives.ReadDoubleLittleEndian(Take(8)) : BinaryPrimitives.ReadDoubleBigEndian(Take(8));

        internal bool ReadHeader(int srs, out bool little, out int envelope)
        {
            if (!Take(2).SequenceEqual("GP"u8) || ReadByte() != 0)
                throw new InvalidDataException("Invalid GeoPackage geometry.");
            byte flags = ReadByte();
            little = (flags & 1) != 0;
            if (ReadUInt32(little) != srs)
                throw new InvalidDataException("Geometry and table coordinate systems differ.");
            envelope = ((flags >> 1) & 7) switch
            {
                0 => 0, 1 => 32, 2 or 3 => 48, 4 => 64,
                _ => throw new InvalidDataException("Invalid GeoPackage envelope."),
            };
            return (flags & 16) == 0;
        }

        internal uint ReadType(uint expected, int depth, out bool little, out uint kind)
        {
            if (depth > 16)
                throw new InvalidDataException("Geometry collection nesting is too deep.");
            // Each child WKB has its own byte order, independent of the GeoPackage header.
            little = ReadByte() switch
            {
                0 => false, 1 => true, _ => throw new InvalidDataException("Invalid WKB byte order."),
            };
            uint type = ReadUInt32(little);
            kind = type % 1000;
            // MultiCurve with straight LineString children has the same layout as MultiLineString.
            if (kind == 11 && type <= 3011)
            {
                kind = 5;
                type -= 6;
            }
            if (type > 3007 || kind is < 1 or > 7 || (expected != 0 && kind != expected))
                throw new InvalidDataException("Invalid or unsupported WKB geometry.");
            return type;
        }
    }

    private static void ReadGeometry(SqliteDataReader reader, int ordinal, Query query, FeatureGeometryWriter builder,
        KeyValuePair<string, string>[] attributes, string polygonLayer, CancellationToken token,
        TileRequest? request = null, GeoPackageLayer.PolygonRules? optimizePolygon = null)
    {
        // Borrow SQLite's current row only until the next step. No per-coordinate blob I/O or managed blob copy.
        var data = new GeometryReader(SQLitePCL.raw.sqlite3_column_blob(reader.Handle, ordinal));
        string table = query.Layer.Table;
        if (!data.ReadHeader(query.Srs, out _, out int envelope))
            return;
        data.Take(envelope);
        var action = optimizePolygon?.Invoke(polygonLayer, attributes) ?? GeoPackageLayer.PolygonAction.Original;
        ReadWkb(ref data, 0, 0);

        BasicGeoposition ReadPosition(ref GeometryReader data, uint type, bool little)
        {
            token.ThrowIfCancellationRequested();
            double x = data.ReadDouble(little), y = data.ReadDouble(little);
            if (query.Srs == 3857)
            {
                x = x / Radius * 180 / Math.PI;
                y = Math.Atan(Math.Sinh(y / Radius)) * 180 / Math.PI;
            }
            double altitude = type is >= 1000 and < 2000 or >= 3000 ? data.ReadDouble(little) : 0;
            if (type >= 2000)
                data.Take(8); // M
            return new BasicGeoposition { Longitude = x, Latitude = y, Altitude = altitude };
        }

        void ReadWkb(ref GeometryReader data, uint expected, int depth)
        {
            token.ThrowIfCancellationRequested();
            uint type = data.ReadType(expected, depth, out bool little, out uint kind);
            if (kind == 1)
            {
                var point = ReadPosition(ref data, type, little);
                if (!double.IsNaN(point.Longitude) || !double.IsNaN(point.Latitude))
                    builder.AddPoint(table, point, attributes);
                return;
            }
            uint count = data.ReadUInt32(little);
            if (count == 0)
                return;
            if (kind >= 4)
            {
                for (uint i = 0; i < count; i++)
                    ReadWkb(ref data, kind == 7 ? 0 : kind - 3, depth + 1);
                return;
            }
            if (kind == 3)
            {
                const int maximumPoints = 500_000;
                if (count > maximumPoints / 4 || count > data.Remaining / 68)
                    throw new InvalidDataException("Too many polygon rings.");
                var rings = action == GeoPackageLayer.PolygonAction.Skip
                    ? null : new ReadOnlyMemory<BasicGeoposition>[count];
                int remaining = maximumPoints;
                for (int i = 0; i < count; i++)
                {
                    uint size = data.ReadUInt32(little);
                    if (size < 4 || size > remaining || size > data.Remaining / 16)
                        throw new InvalidDataException("Invalid polygon ring size.");
                    remaining -= (int)size;
                    if (rings is null)
                    {
                        data.Take((int)size * (type >= 3000 ? 32 : type >= 1000 ? 24 : 16));
                        continue;
                    }
                    var ring = new BasicGeoposition[size];
                    for (int j = 0; j < ring.Length; j++)
                        ring[j] = ReadPosition(ref data, type, little);
                    rings[i] = ring;
                }
                if (rings is null)
                    return;
                if (rings.Length == 1 && rings[0].Length > 128 && request is not null &&
                    action == GeoPackageLayer.PolygonAction.Prepare)
                {
                    rings[0] = GeoPackagePolygon.Prepare(rings[0], request, token);
                    if (rings[0].IsEmpty)
                        return;
                }
                builder.AddPolygon(polygonLayer, rings, attributes);
                return;
            }
            if (count == 1)
                throw new InvalidDataException("Expected a line geometry.");

            if (count > data.Remaining / 16)
                throw new InvalidDataException("Truncated line geometry.");
            if (!builder.IsTile)
            {
                var path = new BasicGeoposition[checked((int)count)];
                for (int i = 0; i < path.Length; i++)
                    path[i] = ReadPosition(ref data, type, little);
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
                    points[used++] = ReadPosition(ref data, type, little);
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
