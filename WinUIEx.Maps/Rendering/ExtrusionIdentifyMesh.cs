using System.Numerics;

namespace WinUIEx.Maps.Rendering;

internal readonly record struct ExtrusionIdentifyBatch(ExtrusionIdentifyMesh Mesh, Vector4 Origin,
    Vector4 Clip, Vector4 PatternTransform, MapIconPixelData? Pattern);

// Each style composites a single depth-tested surface, even for partially opaque layers.
internal sealed class ExtrusionIdentifySource(ExtrusionIdentifyBatch[] batches,
    double width, double height, double heading, double pitch) : IIdentifySource
{
    public void Query(double x, double y, ref IdentifyQuery query)
    {
        // Invert the extrusion vertex shader. Along this ray the parameter in DIPs
        // is clip-space W, so all tile levels share a near plane and depth ordering.
        float distance = (float)MapCamera.GetPerspectiveDistance(height);
        float u = (float)((x - width / 2) / distance), v = (float)((y - height / 2) / distance);
        float ch = (float)Math.Cos(heading), sh = (float)Math.Sin(heading);
        float cp = (float)Math.Cos(pitch), sp = (float)Math.Sin(pitch);
        Vector3 eye = new(-sh * sp * distance, ch * sp * distance, cp * distance);
        float dy = v * cp - sp;
        Vector3 direction = new(ch * u - sh * dy, sh * u + ch * dy, -v * sp - cp);
        VectorTileFeature? feature = null;
        float depth = 1;
        foreach (ref readonly var batch in batches.AsSpan())
        {
            Vector3 origin = (eye - new Vector3(batch.Origin.X, batch.Origin.Y, 0)) / batch.Origin.Z;
            batch.Mesh.Intersect(batch, origin, direction, ref depth, ref feature);
        }
        if (feature is not null)
            query.Hit(feature);
    }
}

// Worker-built tile-local BVH. Keep only positions and optional UVs from the
// clipped mesh; neither camera motion nor hover requires rebuilding triangles.
internal sealed class ExtrusionIdentifyMesh
{
    internal readonly record struct Range(int Start, int End, VectorTileFeature Feature);
    private readonly record struct Entry(Range Range, Vector3 Min, Vector3 Max);
    private sealed record Node(Vector3 Min, Vector3 Max, int Start, int End, Node? Left, Node? Right);
    private readonly Vector3[] _positions;
    private readonly Vector2[]? _uv;
    private readonly Entry[] _entries;
    private readonly Node _root;

