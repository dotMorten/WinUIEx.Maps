using System.Collections.Concurrent;
using System.Collections.Immutable;

namespace WinUIEx.Maps.Extras;

internal interface IVectorFeatureSource
{
    TileLayerBounds Bounds { get; }
    void RegisterSources(ConcurrentDictionary<string, IVectorFeatureSource> sources);
    void ReadTile(TileRequest request, VectorTileBuilder builder, CancellationToken token);
    ValueTask ReadFeatures(FeatureRequest request, CancellationToken token);
    (ImmutableArray<string> Values, string? NextAfter) GetUniqueValues(string layer, string field,
        string? after = null, CancellationToken token = default);
    const int PageSize = 200;
}

internal sealed class VectorFeatureMosaic
{
    private readonly ImmutableArray<IVectorFeatureSource> _sources;
    private readonly Func<int, IVectorFeatureSource?>? _overviewAtZoom;
    private readonly ConcurrentDictionary<string, IVectorFeatureSource> _lookup;

    internal TileLayerBounds Bounds { get; }

    internal VectorFeatureMosaic(ImmutableArray<IVectorFeatureSource> sources,
        Func<int, IVectorFeatureSource?>? overviewAtZoom = null)
    {
        if (sources.IsDefaultOrEmpty)
            throw new ArgumentException("Select at least one feature source.", nameof(sources));
        _sources = sources;
        _overviewAtZoom = overviewAtZoom;
        // Only overview registration can write after construction.
        _lookup = new(concurrencyLevel: 1, capacity: sources.Length);
        foreach (var source in sources)
        {
            ArgumentNullException.ThrowIfNull(source);
            source.RegisterSources(_lookup);
        }
        Bounds = new(sources.Min(s => s.Bounds.West), sources.Min(s => s.Bounds.South),
            sources.Max(s => s.Bounds.East), sources.Max(s => s.Bounds.North));
    }

    internal ValueTask ReadTile(TileRequest request, CancellationToken token) => ReadTile(request, token, null);

    internal ValueTask ReadTile(TileRequest request, CancellationToken token, GeoPackageLayer.PolygonRules? optimizePolygon)
    {
        token.ThrowIfCancellationRequested();
        var builder = request.CreateVectorTileBuilder();
        var area = request.Bounds;
        if (_overviewAtZoom?.Invoke(request.Zoom) is { } overview)
        {
            overview.RegisterSources(_lookup);
            Append(overview);
        }
        else
        {
            foreach (var source in _sources)
                Append(source);
        }
        return ValueTask.CompletedTask;

        void Append(IVectorFeatureSource source)
        {
            token.ThrowIfCancellationRequested();
            var bounds = source.Bounds;
            if (bounds.West < area.East && bounds.East > area.West &&
                bounds.South < area.North && bounds.North > area.South)
            {
                if (optimizePolygon is not null && source is GeoPackageSource package)
                    package.ReadTile(request, builder, optimizePolygon, token);
                else
                    source.ReadTile(request, builder, token);
            }
        }
    }

    internal ValueTask ReadFeatures(FeatureRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return _lookup[request.Source].ReadFeatures(request, token);
    }
}
