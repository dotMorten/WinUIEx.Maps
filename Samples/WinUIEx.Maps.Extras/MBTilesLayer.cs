using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;

namespace WinUIEx.Maps.Extras;

/// <summary>Displays raw or gzip-compressed Mapbox vector tiles from a local MBTiles database.</summary>
/// <remarks>
/// <para>Use a style matching the archive's source layers and set the source zoom limits from
/// its metadata. For example, for an archive with a maximum zoom of 14:</para>
/// <code language="csharp">
/// Map.Layers.Add(new MBTilesLayer(path, styleJson) { MaxSourceZoom = 14 });
/// </code>
/// <para>The layer reads standard TMS rows from SQLite, decompresses gzip when needed and passes
/// the result to the same vector tile decoder used for online tiles. Identification can return
/// tile attributes but cannot retrieve the original source records or their full geometry.</para>
/// </remarks>
public sealed class MBTilesLayer : TileLayerBase
{
    private readonly string _path;
    private string _style;

    /// <summary>Gets the current inline vector style.</summary>
    public string StyleJson => _style;

    /// <summary>Creates a vector layer. Set the source zoom limits to match the archive's metadata.</summary>
    /// <param name="path">Path to the read-only MBTiles database with standard TMS rows.</param>
    /// <param name="styleJson">Inline Style Spec JSON targeting the archive's source layers.</param>
    public MBTilesLayer(string path, string styleJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(styleJson);
        _path = Path.GetFullPath(path);
        _style = styleJson;
    }

    /// <summary>Replaces the inline vector style on the layer's UI thread without reopening the archive.</summary>
    public void SetStyle(string styleJson)
    {
        if (!DispatcherQueue.HasThreadAccess)
            throw new InvalidOperationException("Change the style on the layer's UI thread.");
        ArgumentException.ThrowIfNullOrWhiteSpace(styleJson);
        if (_style == styleJson)
            return;
        VectorStyleJson.Validate(styleJson);
        _style = styleJson;
        NotifyStyleChanged();
    }

    /// <inheritdoc/>
    protected override string GetStyleJson() => _style;

    /// <inheritdoc/>
    protected override Func<TileRequest, CancellationToken, ValueTask> CreateTileRequestHandler()
    {
        string path = _path;
        return (request, token) => ReadTile(path, request, token);
    }

    internal static ValueTask ReadTile(string path, TileRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var db = GeoPackageSource.Connect(path);
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA trusted_schema = OFF";
        command.ExecuteNonQuery();
        command.CommandText = """
            SELECT tile_data FROM tiles
            WHERE zoom_level = $z AND tile_column = $x AND tile_row = $y
            LIMIT 1
            """;
        command.Parameters.AddWithValue("$z", request.Zoom);
        command.Parameters.AddWithValue("$x", request.X);
        command.Parameters.AddWithValue("$y", (1 << request.Zoom) - 1 - request.Y);
        using var reader = command.ExecuteReader();
        if (!reader.Read() || reader.IsDBNull(0))
            request.SetEmpty();
        else
            Decode(request, SQLitePCL.raw.sqlite3_column_blob(reader.Handle, 0), token);
        return ValueTask.CompletedTask;
    }

    private static void Decode(TileRequest request, ReadOnlySpan<byte> data, CancellationToken token)
    {
        const int maximum = 4 * 1024 * 1024;
        if (data is not [0x1f, 0x8b, ..])
        {
            request.SetVectorTile(data);
            return;
        }
        if (data.Length < 18 || data.Length > maximum + 65536)
            throw new InvalidDataException("Invalid compressed vector tile size.");
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(data[^4..]);
        if (size > maximum)
            throw new InvalidDataException("Uncompressed vector tile exceeds 4 MiB.");

        using var input = new MemoryStream(data.ToArray(), writable: false);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        var buffer = ArrayPool<byte>.Shared.Rent((int)size);
        try
        {
            int used = 0;
            while (used < size)
            {
                token.ThrowIfCancellationRequested();
                int read = gzip.Read(buffer, used, Math.Min(65536, (int)size - used));
                if (read == 0)
                    throw new InvalidDataException("Truncated vector tile.");
                used += read;
            }
            if (gzip.ReadByte() != -1)
                throw new InvalidDataException("Invalid uncompressed vector tile size.");
            request.SetVectorTile(buffer.AsSpan(0, used));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