    internal ExtrusionIdentifyMesh(ReadOnlySpan<VectorExtrusionVertex> vertices, List<Range> ranges,
        bool patterned, CancellationToken cancellationToken)
    {
        _positions = new Vector3[vertices.Length];
        _uv = patterned ? new Vector2[vertices.Length] : null;
        List<Entry> entries = new(ranges.Count);
        foreach (var range in ranges)
        {
            // Subdivide unusually large buildings so a single polygon cannot
            // force a full tile triangle scan.
            for (int start = range.Start; start < range.End; start += 48)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int end = Math.Min(start + 48, range.End);
                Vector3 min = vertices[start].Position, max = min;
                for (int i = start; i < end; i++)
                {
                    Vector3 position = _positions[i] = vertices[i].Position;
                    min = Vector3.Min(min, position);
                    max = Vector3.Max(max, position);
                    if (_uv is not null)
                        _uv[i] = vertices[i].Texture;
                }
                entries.Add(new(new(start, end, range.Feature), min, max));
            }
        }
        _entries = entries.ToArray();
        _root = Build(0, _entries.Length, cancellationToken);
    }

    internal void CollectOwners(MapRenderer.NonTextFeatures drawn)
    {
        foreach (var entry in _entries)
            drawn.Add(entry.Range.Feature);
    }

    private Node Build(int start, int end, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Vector3 min = _entries[start].Min, max = _entries[start].Max;
        for (int i = start + 1; i < end; i++)
        {
            min = Vector3.Min(min, _entries[i].Min);
            max = Vector3.Max(max, _entries[i].Max);
        }
        if (end - start <= 8)
            return new(min, max, start, end, null, null);
        Span<Entry> entries = _entries.AsSpan(start, end - start);
        if (max.X - min.X > max.Y - min.Y)
            entries.Sort(static (a, b) => (a.Min.X + a.Max.X).CompareTo(b.Min.X + b.Max.X));
        else
            entries.Sort(static (a, b) => (a.Min.Y + a.Max.Y).CompareTo(b.Min.Y + b.Max.Y));
        int mid = (start + end) / 2;
        return new(min, max, start, end, Build(start, mid, cancellationToken), Build(mid, end, cancellationToken));
    }

    internal void Intersect(ExtrusionIdentifyBatch batch, Vector3 origin, Vector3 direction,
        ref float depth, ref VectorTileFeature? feature)
    {
        int last = -1;
        float nearest = depth;
        VectorTileFeature? match = null;
        Visit(_root);
        if (match is not null)
        {
            depth = nearest;
            feature = match;
        }

        void Visit(Node node)
        {
            if (!Intersects(node.Min, node.Max))
                return;
            if (node.Left is not null)
            {
                Visit(node.Left);
                Visit(node.Right!);
                return;
            }
            for (int j = node.Start; j < node.End; j++)
            {
                ref readonly var entry = ref _entries[j];
                if (!Intersects(entry.Min, entry.Max))
                    continue;
                for (int i = entry.Range.Start; i < entry.Range.End; i += 3)
                {
                    // Two-sided ray/triangle intersection gives perspective-correct
                    // barycentrics for the pixel shader's tile clip and pattern.
                    Vector3 a = _positions[i], ab = _positions[i + 1] - a, ac = _positions[i + 2] - a;
                    Vector3 p = Vector3.Cross(direction, ac);
                    float det = Vector3.Dot(ab, p);
                    if (det == 0)
                        continue;
                    Vector3 offset = origin - a;
                    float u = Vector3.Dot(offset, p) / det;
                    if (u < 0 || u > 1)
                        continue;
                    Vector3 q = Vector3.Cross(offset, ab);
                    float v = Vector3.Dot(direction, q) / det;
                    if (v < 0 || u + v > 1)
                        continue;
                    float w = Vector3.Dot(ac, q) / det * batch.Origin.Z;
                    float z = 1 - 1 / w;
                    // D32_FLOAT, LESS_EQUAL: later triangles win equal depth.
                    if (!(w >= 1 && z <= nearest) || (z == nearest && i < last))
                        continue;
                    Vector3 hit = a + u * ab + v * ac;
                    if (hit.X < batch.Clip.X || hit.Y < batch.Clip.Y ||
                        hit.X > batch.Clip.Z || hit.Y > batch.Clip.W)
                        continue;
                    if (_uv is not null)
                    {
                        if (batch.Pattern is not { } pattern)
                            continue;
                        Vector2 uv = (_uv[i] * (1 - u - v) + _uv[i + 1] * u + _uv[i + 2] * v) *
                            batch.PatternTransform.X;
                        if (ab.Z == 0 && ac.Z == 0)
                            uv += new Vector2(batch.PatternTransform.Y, batch.PatternTransform.Z);
                        if (!float.IsFinite(uv.X) || !float.IsFinite(uv.Y) ||
                            IdentifyTexture.Sample(pattern.Pixels, pattern.Width, pattern.Height,
                                uv.X, uv.Y, wrap: true) < 0.001f)
                            continue;
                    }
                    nearest = z;
                    last = i;
                    match = entry.Range.Feature;
                }
            }
        }

        bool Intersects(Vector3 min, Vector3 max)
        {
            float near = 1 / batch.Origin.Z, far = float.PositiveInfinity;
            for (int axis = 0; axis < 3; axis++)
            {
                if (direction[axis] == 0)
                {
                    if (origin[axis] < min[axis] || origin[axis] > max[axis])
                        return false;
                    continue;
                }
                float a = (min[axis] - origin[axis]) / direction[axis];
                float b = (max[axis] - origin[axis]) / direction[axis];
                near = Math.Max(near, Math.Min(a, b));
                far = Math.Min(far, Math.Max(a, b));
                if (near > far)
                    return false;
            }
            return true;
        }
    }
}
