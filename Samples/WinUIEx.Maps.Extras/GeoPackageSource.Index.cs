using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text;
using FilePath = System.IO.Path;

namespace WinUIEx.Maps.Extras;

public sealed partial class GeoPackageSource
{
    private enum IndexKind { None, RTree, Nga }

    private static (string Geometry, int Srs, IndexKind Kind)? GetTableInfo(SqliteConnection db, string table)
    {
        using var command = db.CreateCommand();
        command.Parameters.AddWithValue("$table", table);
        command.CommandText = """
            SELECT column_name, srs_id FROM gpkg_geometry_columns
            WHERE table_name = $table COLLATE NOCASE
              AND geometry_type_name IN ('POINT', 'LINESTRING', 'POLYGON', 'MULTIPOINT',
                  'MULTILINESTRING', 'MULTIPOLYGON', 'GEOMETRYCOLLECTION', 'GEOMETRY', 'MULTICURVE')
            """;
        string geometry;
        int srs;
        using (var metadata = command.ExecuteReader())
        {
            if (!metadata.Read())
                return null;
            geometry = metadata.GetString(0);
            srs = metadata.GetInt32(1);
        }
        if (srs is not (4269 or 4326 or 3857))
        {
            // CRS84 uses longitude/latitude but its GeoPackage ID is local to the file.
            command.CommandText = "SELECT definition FROM gpkg_spatial_ref_sys WHERE srs_id=$srs";
            command.Parameters.AddWithValue("$srs", srs);
            if (command.ExecuteScalar() is not string definition ||
                !definition.Contains("AUTHORITY[\"OGC\",\"CRS84\"]", StringComparison.OrdinalIgnoreCase))
                return null;
        }
        command.Parameters.AddWithValue("$index", $"rtree_{table}_{geometry}");
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name=$index COLLATE NOCASE";
        if (command.ExecuteScalar() is not null)
            return (geometry, srs, IndexKind.RTree);
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='nga_geometry_index'";
        if (command.ExecuteScalar() is not null)
        {
            command.CommandText = "SELECT 1 FROM nga_geometry_index WHERE table_name=$table LIMIT 1";
            if (command.ExecuteScalar() is not null)
                return (geometry, srs, IndexKind.Nga);
        }
        return (geometry, srs, IndexKind.None);
    }

