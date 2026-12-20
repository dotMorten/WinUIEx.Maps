using System.Numerics;

namespace WinUIEx.Maps.Rendering;

internal static class IdentifyTriangle
{
    internal static double EdgeDistanceSquared(Vector2 a, Vector2 b, Vector2 c, double x, double y)
    {
        if ((b.X - a.X) * (c.Y - a.Y) == (b.Y - a.Y) * (c.X - a.X))
            return double.PositiveInfinity;
        return Math.Min(Segment(a, b), Math.Min(Segment(b, c), Segment(c, a)));

        double Segment(Vector2 start, Vector2 end)
        {
            double dx = end.X - start.X, dy = end.Y - start.Y;
            double px = x - start.X, py = y - start.Y;
            double t = Math.Clamp((px * dx + py * dy) / (dx * dx + dy * dy), 0, 1);
            px -= t * dx;
            py -= t * dy;
            return px * px + py * py;
        }
    }

    internal static bool Contains(Vector2 a, Vector2 b, Vector2 c, double x, double y,
        out double weightB, out double weightC)
    {
        double bx = (double)b.X - a.X, by = (double)b.Y - a.Y;
        double cx = (double)c.X - a.X, cy = (double)c.Y - a.Y;
        double area = bx * cy - by * cx;
        x -= a.X;
        y -= a.Y;
        weightB = (x * cy - y * cx) / area;
        weightC = (bx * y - by * x) / area;
        return area != 0 && weightB >= 0 && weightC >= 0 && weightB + weightC <= 1;
    }
}

