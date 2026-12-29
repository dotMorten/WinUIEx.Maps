using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Windows.Devices.Geolocation;
using WinUIEx.Maps;
using static System.Buffers.Binary.BinaryPrimitives;

namespace WinUIEx.Maps.Extras;

internal static class ShapefileGeometry
{
    // Each read starts at an SHX-selected record. Only original feature queries need Z.
    internal static void Read(Stream file, int length, int shapeType, TileLayerBounds tile,
        FeatureGeometryWriter builder, string layer, ReadOnlySpan<KeyValuePair<string, string>> attributes,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Span<byte> header = stackalloc byte[44];
        file.ReadExactly(header[..4]);
        int type = ReadInt32LittleEndian(header);
        if (type == 0 && length == 4)
            return;
        if (type != shapeType || type == 0)
            throw new InvalidDataException("SHP record type does not match the file header.");

        if (type is 1 or 11 or 21)
        {
            if (length != (type == 1 ? 20 : 28) && !(type == 11 && length == 36))
                throw new InvalidDataException("Invalid Point length.");
            file.ReadExactly(header[..16]);
            var point = Position(header);
            if (!builder.IsTile && type == 11)
            {
                file.ReadExactly(header[..8]);
                point.Altitude = ReadDoubleLittleEndian(header);
            }
            builder.AddPoint(layer, point, attributes);
            return;
        }
        bool multiPoint = type is 8 or 18 or 28;
        bool polygon = type is 5 or 15 or 25;
        if (!multiPoint && !polygon && type is not (3 or 13 or 23))
            throw new InvalidDataException($"Unsupported shapefile shape type: {type}.");
        int headerSize = multiPoint ? 40 : 44;
        if (length < headerSize)
            throw new InvalidDataException("Truncated shape header.");
        file.ReadExactly(header[4..headerSize]);
        int parts = multiPoint ? 0 : ReadInt32LittleEndian(header[36..]);
        int points = ReadInt32LittleEndian(header[(headerSize - 4)..]);
        if (points is < 1 or > 500_000 || (!multiPoint && (parts < 1 || parts > points / (polygon ? 4 : 2))))
            throw new InvalidDataException("Invalid shapefile part or point count.");
        int xySize = 4 * parts + 16 * points;
        int ordinateSize = 16 + 8 * points;
        int required = headerSize + xySize + (type is > 10 and < 20 ? ordinateSize : 0);
        if (length != required && !(type > 10 && length == required + ordinateSize))
            throw new InvalidDataException("Invalid shapefile coordinate array length.");

        // SBN bounds are quantized. Reject false positives before reading coordinates.
        if (builder.IsTile && (ReadDoubleLittleEndian(header[4..]) > tile.East || ReadDoubleLittleEndian(header[20..]) < tile.West ||
            ReadDoubleLittleEndian(header[12..]) > tile.North || ReadDoubleLittleEndian(header[28..]) < tile.South))
            return;

        bool readZ = !builder.IsTile && type is > 10 and < 20;
        int size = xySize + (readZ ? ordinateSize : 0);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            var data = buffer.AsSpan(0, size);
            file.ReadExactly(data);
            var xy = data[(parts * 4)..];
            var z = readZ ? data[(xySize + 16)..] : default;
            if (multiPoint)
            {
                for (int i = 0; i < points; i++)
                    builder.AddPoint(layer, Position(xy, z, i), attributes);
                return;
            }
            var positions = ArrayPool<BasicGeoposition>.Shared.Rent(points);
            try
            {
                List<Ring>? rings = polygon ? new(parts) : null;
                int start = 0;
                for (int part = 0; part < parts; part++)
                {
                    int end = part + 1 == parts ? points : ReadInt32LittleEndian(data[((part + 1) * 4)..]);
                    if (ReadInt32LittleEndian(data[(part * 4)..]) != start || end > points ||
                        end < start + (polygon ? 4 : 2))
                        throw new InvalidDataException("Invalid shape part.");
                    for (int i = start; i < end; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        positions[i] = Position(xy, z, i);
                    }
                    if (rings is not null)
                        rings.Add(new Ring(positions.AsMemory(start, end - start)));
                    else
                        builder.AddLine(layer, positions.AsSpan(start, end - start), attributes);
                    start = end;
                }
                if (rings is not null)
                    AddPolygons(builder, layer, rings, attributes, token);
            }
            finally
            {
                ArrayPool<BasicGeoposition>.Shared.Return(positions);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static BasicGeoposition Position(ReadOnlySpan<byte> xy, ReadOnlySpan<byte> z = default, int i = 0) =>
        new() { Longitude = ReadDoubleLittleEndian(xy[(i * 16)..]), Latitude = ReadDoubleLittleEndian(xy[(i * 16 + 8)..]),
            Altitude = z.IsEmpty ? 0 : ReadDoubleLittleEndian(z[(i * 8)..]) };

    // Esri exterior rings are clockwise. Parts need not be ordered, and islands
    // inside holes can themselves contain holes. Choose the smallest enclosing shell.
    private static void AddPolygons(FeatureGeometryWriter builder, string layer, List<Ring> rings,
        ReadOnlySpan<KeyValuePair<string, string>> attributes, CancellationToken token)
    {
        List<Ring> shells = rings.FindAll(r => r.Area < 0);
        shells.Sort((a, b) => b.Area.CompareTo(a.Area));
        foreach (var hole in rings)
        {
            if (hole.Area < 0)
                continue;
            Ring? owner = null;
            foreach (var shell in shells)
            {
                token.ThrowIfCancellationRequested();
                if (-shell.Area > hole.Area && shell.Contains(hole.Points.Span[0], token))
                {
                    owner = shell;
                    break;
                }
            }
            if (owner is null)
                throw new InvalidDataException("Polygon hole has no containing exterior ring.");
            (owner.Holes ??= []).Add(hole.Points);
        }
        foreach (var shell in shells)
        {
            if (shell.Holes is null)
                builder.AddPolygon(layer, [shell.Points], attributes);
            else
                builder.AddPolygon(layer, [shell.Points, .. shell.Holes], attributes);
        }
    }

    private sealed class Ring
    {
        internal readonly ReadOnlyMemory<BasicGeoposition> Points;
        internal readonly double Area;
        internal List<ReadOnlyMemory<BasicGeoposition>>? Holes;

        internal Ring(ReadOnlyMemory<BasicGeoposition> points)
        {
            Points = points;
            var p = points.Span;
            var origin = p[0];
            if (origin.Longitude != p[^1].Longitude || origin.Latitude != p[^1].Latitude)
                throw new InvalidDataException("Unclosed shapefile polygon ring.");
            for (int i = 1; i < p.Length; i++)
                Area += (p[i - 1].Longitude - origin.Longitude) * (p[i].Latitude - origin.Latitude) -
                    (p[i].Longitude - origin.Longitude) * (p[i - 1].Latitude - origin.Latitude);
            if (!double.IsFinite(Area) || Area == 0)
                throw new InvalidDataException("Degenerate shapefile polygon ring.");
        }

        internal bool Contains(BasicGeoposition point, CancellationToken token)
        {
            bool inside = false;
            var p = Points.Span;
            for (int i = 1; i < p.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var a = p[i - 1];
                var b = p[i];
                if ((a.Latitude > point.Latitude) != (b.Latitude > point.Latitude) &&
                    point.Longitude < a.Longitude + (point.Latitude - a.Latitude) *
                    (b.Longitude - a.Longitude) / (b.Latitude - a.Latitude))
                    inside = !inside;
            }
            return inside;
        }
    }
}
