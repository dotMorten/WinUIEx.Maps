using System;
using System.Collections.Immutable;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using WinUIEx.Maps;

namespace MapSample.Samples.Maps;

// Open on a worker before constructing GeoPackageTileLayer on the UI thread.
internal sealed class GeoPackageRasterSource
{
    private const double HalfWorld = Math.PI * 6378137;
    internal readonly record struct Matrix(int X, int Y, int Width, int Height);
    private readonly string _path;
    private readonly string _sql;
    internal TileLayerBounds Bounds { get; }
    internal int TileSize { get; }
    internal ImmutableDictionary<int, Matrix> Levels { get; }

    private GeoPackageRasterSource(string path, string table, TileLayerBounds bounds, int size,
        ImmutableDictionary<int, Matrix> levels)
    {
        _path = path;
        _sql = $"""
            SELECT tile_data FROM {GeoPackage.Quote(table)}
            WHERE zoom_level=$z AND tile_column=$x AND tile_row=$y
            """;
        Bounds = bounds;
        TileSize = size;
        Levels = levels;
    }

    internal static GeoPackageRasterSource Open(string path, string table, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var db = GeoPackage.Connect(path);
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA trusted_schema = OFF";
        command.ExecuteNonQuery();
        command.Parameters.AddWithValue("$table", table);
        command.CommandText = """
            SELECT s.min_x, s.min_y, s.max_x, s.max_y, m.zoom_level, m.matrix_width, m.matrix_height,
                   m.tile_width, m.tile_height, m.pixel_x_size, m.pixel_y_size
            FROM gpkg_contents c JOIN gpkg_tile_matrix_set s USING(table_name)
            JOIN gpkg_tile_matrix m USING(table_name)
            WHERE c.table_name=$table AND c.data_type='tiles' AND s.srs_id=3857
            """;
        using var reader = command.ExecuteReader();
        var levels = ImmutableDictionary.CreateBuilder<int, Matrix>();
        int size = 0;
        TileLayerBounds bounds = default;
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            int zoom = reader.GetInt32(4);
            int width = reader.GetInt32(5), height = reader.GetInt32(6);
            if (levels.Count == 0)
            {
                size = reader.GetInt32(7);
                bounds = new(Math.Clamp(reader.GetDouble(0) / HalfWorld * 180, -180, 180),
                    Latitude(reader.GetDouble(1)), Math.Clamp(reader.GetDouble(2) / HalfWorld * 180, -180, 180),
                    Latitude(reader.GetDouble(3)));
            }
            if (zoom is < 0 or > 22 || size is < 1 or > 4096 || reader.GetInt32(7) != size ||
                reader.GetInt32(8) != size || width <= 0 || height <= 0)
                throw new InvalidDataException("Unsupported GeoPackage tile matrix dimensions.");

            // GeoPackage rows run south from the matrix's own northwest corner, not necessarily XYZ (0,0).
            double span = 2 * HalfWorld / (1 << zoom);
            double x = (reader.GetDouble(0) + HalfWorld) / span;
            double y = (HalfWorld - reader.GetDouble(3)) / span;
            if (Math.Abs(x - Math.Round(x)) > 1e-7 || Math.Abs(y - Math.Round(y)) > 1e-7 ||
                Math.Abs(reader.GetDouble(9) * size / span - 1) > 1e-9 ||
                Math.Abs(reader.GetDouble(10) * size / span - 1) > 1e-9)
                throw new NotSupportedException("The tile matrix requires resampling to the Web Mercator grid.");
            levels.Add(zoom, new(checked((int)Math.Round(x)), checked((int)Math.Round(y)), width, height));
        }
        if (levels.Count == 0)
            throw new NotSupportedException("Expected a Web Mercator image tile table.");
        return new(path, table, bounds, size, levels.ToImmutable());

        static double Latitude(double y) => Math.Atan(Math.Sinh(y * Math.PI / HalfWorld)) * 180 / Math.PI;
    }

    internal ValueTask ReadTile(TileRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Levels.TryGetValue(request.Zoom, out var matrix) ||
            (uint)(request.X - matrix.X) >= matrix.Width || (uint)(request.Y - matrix.Y) >= matrix.Height)
        {
            request.SetEmpty();
            return ValueTask.CompletedTask;
        }
        using var db = GeoPackage.Connect(_path);
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA trusted_schema = OFF";
        command.ExecuteNonQuery();
        command.CommandText = _sql;
        command.Parameters.AddWithValue("$z", request.Zoom);
        command.Parameters.AddWithValue("$x", request.X - matrix.X);
        command.Parameters.AddWithValue("$y", request.Y - matrix.Y);
        using var reader = command.ExecuteReader();
        if (reader.Read())
            request.SetImage(reader.GetFieldValue<byte[]>(0));
        else
            request.SetEmpty();
        return ValueTask.CompletedTask;
    }
}
