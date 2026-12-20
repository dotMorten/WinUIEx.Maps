using Windows.Foundation;
using WinUIEx.Maps.Rendering;

namespace WinUIEx.Maps;

public sealed partial class MapControl
{
    /// <summary>Finds the closest painted custom vector feature or map element at a control-relative
    /// point in DIPs, or returns null if nothing matches.</summary>
    /// <remarks>Call on the UI thread. No tiles are fetched. Raster and built-in Azure layers are
    /// excluded. Standalone text is selectable, but labels and halos annotating a drawn icon,
    /// line or polygon are ignored. Cancel superseded pointer queries during navigation.</remarks>
    /// <param name="offset">A point relative to the control in DIPs.</param>
    /// <param name="tolerance">Nonnegative search radius in DIPs. Defaults to 1. Zero requires an exact hit.
    /// Equally close hits prefer the topmost draw.</param>
    /// <param name="cancellationToken">Cancels queued or active identification.</param>
    public async Task<MapIdentifyResult?> IdentifyAsync(Point offset, double tolerance = 1,
        CancellationToken cancellationToken = default)
    {
        var query = await QueryMapAsync(offset, tolerance, true, cancellationToken);
        return query.First is { } hit ? ResolveIdentifyHit(hit) : null;
    }

    /// <summary>Finds painted features and elements within the search radius, nearest first and
    /// topmost first for ties. The point and tolerance are in DIPs; the default radius is 1.</summary>
    /// <remarks>Like <see cref="IdentifyAsync"/>, this uses cached data only. Multiple style rules on
    /// one feature produce one result. Queryable records are deduplicated across tiles.</remarks>
    public async Task<IReadOnlyList<MapIdentifyResult>> IdentifyAllAsync(Point offset, double tolerance = 1,
        CancellationToken cancellationToken = default)
    {
        var query = await QueryMapAsync(offset, tolerance, false, cancellationToken);
        if (query.Hits is not { } hits)
            return [];
        var results = new MapIdentifyResult[hits.Count];
        for (int i = 0; i < hits.Count; i++)
            results[i] = ResolveIdentifyHit(hits[i]);
        return results;
    }

    private async Task<IdentifyQuery> QueryMapAsync(Point offset, double tolerance, bool topOnly, CancellationToken token)
    {
        if (!double.IsFinite(tolerance) || tolerance < 0)
            throw new ArgumentOutOfRangeException(nameof(tolerance));
        token.ThrowIfCancellationRequested();
        if (_runtimeResourcesReleased || _panel?.XamlRoot is null ||
            !double.IsFinite(offset.X) || !double.IsFinite(offset.Y))
            return default;
        Point point = TransformToVisual(_panel).TransformPoint(offset);
        var version = _renderer.IdentifyVersion;
        var query = await _renderer.IdentifyAsync(point.X, point.Y, topOnly, tolerance, token);
        token.ThrowIfCancellationRequested();
        // Never resolve old indices against a replacement collection or a different camera.
        return !_runtimeResourcesReleased && version == _renderer.IdentifyVersion ? query : default;
    }

    private MapIdentifyResult ResolveIdentifyHit(IdentifyHit hit) =>
        new(_layers[hit.LayerIndex], hit.Feature is null ? _publishedMapElements[hit.ElementIndex] : null,
            hit.Feature);
}
