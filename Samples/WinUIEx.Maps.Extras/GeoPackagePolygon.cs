using System.Buffers;
using Windows.Devices.Geolocation;

namespace WinUIEx.Maps.Extras;

// Only single, closed, fill-only rings reach this path. The original remains available
// for feature lookup and for any ring we can't safely reduce.
internal static class GeoPackagePolygon
{
    private readonly record struct Point(double X, double Y, int Index);

    internal static ReadOnlyMemory<BasicGeoposition> Prepare(ReadOnlyMemory<BasicGeoposition> ring,
        TileRequest tile, CancellationToken token)
    {
        var source = ring.Span;
        int count = source.Length - 1;
        if (source[0].Longitude != source[count].Longitude || source[0].Latitude != source[count].Latitude)
            return ring;

        double scale = (double)(1 << tile.Zoom) * tile.TileSize;
        double left = (tile.X - 0.25) * tile.TileSize, top = (tile.Y - 0.25) * tile.TileSize;
        double right = left + 1.5 * tile.TileSize, bottom = top + 1.5 * tile.TileSize;
        // A simple half-plane cut can add one vertex per edge of the rectangle.
        var buffer = ArrayPool<Point>.Shared.Rent(2 * (count + 5));
        try
        {
            var input = buffer.AsSpan(0, count + 5);
            var output = buffer.AsSpan(count + 5);
            double farthest = 0;
            double minX = scale, minY = scale, maxX = 0, maxY = 0;
            int anchor = 0;
            for (int i = 0; i <= count; i++)
            {
                token.ThrowIfCancellationRequested();
                var p = source[i];
                if (!double.IsFinite(p.Longitude) || !double.IsFinite(p.Latitude) ||
                    Math.Abs(p.Longitude) > 180 || Math.Abs(p.Latitude) > 85.05112878 ||
                    (i != 0 && Math.Abs(p.Longitude - source[i - 1].Longitude) > 180))
                    return ring;
                double x = (p.Longitude + 180) / 360 * scale;
                double y = (1 - Math.Asinh(Math.Tan(p.Latitude * Math.PI / 180)) / Math.PI) * 0.5 * scale;
                input[i] = new(x, y, i);
                minX = Math.Min(minX, x);
                maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y);
                maxY = Math.Max(maxY, y);
                double dx = x - input[0].X, dy = y - input[0].Y;
                double distance = dx * dx + dy * dy;
                if (distance > farthest)
                {
                    farthest = distance;
                    anchor = i;
                }
            }
            if (maxX < left || minX > right || maxY < top || minY > bottom)
                return default;
            if (farthest < 1)
                return ring;

            // Use the same anchors and tolerance on both sides of a tile seam.
            int used = Simplify(input[..(anchor + 1)], output, token);
            if (used < 0)
                return ring;
            int second = Simplify(input[anchor..(count + 1)], output[used..], token);
            if (second < 0)
                return ring;
            used += second;
            if (used < 3 || !Simple(output[..used], token) ||
                Area(input[..count]) * Area(output[..used]) <= 0)
                return ring;

            // Keep the simplified ring intact if a cut could split it into multiple parts.
            if (minX < left || maxX > right || minY < top || maxY > bottom)
                used = ClipToTile(output, used, input, left, top, right, bottom, token);
            if (used >= count)
                return ring;
            var result = new BasicGeoposition[used + 1];
            for (int i = 0; i < used; i++)
            {
                token.ThrowIfCancellationRequested();
                var p = output[i];
                result[i] = p.Index >= 0 ? source[p.Index] : new()
                {
                    Longitude = p.X / scale * 360 - 180,
                    Latitude = Math.Atan(Math.Sinh(Math.PI * (1 - 2 * p.Y / scale))) * 180 / Math.PI,
                };
            }
            result[used] = result[0];
            return result;
        }
        finally
        {
            ArrayPool<Point>.Shared.Return(buffer);
        }
    }

    // Emit each segment's start, never its end. Limit subdivision depth for pathological coastlines.
    private static int Simplify(ReadOnlySpan<Point> points, Span<Point> result, CancellationToken token)
    {
        Span<int> ends = stackalloc int[32];
        ends[0] = points.Length - 1;
        int depth = 0, start = 0, used = 0;
        // Repeated splits near the start can rescan a long suffix even with a shallow stack.
        int budget = points.Length * 32;
        while (depth >= 0)
        {
            token.ThrowIfCancellationRequested();
            int end = ends[depth];
            budget -= end - start;
            if (budget < 0)
                return -1;
            var a = points[start];
            double dx = points[end].X - a.X, dy = points[end].Y - a.Y;
            double length = dx * dx + dy * dy;
            double max = 0.25; // half a source pixel, squared
            int split = -1;
            for (int i = start + 1; i < end; i++)
            {
                if ((i & 1023) == 0)
                    token.ThrowIfCancellationRequested();
                double x = points[i].X - a.X, y = points[i].Y - a.Y;
                double t = length == 0 ? 0 : Math.Clamp((x * dx + y * dy) / length, 0, 1);
                x -= t * dx;
                y -= t * dy;
                double error = x * x + y * y;
                if (error > max)
                {
                    max = error;
                    split = i;
                }
            }
            if (split >= 0)
            {
                if (depth + 1 == ends.Length)
                    return -1;
                ends[++depth] = split;
                continue;
            }
            result[used++] = a;
            start = end;
            depth--;
        }
        return used;
    }

    private static double Cross(Point a, Point b, Point c) =>
        (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);

    private static double Area(ReadOnlySpan<Point> ring)
    {
        double area = 0;
        for (int i = 2; i < ring.Length; i++)
            area += Cross(ring[0], ring[i - 1], ring[i]);
        return area;
    }

    private readonly record struct Edge(double Left, double Right, int Index);

    private static bool Simple(ReadOnlySpan<Point> ring, CancellationToken token)
    {
        // Sweep overlapping X ranges only. Abandon hostile inputs rather than spending
        // quadratic time checking a nearly vertical or heavily folded boundary.
        var buffer = ArrayPool<Edge>.Shared.Rent(ring.Length);
        try
        {
            var edges = buffer.AsSpan(0, ring.Length);
            for (int i = 0; i < ring.Length; i++)
            {
                var a = ring[i];
                var b = ring[(i + 1) % ring.Length];
                if (a.X == b.X && a.Y == b.Y)
                    return false;
                edges[i] = new(Math.Min(a.X, b.X), Math.Max(a.X, b.X), i);
            }
            edges.Sort(static (a, b) => a.Left.CompareTo(b.Left));
            int budget = 64 * edges.Length;
            for (int i = 0; i < edges.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                int start = edges[i].Index;
                var a = ring[start];
                var b = ring[(start + 1) % ring.Length];
                for (int j = i + 1; j < edges.Length && edges[j].Left <= edges[i].Right; j++)
                {
                    if (--budget < 0)
                        return false;
                    int other = edges[j].Index;
                    int gap = Math.Abs(start - other);
                    if (gap == 1 || gap == ring.Length - 1)
                        continue;
                    var c = ring[other];
                    var d = ring[(other + 1) % ring.Length];
                    if (Math.Max(a.Y, b.Y) < Math.Min(c.Y, d.Y) || Math.Max(c.Y, d.Y) < Math.Min(a.Y, b.Y))
                        continue;
                    if (Cross(a, b, c) * Cross(a, b, d) <= 0 && Cross(c, d, a) * Cross(c, d, b) <= 0)
                        return false;
                }
            }
            return true;
        }
        finally
        {
            ArrayPool<Edge>.Shared.Return(buffer);
        }
    }

    private static int ClipToTile(Span<Point> points, int count, Span<Point> scratch,
        double left, double top, double right, double bottom, CancellationToken token)
    {
        var temp = ArrayPool<Point>.Shared.Rent(count + 4);
        try
        {
            int n = Clip(points[..count], scratch, true, left, 1);
            if (n >= 3)
                n = Clip(scratch[..n], temp, true, right, -1);
            if (n >= 3)
                n = Clip(temp.AsSpan(0, n), scratch, false, top, 1);
            if (n >= 3)
                n = Clip(scratch[..n], temp, false, bottom, -1);
            if (n < 3 || n > count || !Simple(temp.AsSpan(0, n), token))
                return count;
            temp.AsSpan(0, n).CopyTo(points);
            return n;
        }
        finally
        {
            ArrayPool<Point>.Shared.Return(temp);
        }
    }

    private static int Clip(ReadOnlySpan<Point> ring, Span<Point> result, bool vertical, double edge, int sign)
    {
        int used = 0, crossings = 0;
        var previous = ring[^1];
        double from = sign * ((vertical ? previous.X : previous.Y) - edge);
        foreach (var point in ring)
        {
            double to = sign * ((vertical ? point.X : point.Y) - edge);
            if ((from < 0) != (to < 0))
            {
                if (++crossings > 2)
                    return -1;
                if (from != 0 && to != 0)
                {
                    double t = from / (from - to);
                    result[used++] = vertical
                        ? new(edge, previous.Y + t * (point.Y - previous.Y), -1)
                        : new(previous.X + t * (point.X - previous.X), edge, -1);
                }
            }
            if (to >= 0)
                result[used++] = point;
            previous = point;
            from = to;
        }
        return used;
    }
}
