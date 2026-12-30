using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using WinUIEx.Maps;
using static System.Buffers.Binary.BinaryPrimitives;

namespace WinUIEx.Maps.Extras;

// Esri's SHX addresses records by ordinal. SBN stores the spatial tree and SBX
// addresses its bins. Offsets and content lengths in both directories are 16-bit words.
internal sealed partial class ShapefileIndex
{
    internal readonly record struct Record(int Ordinal, int Offset, int Length);
    private readonly record struct Box(int Left, int Bottom, int Right, int Top)
    {
        internal bool Intersects(Box other) => Left <= other.Right && Right >= other.Left &&
            Bottom <= other.Top && Top >= other.Bottom;

        internal Box Union(Box other) => new(Math.Min(Left, other.Left), Math.Min(Bottom, other.Bottom),
            Math.Max(Right, other.Right), Math.Max(Top, other.Top));
    }

    private readonly record struct Node(Box Bounds, int Start, int Count);
    private readonly Node[] _nodes;
    private readonly (Box Bounds, Record Record)[] _entries;
    private readonly double _west, _south, _east, _north;
    internal int Count { get; }
    internal bool IsEmpty => _entries.Length == 0;
    internal int ShapeType { get; }

    private static (int Type, int Count, int Nulls) ValidateShx(ReadOnlySpan<byte> shx, long shapeLength,
        CancellationToken token)
    {
        if (shx.Length < 100 || (shx.Length - 100) % 8 != 0 || ReadInt32BigEndian(shx) != 9994 ||
            Words(shx, 24) != shx.Length)
            throw new InvalidDataException("Invalid SHX index.");
        int type = ReadInt32LittleEndian(shx[32..]);
        if (type is not (0 or 1 or 3 or 5 or 8 or 11 or 13 or 15 or 18 or 21 or 23 or 25 or 28))
            throw new InvalidDataException($"Unsupported shapefile shape type: {type}.");
        int count = (shx.Length - 100) / 8;
        int nulls = 0;
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            var address = shx[(100 + i * 8)..];
            int offset = Words(address, 0), length = Words(address, 4);
            if (offset < 100 || offset + 8L + length > shapeLength ||
                (length != 4 && length < MinimumLength(type)))
                throw new InvalidDataException("Invalid SHX record address or length.");
            if (length == 4)
                nulls++;
        }
        return (type, count, nulls);
    }

    internal ShapefileIndex(ReadOnlySpan<byte> shx, ReadOnlySpan<byte> sbn, ReadOnlySpan<byte> sbx,
        long shapeLength, CancellationToken token)
    {
        (ShapeType, Count, int nulls) = ValidateShx(shx, shapeLength, token);
        if (nulls == Count)
        {
            _entries = [];
            _nodes = [];
            return;
        }
        if (sbn.IsEmpty || sbx.IsEmpty)
            throw new InvalidDataException("Missing .sbn or .sbx spatial index. Call ShapefileSource.BuildIndex(path) before opening the shapefile.");
        ValidateHeader(sbn, Count, nulls);
        ValidateHeader(sbx, Count, nulls);
        if (!sbn[32..64].SequenceEqual(sbx[32..64]) || (sbx.Length - 100) % 8 != 0)
            throw new InvalidDataException("Mismatched SBN and SBX indexes.");
        _west = ReadDoubleBigEndian(sbn[32..]);
        _south = ReadDoubleBigEndian(sbn[40..]);
        _east = ReadDoubleBigEndian(sbn[48..]);
        _north = ReadDoubleBigEndian(sbn[56..]);
        if (!double.IsFinite(_east - _west) || !double.IsFinite(_north - _south) || _east < _west || _north < _south)
            throw new InvalidDataException("Invalid SBN bounds.");

        var directory = Bin(sbn, sbx, 1);
        _nodes = new Node[1 + directory.Length / 8];
        _entries = new (Box, Record)[Count - nulls];
        var seen = new bool[Count];
        int used = 0;
        // SBN node numbers form a one-based binary heap. Aggregate actual child
        // envelopes bottom-up so traversal doesn't depend on split rounding.
        for (int i = _nodes.Length - 1; i > 0; i--)
        {
            token.ThrowIfCancellationRequested();
            var node = directory[((i - 1) * 8)..];
            int bin = ReadInt32BigEndian(node), remaining = ReadInt32BigEndian(node[4..]);
            int start = used;
            Box bounds = new(256, 256, -1, -1);
            while (remaining > 0)
            {
                var entries = Bin(sbn, sbx, bin++);
                if (entries.Length / 8 > remaining)
                    throw new InvalidDataException("Invalid SBN node size.");
                for (int j = 0; j < entries.Length; j += 8)
                {
                    var entry = entries[j..];
                    int ordinal = ReadInt32BigEndian(entry[4..]) - 1;
                    if ((uint)ordinal >= Count || seen[ordinal] || entry[0] > entry[2] || entry[1] > entry[3])
                        throw new InvalidDataException("Invalid SBN shape entry.");
                    seen[ordinal] = true;
                    var address = shx[(100 + ordinal * 8)..];
                    int offset = Words(address, 0), length = Words(address, 4);
                    remaining--;
                    if (length == 4)
                        continue;
                    Box box = new(entry[0], entry[1], entry[2], entry[3]);
                    _entries[used++] = (box, new(ordinal, offset, length));
                    bounds = bounds.Union(box);
                }
            }
            for (int child = 2 * i; child <= 2 * i + 1 && child < _nodes.Length; child++)
                bounds = bounds.Union(_nodes[child].Bounds);
            _nodes[i] = new(bounds, start, used - start);
        }
        if (used != _entries.Length)
            throw new InvalidDataException("Spatial index does not cover all shapes.");
    }

    private static int MinimumLength(int type) => type switch
    {
        0 => int.MaxValue,
        1 => 20,
        11 or 21 => 28,
        8 or 18 or 28 => 40,
        _ => 44,
    };

    internal List<Record> Query(TileLayerBounds tile, CancellationToken token)
    {
        // A point dataset can span zero degrees along either axis.
        static double Scale(double value, double min, double max) =>
            Math.Clamp(255 * (value - min) / (max - min), -1, 256);
        Box query = new(_west == _east ? 0 : (int)Math.Floor(Scale(tile.West, _west, _east)),
            _south == _north ? 0 : (int)Math.Floor(Scale(tile.South, _south, _north)),
            _west == _east ? 255 : (int)Math.Ceiling(Scale(tile.East, _west, _east)),
            _south == _north ? 255 : (int)Math.Ceiling(Scale(tile.North, _south, _north)));
        List<Record> hits = [];
        Visit(1);
        return hits;

        void Visit(int i)
        {
            token.ThrowIfCancellationRequested();
            if (i >= _nodes.Length || !_nodes[i].Bounds.Intersects(query))
                return;
            var node = _nodes[i];
            foreach (var entry in _entries.AsSpan(node.Start, node.Count))
                if (entry.Bounds.Intersects(query))
                    hits.Add(entry.Record);
            Visit(i * 2);
            Visit(i * 2 + 1);
        }
    }

    private static void ValidateHeader(ReadOnlySpan<byte> data, int count, int nulls)
    {
        if (data.Length < 108 || ReadInt32BigEndian(data) != 9994 || Words(data, 24) != data.Length ||
            (ReadInt32BigEndian(data[28..]) != count && ReadInt32BigEndian(data[28..]) != count - nulls))
            throw new InvalidDataException("Invalid Esri spatial index header.");
    }

    private static ReadOnlySpan<byte> Bin(ReadOnlySpan<byte> sbn, ReadOnlySpan<byte> sbx, int number)
    {
        if (number < 1 || number > (sbx.Length - 100) / 8)
            throw new InvalidDataException("Invalid SBX bin number.");
        var address = sbx[(100 + (number - 1) * 8)..];
        int offset = Words(address, 0), size = Words(address, 4);
        if (offset < 100 || size == 0 || size % 8 != 0 || offset + 8L + size > sbn.Length ||
            ReadInt32BigEndian(sbn[offset..]) != number || Words(sbn, offset + 4) != size)
            throw new InvalidDataException("Invalid SBN bin.");
        return sbn.Slice(offset + 8, size);
    }

    private static int Words(ReadOnlySpan<byte> data, int offset)
    {
        int words = ReadInt32BigEndian(data[offset..]);
        return words is >= 0 and <= int.MaxValue / 2 ? words * 2 :
            throw new InvalidDataException("Invalid index offset or length.");
    }
}
