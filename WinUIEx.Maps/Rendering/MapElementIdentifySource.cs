using System.Numerics;

namespace WinUIEx.Maps.Rendering;

/// <summary>
/// Screen primitives from one map-elements layer, rebuilt in draw order on a query
/// worker and read without mutation thereafter. No GPU or XAML resources are retained.
/// </summary>
internal sealed class MapElementIdentifySource(double width, double height) : IIdentifySource
{
    private const int CellSize = 64;
    private readonly List<Primitive> _primitives = [];
    private readonly Dictionary<(int X, int Y), List<int>> _cells = [];
    private readonly List<int> _large = [];

    internal bool IsEmpty => _primitives.Count == 0;

    internal void AddIcon(in MapIconSnapshot icon, MapViewportPoint origin, MapIconPixelData pixels)
    {
        if (!icon.IsEnabled || icon.Width == 0 || icon.Height == 0)
            return;

        Vector2 topLeft = new((float)origin.X, (float)origin.Y);
        Vector2 size = new(icon.Width, icon.Height);
        Add(new(icon.ElementIndex, topLeft, size, default, pixels), topLeft, topLeft + size);
    }

    internal void AddTriangles(in MapGeometrySnapshot snapshot, ReadOnlySpan<MapScreenPoint> points,
        CancellationToken token = default)
    {
        if (!snapshot.IsEnabled)
            return;

        for (int i = 0; i + 2 < points.Length; i += 3)
        {
            if ((i & 255) == 0)
                token.ThrowIfCancellationRequested();
            Vector2 a = Position(points[i]), b = Position(points[i + 1]), c = Position(points[i + 2]);
            Add(new(snapshot.ElementIndex, a, b, c, null),
                Vector2.Min(a, Vector2.Min(b, c)), Vector2.Max(a, Vector2.Max(b, c)));
        }

        static Vector2 Position(MapScreenPoint p) => new((float)p.X, (float)p.Y);
    }

    private void Add(Primitive primitive, Vector2 min, Vector2 max)
    {
        if (max.X < 0 || max.Y < 0 || min.X >= width || min.Y >= height)
            return;

        int index = _primitives.Count;
        _primitives.Add(primitive);
        int left = (int)(Math.Max(0, min.X) / CellSize);
        int top = (int)(Math.Max(0, min.Y) / CellSize);
        int right = (int)(Math.Min(width, max.X) / CellSize);
        int bottom = (int)(Math.Min(height, max.Y) / CellSize);
        // Bound index fan-out for long diagonals and viewport-spanning polygon fills.
        if ((right - left + 1) * (bottom - top + 1) > 64)
        {
            _large.Add(index);
            return;
        }
        for (int y = top; y <= bottom; y++)
        {
            for (int x = left; x <= right; x++)
            {
                if (!_cells.TryGetValue((x, y), out List<int>? cell))
                    _cells.Add((x, y), cell = []);
                cell.Add(index);
            }
        }
    }

    public void Query(double x, double y, ref IdentifyQuery query)
    {
        if (!(x >= 0 && x < width && y >= 0 && y < height))
            return;

        _cells.TryGetValue(((int)(x / CellSize), (int)(y / CellSize)), out List<int>? cell);
        int local = (cell?.Count ?? 0) - 1, large = _large.Count - 1;
        int lastHit = -1;
        while (local >= 0 || large >= 0)
        {
            // Merge the two ordered lists back to front. Fill, joins and stroke for
            // the same element are consecutive, and should produce only one hit.
            int index = local >= 0 && (large < 0 || cell![local] > _large[large])
                ? cell![local--]
                : _large[large--];
            Primitive primitive = _primitives[index];
            if (primitive.ElementIndex != lastHit && primitive.Contains(x, y))
            {
                lastHit = primitive.ElementIndex;
                if (query.Hit(lastHit, index))
                    return;
            }
        }
    }

    private readonly record struct Primitive(
        int ElementIndex, Vector2 A, Vector2 B, Vector2 C, MapIconPixelData? Pixels)
    {
        internal bool Contains(double x, double y)
        {
            if (Pixels is null)
                return IdentifyTriangle.Contains(A, B, C, x, y, out _, out _);

            // Icon instances are unrotated. A is the projected origin and B the
            // logical size; the raster dimensions can differ at non-unit DPI.
            double u = (x - A.X) / B.X;
            double v = (y - A.Y) / B.Y;
            return u >= 0 && u < 1 && v >= 0 && v < 1 &&
                IdentifyTexture.Sample(Pixels.Pixels, Pixels.Width, Pixels.Height, u, v) > 0;
        }
    }
}
