using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WinUIEx.Maps;
using static System.Buffers.Binary.BinaryPrimitives;

namespace MapSample.Providers;

internal sealed class ShapefileTileLayer(ShapefileSource source, string style) : TileLayerBase
{
    protected override string GetStyleJson() => style;

    protected override Func<TileRequest, CancellationToken, ValueTask> CreateTileRequestHandler() => source.ReadTile;
}

// Geographic shapefiles with an optional numeric DBF attribute for line styles.
internal sealed class ShapefileSource
{
    private readonly string _path;
    private readonly string _layer;
    private readonly string? _field;
    private readonly string?[] _values;
    private readonly ShapefileIndex _index;
    internal TileLayerBounds Bounds { get; }

    internal ShapefileSource(string path, string? field, CancellationToken token)
    {
        _path = path;
        _field = field;
        _layer = Path.GetFileNameWithoutExtension(path);
        string Sidecar(string extension) => Path.ChangeExtension(path, extension);
        if (!File.ReadAllText(Sidecar(".prj")).StartsWith("GEOGCS[\"GCS_WGS_1984\"", StringComparison.Ordinal))
            throw new InvalidDataException("Expected geographic WGS 84 coordinates.");
        using var file = File.OpenRead(path);
        Span<byte> header = stackalloc byte[100];
        file.ReadExactly(header);
        if (ReadInt32BigEndian(header) != 9994 || ReadInt32BigEndian(header[24..]) * 2L != file.Length)
            throw new InvalidDataException("Invalid SHP header.");
        var shx = File.ReadAllBytes(Sidecar(".shx"));
        bool indexed = File.Exists(Sidecar(".sbn")) || File.Exists(Sidecar(".sbx"));
        _index = new(shx, indexed ? File.ReadAllBytes(Sidecar(".sbn")) : [],
            indexed ? File.ReadAllBytes(Sidecar(".sbx")) : [], file.Length, token);
        if (ReadInt32LittleEndian(header[32..]) != _index.ShapeType)
            throw new InvalidDataException("SHP and SHX shape types differ.");
        double west = ReadDoubleLittleEndian(header[36..]), south = ReadDoubleLittleEndian(header[44..]);
        double east = ReadDoubleLittleEndian(header[52..]), north = ReadDoubleLittleEndian(header[60..]);
        // Include points exactly on a tile edge, even for a single-point extent.
        Bounds = _index.IsEmpty ? TileLayerBounds.World : new(
            Math.Max(-180, west - 1e-9), Math.Max(TileLayerBounds.World.South, south - 1e-9),
            Math.Min(180, east + 1e-9), Math.Min(TileLayerBounds.World.North, north + 1e-9));
        _values = ReadColumn(File.ReadAllBytes(Sidecar(".dbf")), field, _index.Count, token);
    }

    internal ValueTask ReadTile(TileRequest request, CancellationToken token)
    {
        var builder = request.CreateVectorTileBuilder();
        var tile = request.Bounds;
        using var file = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.RandomAccess);
        Span<byte> header = stackalloc byte[8];
        foreach (var record in _index.Query(tile, token))
        {
            token.ThrowIfCancellationRequested();
            if (_values[record.Ordinal] is not { } value)
                continue;
            file.Position = record.Offset;
            file.ReadExactly(header);
            if (ReadInt32BigEndian(header) != record.Ordinal + 1 ||
                ReadInt32BigEndian(header[4..]) * 2L != record.Length)
                throw new InvalidDataException("SHP record does not match SHX.");
            ShapefileGeometry.Read(file, record.Length, _index.ShapeType, tile, builder, _layer,
                _field is null ? [] : [new KeyValuePair<string, string>(_field, value)], token);
        }
        return ValueTask.CompletedTask;
    }

    private static string?[] ReadColumn(ReadOnlySpan<byte> dbf, string? field, int count, CancellationToken token)
    {
        if (dbf.Length < 33 || ReadInt32LittleEndian(dbf[4..]) != count)
            throw new InvalidDataException("DBF record count does not match SHX.");
        int header = ReadUInt16LittleEndian(dbf[8..]), stride = ReadUInt16LittleEndian(dbf[10..]);
        if (header < 33 || stride < 1 || header + (long)stride * count > dbf.Length || dbf[header - 1] != 13)
            throw new InvalidDataException("Invalid DBF header.");
        int offset = 1, width = 0;
        for (int pos = 32; field is not null && pos + 32 < header; pos += 32)
        {
            int size = dbf[pos + 16];
            if (offset + size > stride)
                throw new InvalidDataException("Invalid DBF field width.");
            if (dbf[pos + 11] == 'N' && Encoding.ASCII.GetString(dbf.Slice(pos, 11)).TrimEnd('\0') == field)
            {
                width = size;
                break;
            }
            offset += size;
        }
        if (field is not null && width == 0)
            throw new InvalidDataException($"Missing numeric DBF field: {field}.");
        var values = new string?[count];
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            int row = header + i * stride;
            if (dbf[row] != '*')
                values[i] = width == 0 ? "" : Encoding.ASCII.GetString(dbf.Slice(row + offset, width)).Trim();
        }
        return values;
    }
}
