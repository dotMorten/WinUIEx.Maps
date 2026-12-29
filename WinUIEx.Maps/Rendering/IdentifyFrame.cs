namespace WinUIEx.Maps.Rendering;

// Published sources must own their data: a UI query can outlive the GPU cache it came from.
internal interface IIdentifySource
{
    void Query(double x, double y, ref IdentifyQuery query);

    bool QueryRadius(double x, double y, double radius, ref IdentifyQuery query) => false;
}

internal enum IdentifyPass { Ground, Labels, Elements }

internal readonly record struct IdentifyHit(int LayerIndex, VectorTileFeature? Feature, int ElementIndex,
    double DistanceSquared = 0, long DrawOrder = 0, IdentifyPass Pass = IdentifyPass.Ground);

internal struct IdentifyQuery(bool topOnly)
{
    internal bool TopOnly { get; } = topOnly;
    internal int LayerIndex { get; set; }
    internal IdentifyPass Pass;
    internal IdentifyHit? First { get; private set; }
    internal List<IdentifyHit>? Hits { get; private set; }
    internal double DistanceSquared;
    internal long SourceOrder;
    internal bool Finished => TopOnly && First is { DistanceSquared: 0 };
    private Dictionary<VectorTileFeature, int>? _features;
    private Dictionary<int, int>? _elements;

    internal bool Hit(VectorTileFeature feature, int drawOrder = 0)
    {
        var hit = new IdentifyHit(LayerIndex, feature, -1, DistanceSquared, SourceOrder + drawOrder, Pass);
        if (!TopOnly)
        {
            _features ??= new(ReferenceEqualityComparer.Instance);
            if (!_features.TryAdd(feature, Hits?.Count ?? 0))
                return Update(_features[feature], hit);
        }
        return Record(hit);
    }

    internal bool Hit(int elementIndex, int drawOrder = 0)
    {
        var hit = new IdentifyHit(LayerIndex, null, elementIndex, DistanceSquared, SourceOrder + drawOrder, Pass);
        if (!TopOnly)
        {
            _elements ??= [];
            if (!_elements.TryAdd(elementIndex, Hits?.Count ?? 0))
                return Update(_elements[elementIndex], hit);
        }
        return Record(hit);
    }

    private bool Update(int index, IdentifyHit hit)
    {
        if (hit.DistanceSquared < Hits![index].DistanceSquared ||
            (hit.DistanceSquared == Hits[index].DistanceSquared && hit.Pass == Hits[index].Pass &&
             hit.DrawOrder > Hits[index].DrawOrder))
            Hits[index] = hit;
        return false;
    }

    private bool Record(IdentifyHit hit)
    {
        if (First is not { } first || hit.DistanceSquared < first.DistanceSquared ||
            (hit.DistanceSquared == first.DistanceSquared && hit.Pass == first.Pass && hit.LayerIndex == first.LayerIndex &&
             hit.DrawOrder > first.DrawOrder))
            First = hit;
        if (TopOnly)
            return true;
        (Hits ??= []).Add(hit);
        return false;
    }

    internal void Finish()
    {
        if (Hits is { Count: > 1 })
        {
            Hits = Hits.OrderBy(h => h.DistanceSquared).ThenByDescending(h => h.Pass).ThenByDescending(h => h.LayerIndex)
                .ThenByDescending(h => h.DrawOrder).ToList();
            HashSet<FeatureQueryKey>? seen = null;
            Hits.RemoveAll(hit => hit.Feature is KeyedVectorTileFeature keyed && !(seen ??= []).Add(keyed.QueryKey));
        }
        _elements = null;
        _features = null;
    }

    internal void BeginLayer(int index)
    {
        if (LayerIndex != index)
        {
            _features?.Clear();
            _elements?.Clear();
            LayerIndex = index;
        }
    }
}

internal sealed class IdentifyFrame(int layerIndex)
{
    private readonly List<IIdentifySource> _entries = [];
    private readonly List<(int Order, IIdentifySource Source)> _geometry = [];

    internal void Add(IIdentifySource source) => _entries.Add(source);

    internal void AddGeometry(int order, IIdentifySource source) => _geometry.Add((order, source));

    internal void FinishGeometry()
    {
        foreach (var entry in _geometry.OrderBy(item => item.Order))
            Add(entry.Source);
        _geometry.Clear();
    }

    internal void Query(double x, double y, double tolerance, RenderSurfaceSize surface,
        ref IdentifyQuery query, CancellationToken token)
    {
        query.BeginLayer(layerIndex);
        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            query.DistanceSquared = 0;
            query.SourceOrder = (long)i << 32;
            var source = _entries[i];
            source.Query(x, y, ref query);
            if (query.Finished)
                return;
            if (tolerance <= 0)
                continue;
            // Sample texture holes and depth at actual device pixels, but compare in DIPs.
            double radius = query.TopOnly && query.First is { } best
                ? Math.Min(tolerance, Math.Sqrt(best.DistanceSquared)) : tolerance;
            if (source.QueryRadius(x, y, radius, ref query))
                continue;
            int left = (int)Math.Max(0, Math.Ceiling((x - radius) * surface.ScaleX - 0.5));
            int top = (int)Math.Max(0, Math.Ceiling((y - radius) * surface.ScaleY - 0.5));
            int right = (int)Math.Min(surface.PixelWidth - 1, (x + radius) * surface.ScaleX - 0.5);
            int bottom = (int)Math.Min(surface.PixelHeight - 1, (y + radius) * surface.ScaleY - 0.5);
            for (int row = top; row <= bottom; row++)
            {
                token.ThrowIfCancellationRequested();
                double py = (row + 0.5) / surface.ScaleY;
                for (int column = left; column <= right; column++)
                {
                    double px = (column + 0.5) / surface.ScaleX;
                    double d = (px - x) * (px - x) + (py - y) * (py - y);
                    if (d == 0 || d > tolerance * tolerance ||
                        (query.TopOnly && query.First is { } nearest && d > nearest.DistanceSquared))
                        continue;
                    query.DistanceSquared = d;
                    source.Query(px, py, ref query);
                }
            }
        }
    }
}
