using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WinUIEx.Maps;
using static System.Buffers.Binary.BinaryPrimitives;

namespace WinUIEx.Maps.Extras;

/// <summary>Reads WGS 84 shapefile geometry and an optional DBF style attribute. Opening a file
/// is read-only. Use <see cref="BuildIndex"/> to create or replace the .sbn and .sbx spatial
/// indexes before opening a shapefile that contains non-null shapes.</summary>
/// <remarks>
/// <para>Open the .shp file on a worker thread. The .prj file specifies WGS 84, the .shx file
/// locates records, and the .dbf file supplies attributes. The spatial index narrows each tile
/// query to candidate records. To create missing indexes:</para>
/// <code language="csharp">
/// if (!ShapefileSource.HasIndex(path))
///     ShapefileSource.BuildIndex(path, progress, cancellationToken);
/// var source = new ShapefileSource(path, token: cancellationToken);
/// </code>
/// <para><see cref="HasIndex"/> checks only that both files exist. Call <see cref="BuildIndex"/>
/// unconditionally for stale or damaged indexes. It requires a matching .shx file and write access
/// to the folder. It reads point coordinates or record bounds rather than decoding full geometries.
/// Wait for it to finish before opening another reader because the two files are replaced separately.</para>
/// <para>On-demand feature lookup uses the record number to retrieve the original geometry and
/// matching DBF row, independently of clipping or simplification for display.</para>
/// </remarks>
public sealed class ShapefileSource : IVectorFeatureSource
{
    private readonly string _sourceId = Guid.NewGuid().ToString("N");
    private readonly string _path;
    private readonly string _layer;
    private readonly string? _field;
    private readonly string?[] _values;
    private readonly ShapefileIndex _index;
    /// <summary>Gets the geographic extent padded to include features on tile edges.</summary>
    public TileLayerBounds Bounds { get; }

    /// <inheritdoc/>
    public IEnumerable<(string Layer, ImmutableArray<string> Fields)> StyleLayers
    {
        get { yield return (_layer, _field is null ? [] : [_field]); }
    }