internal sealed partial class MapRenderer
{
    private static void BuildIdentifyGeometry(IdentifyFrame frame, IdentifyLayer layer,
        MapScene scene, NonTextFeatures? drawn, CancellationToken token)
    {
        Dictionary<VectorPolygonBatchKey, NativeGeometryBuffer> polygons = [];
        Dictionary<VectorPolygonBatchKey, List<TileVertex>> patterns = [];
        Dictionary<VectorLineBatchKey, NativeGeometryBuffer> lines = [];
        List<VectorPolygonBatchKey> polygonOrder = [];
        List<VectorLineBatchKey> lineOrder = [];
        Dictionary<object, FeatureRuns> runs = new(ReferenceEqualityComparer.Instance);
        Dictionary<Array, VectorTileFeature> owners = new(ReferenceEqualityComparer.Instance);
        try
        {
            foreach (var tile in layer.Tiles)
            {
                token.ThrowIfCancellationRequested();
                if (tile.GeometryOpacity <= 0 ||
                    (tile.Lines.Lines.Length == 0 && tile.Polygons.Polygons.Length == 0))
                    continue;
                // Resolved styles share decoded path/ring arrays. Recover ownership here,
                // without adding feature references or callbacks to the rendering path.
                owners.Clear();
                foreach (var feature in tile.Features.Features)
                {
                    token.ThrowIfCancellationRequested();
                    if (tile.Lines.Lines.Length != 0)
                        foreach (var path in feature.EnumerateLinePaths())
                            owners[path.Points] = feature;
                    if (tile.Polygons.Polygons.Length != 0)
                        foreach (var polygon in feature.Polygons)
                            owners[polygon.Rings] = feature;
                }

                foreach (var polygon in tile.Polygons.Polygons)
                {
                    token.ThrowIfCancellationRequested();
                    if (!owners.TryGetValue(polygon.Rings, out var feature))
                        continue;
                    var style = polygon.Style;
                    if (style.HasPattern)
                    {
                        VectorPolygonBatchKey key = new(polygon.StyleLayerOrder, VectorPolygonBatchKind.Pattern,
                            default, style.PatternTextureId, style.Opacity * tile.GeometryOpacity);
                        if (!patterns.TryGetValue(key, out var vertices))
                        {
                            patterns.Add(key, vertices = []);
                            polygonOrder.Add(key);
                        }
                        AppendProjectedVectorPolygonPattern(polygon.FillTriangles, tile.Tile,
                            scene.ViewportWidth, scene.ViewportHeight, scene.Heading, scene.Pitch, 0,
                            style.PatternWidth, style.PatternHeight, style.TranslateX, style.TranslateY,
                            style.TranslateAnchor, vertices);
                        Record(vertices, vertices.Count, feature);
                    }
                    else
                    {
                        VectorPolygonBatchKey key = new(polygon.StyleLayerOrder, VectorPolygonBatchKind.Fill,
                            style.Color * (float)tile.GeometryOpacity);
                        var buffer = GetOrCreatePolygonBuffer(key, polygons, polygonOrder);
                        AppendProjectedVectorPolygonTriangles(polygon.FillTriangles, tile.Tile,
                            scene.ViewportWidth, scene.ViewportHeight, scene.Heading, scene.Pitch, 0,
                            style.TranslateX, style.TranslateY, style.TranslateAnchor, buffer);
                        Record(buffer, buffer.Count, feature);
                    }
                    if (style.Antialias && style.OutlineColor is Vector4 outline && outline.W > 0)
                    {
                        VectorPolygonBatchKey key = new(polygon.StyleLayerOrder, VectorPolygonBatchKind.Outline,
                            outline * (float)tile.GeometryOpacity);
                        var buffer = GetOrCreatePolygonBuffer(key, polygons, polygonOrder);
                        AppendVectorPolygonOutlineTriangles(polygon.Rings, tile.Tile,
                            scene.ViewportWidth, scene.ViewportHeight, scene.Heading, scene.Pitch, 0,
                            new(key.Color, 1, VectorLineCap.Butt, VectorLineJoin.Miter),
                            style.TranslateX, style.TranslateY, style.TranslateAnchor, buffer);
                        Record(buffer, buffer.Count, feature);
                    }
                }
                foreach (var line in tile.Lines.Lines)
                {
                    token.ThrowIfCancellationRequested();
                    if (!owners.TryGetValue(line.Points, out var feature))
                        continue;
                    var style = PrepareVectorLineForRasterization(line.Style);
                    if (AppendVectorTileLineTriangles(line, style, tile.Tile, scene.ViewportWidth,
                        scene.ViewportHeight, scene.Heading, scene.Pitch, tile.GeometryOpacity,
                        lines, lineOrder) == 0)
                        continue;
                    if (style.Gradient.IsDefaultOrEmpty && style.Blur <= 0)
                    {
                        var buffer = lines[new(line.StyleLayerOrder, 3, style.Color * (float)tile.GeometryOpacity)];
                        Record(buffer, buffer.Count, feature);
                    }
                    else
                    {
                        // Blurs and gradients may write several passes/colors per path.
                        foreach (var (key, buffer) in lines)
                            if (key.StyleLayerOrder == line.StyleLayerOrder)
                                Record(buffer, buffer.Count, feature);
                    }
                }
            }
            polygonOrder.Sort(CompareVectorPolygonBatches);
            foreach (var key in polygonOrder)
            {
                token.ThrowIfCancellationRequested();
                if (key.Kind == VectorPolygonBatchKind.Pattern)
                {
                    var vertices = patterns[key];
                    if (key.Opacity > 0 && vertices.Count != 0 && layer.Textures.TryGetValue(key.TextureId, out var texture))
                    {
                        runs[vertices].CollectOwners(drawn);
                        frame.AddGeometry(Order(key.StyleLayerOrder),
                            new GeometryIdentifySource(vertices, runs[vertices], texture, token));
                    }
                }
                else if (key.Color.W > 0)
                    Add(key.StyleLayerOrder, polygons[key]);
            }
            lineOrder.Sort(CompareVectorLineBatches);
            foreach (var key in lineOrder)
            {
                token.ThrowIfCancellationRequested();
                if (key.Color.W > 0)
                    Add(key.StyleLayerOrder, lines[key]);
            }
        }
        finally
        {
            foreach (var buffer in polygons.Values)
                buffer.Dispose();
            foreach (var buffer in lines.Values)
                buffer.Dispose();
        }

        void Record(object buffer, int count, VectorTileFeature feature)
        {
            if (count == 0)
                return;
            if (!runs.TryGetValue(buffer, out var ranges))
                runs.Add(buffer, ranges = new());
            ranges.Record(count, feature);
        }

        // The flat renderer draws all polygon batches before all line batches.
        // Only the extrusion pass interleaves them by style layer.
        int Order(int styleOrder) => layer.Extrusions is null ? 0 : styleOrder;

        void Add(int order, NativeGeometryBuffer buffer)
        {
            if (buffer.Count > 0)
            {
                runs[buffer].CollectOwners(drawn);
                frame.AddGeometry(Order(order), runs[buffer].Build(buffer, token));
            }
        }
    }

    internal sealed class FeatureRuns
    {
        private readonly List<(int End, VectorTileFeature Feature)> _runs = [];

        internal void Record(int count, VectorTileFeature feature)
        {
            if (count > 0 && (_runs.Count == 0 || _runs[^1].End != count))
                _runs.Add((count, feature));
        }

        internal void CollectOwners(NonTextFeatures? drawn)
        {
            if (drawn is not null)
                foreach (var run in _runs)
                    drawn.Add(run.Feature);
        }

        internal VectorTileFeature At(int vertex, ref int cursor)
        {
            while (_runs[cursor].End <= vertex)
                cursor++;
            return _runs[cursor].Feature;
        }

        internal IIdentifySource Build(NativeGeometryBuffer buffer, CancellationToken token) =>
            new GeometryIdentifySource(buffer, this, token);
    }