    /// <summary>Gets the local index file path for the current version of an existing GeoPackage.
    /// Resolve it before deleting or replacing the package. The index file may not exist.</summary>
    public static string GetIndexPath(string path)
    {
        var file = new FileInfo(path);
        var wal = new FileInfo(path + "-wal");
        var stamp = FormattableString.Invariant($"v2|{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}|{wal.LastWriteTimeUtc.Ticks}|{(wal.Exists ? wal.Length : 0)}");
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stamp)));
        return FilePath.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WinUIEx.Maps", "Indexes", key + ".sqlite");
    }

    private static void AttachIndex(SqliteConnection db, string path)
    {
        using var command = db.CreateCommand();
        command.CommandText = "ATTACH DATABASE $path AS spatial";
        // ATTACH inherits read-only mode from the connection, even without SQLite URI support.
        command.Parameters.AddWithValue("$path", path);
        command.ExecuteNonQuery();
    }

    private IEnumerable<(string Table, string Geometry, int Srs)> MissingIndexes(SqliteConnection db)
    {
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA trusted_schema = OFF";
        command.ExecuteNonQuery();
        foreach (var table in FeatureTables)
            if (GetTableInfo(db, table) is { Kind: IndexKind.None } info)
                yield return (table, info.Geometry, info.Srs);
    }

    /// <summary>Checks whether all supported feature tables have a native or locally built spatial index.
    /// Call on a worker thread. Raster tables do not require a feature index.</summary>
    public bool HasIndex
    {
        get
        {
            if (FeatureTables.IsEmpty || File.Exists(GetIndexPath(Path)))
                return true;
            using var db = Connect(Path);
            db.Open();
            return !MissingIndexes(db).Any();
        }
    }

    /// <summary>Builds missing R-trees in a local sidecar without modifying the GeoPackage.
    /// Call on a worker thread before selecting feature tables. Existing selections are unchanged.</summary>
    public void BuildIndex(IProgress<string>? progress = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        string destination = GetIndexPath(Path);
        if (FeatureTables.IsEmpty || File.Exists(destination))
            return;
        using var source = Connect(Path);
        source.Open();
        var tables = MissingIndexes(source).ToArray();
        if (tables.Length == 0)
            return;
        Directory.CreateDirectory(FilePath.GetDirectoryName(destination)!);
        string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var index = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = temporary, Pooling = false,
            }.ToString()))
            {
                index.Open();
                using var transaction = index.BeginTransaction();
                foreach (var (table, geometry, srs) in tables)
                {
                    token.ThrowIfCancellationRequested();
                    progress?.Report($"Indexing {table}...");
                    BuildTableIndex(source, transaction, table, geometry, srs, token);
                }
                token.ThrowIfCancellationRequested();
                transaction.Commit();
            }
            token.ThrowIfCancellationRequested();
            if (destination != GetIndexPath(Path))
                throw new IOException("The GeoPackage changed while building its spatial index.");
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static void BuildTableIndex(SqliteConnection source, SqliteTransaction transaction,
        string table, string geometry, int srs, CancellationToken token)
    {
        string name = Quote($"rtree_{table}_{geometry}");
        using var insert = transaction.Connection!.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = $"CREATE VIRTUAL TABLE {name} USING rtree(id,minx,maxx,miny,maxy)";
        insert.ExecuteNonQuery();
        insert.CommandText = $"INSERT INTO {name} VALUES ($id,$minx,$maxx,$miny,$maxy)";
        var id = insert.Parameters.Add("$id", SqliteType.Integer);
        var minX = insert.Parameters.Add("$minx", SqliteType.Real);
        var maxX = insert.Parameters.Add("$maxx", SqliteType.Real);
        var minY = insert.Parameters.Add("$miny", SqliteType.Real);
        var maxY = insert.Parameters.Add("$maxy", SqliteType.Real);
        insert.Prepare();

        using var query = source.CreateCommand();
        query.CommandText = $"SELECT rowid, {Quote(geometry)} FROM {Quote(table)}";
        using var reader = query.ExecuteReader();
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            if (reader.IsDBNull(1))
                continue;
            var data = new GeometryReader(SQLitePCL.raw.sqlite3_column_blob(reader.Handle, 1));
            if (!data.ReadHeader(srs, out bool little, out int envelope))
                continue;
            // Keep coordinates in the table's SRS, just like the native GeoPackage R-tree.
            var bounds = new Envelope();
            if (envelope != 0)
            {
                bounds.MinX = data.ReadDouble(little);
                bounds.MaxX = data.ReadDouble(little);
                bounds.MinY = data.ReadDouble(little);
                bounds.MaxY = data.ReadDouble(little);
            }
            else
            {
                bounds.Scan(ref data, 0, 0, token);
                if (bounds.MinX == double.PositiveInfinity)
                    continue;
            }
            if (!double.IsFinite(bounds.MinX) || !double.IsFinite(bounds.MaxX) ||
                !double.IsFinite(bounds.MinY) || !double.IsFinite(bounds.MaxY) ||
                bounds.MinX > bounds.MaxX || bounds.MinY > bounds.MaxY)
                throw new InvalidDataException("Invalid GeoPackage geometry bounds.");
            id.Value = reader.GetInt64(0);
            minX.Value = bounds.MinX;
            maxX.Value = bounds.MaxX;
            minY.Value = bounds.MinY;
            maxY.Value = bounds.MaxY;
            insert.ExecuteNonQuery();
        }
    }

    private struct Envelope()
    {
        internal double MinX = double.PositiveInfinity, MinY = double.PositiveInfinity;
        internal double MaxX = double.NegativeInfinity, MaxY = double.NegativeInfinity;

        // WKB without a stored envelope: scan XY in place, without constructing paths or rings.
        internal void Scan(ref GeometryReader data, uint expected, int depth, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            uint type = data.ReadType(expected, depth, out bool little, out uint kind);
            uint count = kind == 1 ? 1 : data.ReadUInt32(little);
            if (kind >= 4)
            {
                for (uint i = 0; i < count; i++)
                    Scan(ref data, kind == 7 ? 0 : kind - 3, depth + 1, token);
                return;
            }
            int extra = type switch { >= 3000 => 16, >= 1000 => 8, _ => 0 };
            uint parts = kind == 3 ? count : 1;
            for (uint part = 0; part < parts; part++)
            {
                token.ThrowIfCancellationRequested();
                uint size = kind == 3 ? data.ReadUInt32(little) : count;
                for (uint i = 0; i < size; i++)
                {
                    token.ThrowIfCancellationRequested();
                    double x = data.ReadDouble(little), y = data.ReadDouble(little);
                    data.Take(extra);
                    if (kind == 1 && double.IsNaN(x) && double.IsNaN(y))
                        continue;
                    MinX = Math.Min(MinX, x);
                    MaxX = Math.Max(MaxX, x);
                    MinY = Math.Min(MinY, y);
                    MaxY = Math.Max(MaxY, y);
                }
            }
        }
    }
}