    /// <summary>Opens a .shp file and reads its companion indexes and optional style field. Call on a worker thread.</summary>
    public ShapefileSource(string path, string? field = null, CancellationToken token = default)
    {
        _path = path;
        _field = field;
        _layer = Path.GetFileNameWithoutExtension(path);
        string Sidecar(string extension) => Path.ChangeExtension(path, extension);
        if (!File.ReadAllText(Sidecar(".prj")).StartsWith("GEOGCS[\"GCS_WGS_1984\"", StringComparison.Ordinal))
            throw new InvalidDataException("Expected geographic WGS 84 coordinates.");
        using var file = File.OpenRead(path);
        Span<byte> header = stackalloc byte[100];
        ReadShapeHeader(file, header);
        var shx = File.ReadAllBytes(Sidecar(".shx"));
        bool indexed = HasIndex(path);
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

    private static void ReadShapeHeader(FileStream file, Span<byte> header)
    {
        file.ReadExactly(header);
        if (ReadInt32BigEndian(header) != 9994 || ReadInt32BigEndian(header[24..]) * 2L != file.Length)
            throw new InvalidDataException("Invalid SHP header.");
    }

    /// <summary>Checks for both .sbn and .sbx files without validating their contents or freshness.</summary>
    public static bool HasIndex(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return File.Exists(Path.ChangeExtension(path, ".sbn")) && File.Exists(Path.ChangeExtension(path, ".sbx"));
    }

    /// <summary>Creates or replaces the Esri .sbn and .sbx spatial indexes beside a .shp file.
    /// Requires its .shx record directory. Call on a worker thread before opening the source.</summary>
    public static void BuildIndex(string path, IProgress<string>? progress = null, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!string.Equals(Path.GetExtension(path), ".shp", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Expected a .shp file.", nameof(path));
        token.ThrowIfCancellationRequested();
        path = Path.GetFullPath(path);
        using var file = File.OpenRead(path);
        Span<byte> header = stackalloc byte[100];
        ReadShapeHeader(file, header);
        var shx = File.ReadAllBytes(Path.ChangeExtension(path, ".shx"));
        ShapefileIndex.Build(file, header, shx, progress, token);
    }

    /// <summary>Returns up to 200 distinct style strings for a DBF field. Use the file name without
    /// extension as the layer and pass NextAfter back as after until it is null. Call on a worker.</summary>
    public (ImmutableArray<string> Values, string? NextAfter) GetUniqueValues(string layer, string field,
        string? after = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (layer != _layer)
            throw new ArgumentException("Unknown shapefile layer.", nameof(layer));
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        var values = new SortedSet<string>(StringComparer.Ordinal);
        void Include(string? value)
        {
            token.ThrowIfCancellationRequested();
            if (value is null || string.CompareOrdinal(value, after) <= 0)
                return;
            values.Add(value);
            if (values.Count > IVectorFeatureSource.PageSize + 1)
                values.Remove(values.Max!);
        }
        if (field == _field)
        {
            foreach (string? value in _values)
                Include(value);
        }
        else
        {
            using var dbf = File.OpenRead(Path.ChangeExtension(_path, ".dbf"));
            ReadColumn(dbf, field, _index.Count, token, Include);
        }
        bool more = values.Count > IVectorFeatureSource.PageSize;
        if (more)
            values.Remove(values.Max!);
        return ([.. values], more ? values.Max : null);
    }

    void IVectorFeatureSource.RegisterSources(ConcurrentDictionary<string, IVectorFeatureSource> sources)
        => sources.TryAdd(_sourceId, this);

    void IVectorFeatureSource.ReadTile(TileRequest request, VectorTileBuilder builder, CancellationToken token)
    {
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
            ShapefileGeometry.Read(file, record.Length, _index.ShapeType, tile, new(builder, new TileFeatureId(record.Ordinal, _sourceId)), _layer,
                _field is null ? [] : [new KeyValuePair<string, string>(_field, value)], token);
        }
    }

    ValueTask IVectorFeatureSource.ReadFeatures(FeatureRequest request, CancellationToken token)
    {
        using var shp = File.OpenRead(_path);
        using var shx = File.OpenRead(Path.ChangeExtension(_path, ".shx"));
        using var dbf = File.OpenRead(Path.ChangeExtension(_path, ".dbf"));
        var schema = ReadHeader(dbf, _index.Count, out int stride);
        var encoding = GetEncoding();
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

    private Encoding GetEncoding()
    {
        string cpg = Path.ChangeExtension(_path, ".cpg");
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        string codePage = File.Exists(cpg) ? File.ReadAllText(cpg).Trim() : "1252";
        return int.TryParse(codePage, out int number) ? Encoding.GetEncoding(number) : Encoding.GetEncoding(codePage);
    }

    private string?[] ReadColumn(Stream file, string? field, int count, CancellationToken token,
        Action<string>? visit = null)
    {
        ReadOnlySpan<byte> dbf = ReadHeader(file, count, out int stride);
        var encoding = GetEncoding();
        int offset = 1, width = 0;
        for (int pos = 32; field is not null && pos + 32 < dbf.Length; pos += 32)
        {
            int size = dbf[pos + 16];
            if (offset + size > stride)
                throw new InvalidDataException("Invalid DBF field width.");
            if (encoding.GetString(dbf.Slice(pos, 11)).TrimEnd('\0') == field)
            {
                if ("CNFLD".IndexOf((char)dbf[pos + 11]) < 0)
                    throw new NotSupportedException("Expected a text, numeric, logical or date DBF field.");
                width = size;
                break;
            }
            offset += size;
        }
        if (field is not null && width == 0)
            throw new InvalidDataException($"Missing DBF field: {field}.");
        string?[] values = visit is null ? new string?[count] : [];
        byte[] row = new byte[stride];
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            file.ReadExactly(row);
            if (row[0] == '*')
                continue;
            string value = width == 0 ? "" : encoding.GetString(row, offset, width).TrimEnd('\0').Trim();
            if (visit is null)
                values[i] = value;
            else
                visit(value);
        }
        return values;
    }
}