    // Keep the actual float positions independently of native/GPU lifetimes. Each node
    // bounds a contiguous range, so right-first traversal preserves reverse draw order
    // without sorting candidates or allocating on the query thread.
    private sealed class GeometryIdentifySource : IIdentifySource
    {
        private const int LeafSize = 8;
        private readonly record struct Triangle(Vector2 A, Vector2 B, Vector2 C, VectorTileFeature Feature);
        private readonly record struct Bounds(Vector2 Min, Vector2 Max);
        private readonly Triangle[] _triangles;
        private readonly Bounds[] _bounds;
        private readonly Vector2[]? _uv;
        private readonly MapIconPixelData? _pattern;

        internal GeometryIdentifySource(NativeGeometryBuffer buffer, FeatureRuns features,
            CancellationToken cancellationToken)
        {
            _triangles = new Triangle[buffer.Count / 3];
            int index = 0, cursor = 0;
            foreach (var chunk in buffer.Chunks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                for (int i = 0; i + 2 < chunk.Count; i += 3)
                {
                    _triangles[index] = new(chunk.Position(i), chunk.Position(i + 1),
                        chunk.Position(i + 2), features.At(index * 3, ref cursor));
                    index++;
                }
            }
            GC.KeepAlive(buffer);
            _bounds = BuildIndex(cancellationToken);
        }

        internal GeometryIdentifySource(List<TileVertex> vertices, FeatureRuns features, MapIconPixelData pattern,
            CancellationToken token)
        {
            _pattern = pattern;
            _uv = new Vector2[vertices.Count];
            _triangles = new Triangle[vertices.Count / 3];
            int cursor = 0;
            for (int i = 0; i < vertices.Count; i++)
                _uv[i] = vertices[i].TextureCoordinate;
            for (int i = 0; i < _triangles.Length; i++)
                _triangles[i] = new(vertices[i * 3].Position, vertices[i * 3 + 1].Position,
                    vertices[i * 3 + 2].Position, features.At(i * 3, ref cursor));
            _bounds = BuildIndex(token);
        }

        private Bounds[] BuildIndex(CancellationToken cancellationToken)
        {
            int leaves = (_triangles.Length + LeafSize - 1) / LeafSize;
            Bounds[] bounds = new Bounds[2 * BitOperations.RoundUpToPowerOf2((uint)leaves)];
            Build(1, 0, _triangles.Length);
            return bounds;

            Bounds Build(int node, int start, int end)
            {
                if (end - start > LeafSize)
                {
                    int middle = start + (end - start) / 2;
                    Bounds left = Build(node * 2, start, middle);
                    Bounds right = Build(node * 2 + 1, middle, end);
                    return bounds[node] = new(Vector2.Min(left.Min, right.Min), Vector2.Max(left.Max, right.Max));
                }
                cancellationToken.ThrowIfCancellationRequested();
                Vector2 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
                for (int i = start; i < end; i++)
                {
                    ref readonly var t = ref _triangles[i];
                    min = Vector2.Min(min, Vector2.Min(t.A, Vector2.Min(t.B, t.C)));
                    max = Vector2.Max(max, Vector2.Max(t.A, Vector2.Max(t.B, t.C)));
                }
                return bounds[node] = new(min, max);
            }
        }

        public void Query(double x, double y, ref IdentifyQuery query) =>
            Visit(1, 0, _triangles.Length, x, y, 0, ref query);

        public bool QueryRadius(double x, double y, double radius, ref IdentifyQuery query)
        {
            if (_pattern is not null)
                return false;
            Visit(1, 0, _triangles.Length, x, y, radius, ref query);
            return true;
        }

        private bool Visit(int node, int start, int end, double x, double y, double radius, ref IdentifyQuery query)
        {
            ref readonly var bounds = ref _bounds[node];
            if (x + radius < bounds.Min.X || x - radius > bounds.Max.X ||
                y + radius < bounds.Min.Y || y - radius > bounds.Max.Y)
                return false;
            if (end - start > LeafSize)
            {
                int middle = start + (end - start) / 2;
                return Visit(node * 2 + 1, middle, end, x, y, radius, ref query) ||
                    Visit(node * 2, start, middle, x, y, radius, ref query);
            }
            for (int i = end - 1; i >= start; i--)
            {
                ref readonly var t = ref _triangles[i];
                if (radius > 0)
                {
                    double distance = IdentifyTriangle.EdgeDistanceSquared(t.A, t.B, t.C, x, y);
                    if (distance <= radius * radius)
                    {
                        query.DistanceSquared = distance;
                        query.Hit(t.Feature, i);
                    }
                    continue;
                }
                if (!IdentifyTriangle.Contains(t.A, t.B, t.C, x, y, out double b, out double c))
                    continue;
                if (_pattern is not null)
                {
                    int first = i * 3;
                    Vector2 uv = _uv![first] * (float)(1 - b - c) +
                        _uv[first + 1] * (float)b + _uv[first + 2] * (float)c;
                    if (IdentifyTexture.Sample(_pattern.Pixels, _pattern.Width, _pattern.Height,
                        uv.X, uv.Y, wrap: true) <= 0)
                        continue;
                }
                if (query.Hit(t.Feature, i))
                    return true;
            }
            return false;
        }
    }
}
