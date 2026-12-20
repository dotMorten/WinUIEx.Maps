using System;
using System.Collections.Generic;
using System.Globalization;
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
    protected override Func<FeatureRequest, CancellationToken, ValueTask> CreateFeatureRequestHandler() => source.ReadFeatures;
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
        using var dbf = File.OpenRead(Sidecar(".dbf"));
        _values = ReadColumn(dbf, field, _index.Count, token);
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
            ShapefileGeometry.Read(file, record.Length, _index.ShapeType, tile, new(builder, new TileFeatureId(record.Ordinal)), _layer,
                _field is null ? [] : [new KeyValuePair<string, string>(_field, value)], token);
        }
        return ValueTask.CompletedTask;
    }

    internal ValueTask ReadFeatures(FeatureRequest request, CancellationToken token)
    {
        using var shp = File.OpenRead(_path);
        using var shx = File.OpenRead(Path.ChangeExtension(_path, ".shx"));
        using var dbf = File.OpenRead(Path.ChangeExtension(_path, ".dbf"));
        var schema = ReadHeader(dbf, _index.Count, out int stride);
        string cpg = Path.ChangeExtension(_path, ".cpg");
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        string codePage = File.Exists(cpg) ? File.ReadAllText(cpg).Trim() : "1252";
        var encoding = int.TryParse(codePage, out int number) ? Encoding.GetEncoding(number) : Encoding.GetEncoding(codePage);
        Span<byte> header = stackalloc byte[8];
        byte[] row = new byte[stride];
        foreach (long id in request.Ids)
        {
            token.ThrowIfCancellationRequested();
            if (id < 0 || id >= _index.Count)
                throw new InvalidDataException("Invalid shape ordinal.");
            dbf.Position = schema.Length + id * stride;
            dbf.ReadExactly(row);
            if (row[0] == '*')
            {
                request.SetFeature(id, null);
                continue;
            }
            var attributes = new Dictionary<string, object?>(StringComparer.Ordinal);
            int offset = 1;
            for (int pos = 32; pos + 32 < schema.Length; pos += 32)
            {
                int width = schema[pos + 16];
                if (offset + width > stride)
                    throw new InvalidDataException("Invalid DBF field width.");
                string name = encoding.GetString(schema, pos, 11).TrimEnd('\0');
                string value = encoding.GetString(row, offset, width).TrimEnd('\0', ' ');
                attributes.Add(name, (char)schema[pos + 11] switch
                {
                    'N' or 'F' when value.Length == 0 => null,
                    'N' when long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long n) => n,
                    'N' or 'F' when double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) => d,
                    'L' => value switch { "T" or "t" or "Y" or "y" => true, "F" or "f" or "N" or "n" => false, _ => null },
                    _ => value,
                });
                offset += width;
            }
            shx.Position = 100 + id * 8;
            shx.ReadExactly(header);
            shp.Position = ReadInt32BigEndian(header) * 2L;
            int length = checked(ReadInt32BigEndian(header[4..]) * 2);
            shp.ReadExactly(header);
            if (ReadInt32BigEndian(header) != id + 1 || ReadInt32BigEndian(header[4..]) * 2L != length)
                throw new InvalidDataException("SHP record does not match SHX.");
            FeatureGeometryWriter geometry = new();
            ShapefileGeometry.Read(shp, length, _index.ShapeType, TileLayerBounds.World, geometry, _layer, [], token);
            request.SetFeature(id, new(geometry.Build(), attributes));
        }
        return ValueTask.CompletedTask;
    }

    private static byte[] ReadHeader(Stream file, int count, out int stride)
    {
        Span<byte> prefix = stackalloc byte[32];
        file.ReadExactly(prefix);
        if (ReadInt32LittleEndian(prefix[4..]) != count)
            throw new InvalidDataException("DBF record count does not match SHX.");
        int header = ReadUInt16LittleEndian(prefix[8..]);
        stride = ReadUInt16LittleEndian(prefix[10..]);
        if (header < 33 || stride < 1 || header + (long)stride * count > file.Length)
            throw new InvalidDataException("Invalid DBF header.");
        byte[] schema = new byte[header];
        prefix.CopyTo(schema);
        file.ReadExactly(schema.AsSpan(32));
        if (schema[^1] != 13)
            throw new InvalidDataException("Invalid DBF header.");
        return schema;
    }

    private static string?[] ReadColumn(Stream file, string? field, int count, CancellationToken token)
    {
        ReadOnlySpan<byte> dbf = ReadHeader(file, count, out int stride);
        int offset = 1, width = 0;
        for (int pos = 32; field is not null && pos + 32 < dbf.Length; pos += 32)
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
        byte[] row = new byte[stride];
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            file.ReadExactly(row);
            if (row[0] != '*')
                values[i] = width == 0 ? "" : Encoding.ASCII.GetString(row, offset, width).Trim();
        }
        return values;
    }
}
