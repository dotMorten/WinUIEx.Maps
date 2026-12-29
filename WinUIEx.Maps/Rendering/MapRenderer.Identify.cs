using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Runtime.CompilerServices;
using WinUIEx.Maps.Rendering.Diagnostics;

namespace WinUIEx.Maps.Rendering;

internal sealed partial class MapRenderer
{
    // Keep even the synchronization and cache storage off renderers that never identify.
    private sealed class IdentifyState
    {
        internal static readonly ConditionalWeakTable<MapRenderer, IdentifyState> Instances = new();
        internal readonly SemaphoreSlim Gate = new(1);
        internal WeakReference<IdentifySnapshot>? Cache;
    }

    internal (MapScene? Scene, long Plan, object Icons, MapGeometrySnapshot[] Geometry, int Epoch) IdentifyVersion =>
        (Volatile.Read(ref _scene), Volatile.Read(ref _layerRenderPlanVersion),
            _mapIcons.Publication, Volatile.Read(ref _mapGeometries), Volatile.Read(ref _deviceEpoch));

    private readonly record struct IdentifyTile(VisibleTile Tile, VectorTileFeatureCollection Features,
        VectorLineResolution Lines, VectorPolygonResolution Polygons, VectorSymbolResolution Symbols,
        double Opacity, double GeometryOpacity);

    private sealed partial class IdentifyLayer(LayerRenderSnapshot layer, RenderSurfaceSize surface,
        int samples, Dictionary<long, MapIconPixelData> textures)
    {
        internal LayerRenderSnapshot Layer { get; } = layer;
        internal RenderSurfaceSize Surface { get; } = surface;
        internal int Samples { get; } = samples;
        internal Dictionary<long, MapIconPixelData> Textures { get; } = textures;
        internal IdentifyTile[] Tiles = [];
        internal MapIconSnapshot[] Icons = [];
        internal MapGeometrySnapshot[] Geometries = [];
        internal IdentifyFrame? Frame;
        internal IdentifyFrame? Labels;
    }

    private readonly record struct IdentifyKey(MapScene Scene, long Plan, long Tiles,
        long Textures, double TextScale, RenderSurfaceSize Surface, int Samples, int Epoch);

    private sealed record IdentifySnapshot(IdentifyKey Key, List<IdentifyLayer> Layers)
    {
        internal List<LabelCollisionRectangle> HigherLabels { get; } = [];
    }

    internal async Task<IdentifyQuery> IdentifyAsync(double x, double y, bool topOnly,
        double tolerance = 1, CancellationToken token = default)
    {
        var state = IdentifyState.Instances.GetValue(this, static _ => new());
        await state.Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => Identify(state, x, y, topOnly, tolerance, token), token).ConfigureAwait(false);
        }
        finally
        {
            state.Gate.Release();
        }
    }

    private IdentifyQuery Identify(IdentifyState state, double x, double y, bool topOnly, double tolerance,
        CancellationToken token)
    {
        bool trace = MapControlEventSource.Log.IsEnabled(EventLevel.Verbose, MapControlEventSource.Keywords.Frames);
        long start = trace ? Stopwatch.GetTimestamp() : 0;
        IdentifyQuery query = new(topOnly);
        IdentifySnapshot snapshot;
        lock (RenderLock)
        {
            token.ThrowIfCancellationRequested();
            if (_scene is not { } scene || !(x >= 0 && y >= 0 && x < scene.ViewportWidth && y < scene.ViewportHeight))
                return query;
            IdentifyKey key = new(scene, _layerRenderPlanVersion,
                _vectorTileVersion, _iconTextureVersion, Volatile.Read(ref _textScaleFactor), SurfaceSize,
                RenderSampleCount, _deviceEpoch);
            snapshot = state.Cache is { } cache && cache.TryGetTarget(out var cached) && cached.Key == key
                ? cached : CaptureIdentifySnapshot(state, key, token);
        }

        if (snapshot.Layers.Find(input => input.Layer.Kind == LayerRenderKind.MapElements) is { } previous)
        {
            lock (_mapElementsSync)
            {
                if (previous.Geometries != _mapGeometries || !_mapIcons.MatchesForIdentify(previous.Icons))
                {
                    var icons = _mapIcons.CopyForIdentify();
                    foreach (var input in snapshot.Layers)
                    {
                        if (input.Layer.Kind != LayerRenderKind.MapElements)
                            continue;
                        input.Icons = icons;
                        input.Geometries = _mapGeometries;
                        input.Frame = null;
                    }
                }
            }
        }

        // Only the query worker touches Frame. A cancelled build never publishes a partial index.
        foreach (var layer in snapshot.Layers)
        {
            token.ThrowIfCancellationRequested();
            if (layer.Frame is null)
            {
                IdentifyFrame frame = new(layer.Layer.LayerIndex);
                if (layer.Layer.Kind == LayerRenderKind.MapElements)
                    BuildIdentifyElements(frame, layer, snapshot.Key.Scene, token);
                else
                {
                    NonTextFeatures? drawn = layer.Tiles.Any(t => t.Symbols.Symbols.Any(s => s.Kind == VectorSymbolKind.Text))
                        ? new() : null;
                    BuildIdentifyGeometry(frame, layer, snapshot.Key.Scene, drawn, token);
                    BuildIdentifyExtrusions(frame, layer, snapshot.Key.Scene, drawn, token);
                    frame.FinishGeometry();
                    IdentifyFrame labels = new(layer.Layer.LayerIndex);
                    BuildIdentifySymbols(frame, labels, layer, snapshot.Key.Scene, drawn, snapshot.HigherLabels, token);
                    layer.Labels = labels;
                }
                layer.Frame = frame;
            }
            query.Pass = layer.Layer.Kind == LayerRenderKind.MapElements ? IdentifyPass.Elements : IdentifyPass.Labels;
            (layer.Labels ?? layer.Frame).Query(x, y, tolerance, layer.Surface, ref query, token);
            if (query.Finished)
                break;
        }
        if (!query.Finished)
        {
            // Every vector layer now has its own immutable hit index.
            snapshot.HigherLabels.Clear();
            query.Pass = IdentifyPass.Ground;
            foreach (var layer in snapshot.Layers)
            {
                if (layer.Layer.Kind != LayerRenderKind.MapElements)
                    layer.Frame!.Query(x, y, tolerance, layer.Surface, ref query, token);
                if (query.Finished)
                    break;
            }
        }
        query.Finish();
        token.ThrowIfCancellationRequested();
        if (trace)
            MapControlEventSource.Log.IdentifyQuery(topOnly ? 1 : 0,
                query.Hits?.Count ?? (query.First.HasValue ? 1 : 0), Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        return query;
    }

    private IdentifySnapshot CaptureIdentifySnapshot(IdentifyState owner, IdentifyKey key, CancellationToken token)
    {
        IdentifySnapshot snapshot = new(key, []);
        Dictionary<long, MapIconPixelData> textures = [];
        lock (_iconSync)
        {
            foreach (var id in _iconTextures.Keys)
                if (_iconPixels.TryGetValue(id, out var pixels))
                    textures.Add(id, pixels);
        }
        bool cacheable = true;
        for (int i = _layerRenderPlan.Length - 1; i >= 0; i--)
        {
            token.ThrowIfCancellationRequested();
            var layer = _layerRenderPlan[i];
            if (!layer.IsVisible || layer.Opacity <= 0 || layer.LayerIndex < 0)
                continue;
            IdentifyLayer input = new(layer, key.Surface, key.Samples, textures);
            if (layer.Kind == LayerRenderKind.VectorPoints &&
                key.Scene.Zoom >= layer.MinZoom && key.Scene.Zoom < layer.MaxZoom &&
                _rasterLayers.TryGetValue(layer.RuntimeId, out var state) &&
                state.SourceKind == RasterSourceKind.Custom && state.Scene is not null)
            {
                input.Tiles = CaptureIdentifyTiles(layer, state, token);
                cacheable &= state.FallbackTileZooms.Count == 0 &&
                    !input.Tiles.Any(tile => tile.Opacity < layer.Opacity);
                if (state.VectorStyleAssets?.HasExtrusions == true)
                {
                    CaptureIdentifyExtrusions(input, key.Scene);
                    cacheable &= input.ExtrusionsCurrent;
                }
            }
            else if (layer.Kind != LayerRenderKind.MapElements)
                continue;
            snapshot.Layers.Add(input);
        }
        // Stable partition: elements cover every label, regardless of collection index.
        snapshot = snapshot with { Layers = snapshot.Layers.OrderByDescending(
            input => input.Layer.Kind == LayerRenderKind.MapElements).ToList() };
        owner.Cache = cacheable ? new(snapshot) : null;
        return snapshot;
    }

    private IdentifyTile[] CaptureIdentifyTiles(LayerRenderSnapshot layer, RasterLayerState state,
        CancellationToken token)
    {
        List<IdentifyTile> tiles = [];
        int zoom = state.Scene!.TileZoom;
        MapScene? active = CanEnumerateRasterScene(_displayZoom, zoom)
            ? _frameSourceScenes.GetValueOrDefault(zoom) ?? MapCamera.CreateScene(_displayLongitude,
                _displayLatitude, _displayZoom, zoom, _viewportWidth, _viewportHeight, _displayHeading, _displayPitch)
            : null;
        if (state.FallbackTileZooms.Count != 0 || active is null)
        {
            foreach (var (key, tile) in _vectorTiles)
            {
                token.ThrowIfCancellationRequested();
                if (key.SourceId != layer.RuntimeId || !(state.FallbackTileZooms.Contains(key.Id.Zoom) ||
                    (active is null && key.Id.Zoom == zoom)))
                    continue;
                double replacement = GetVectorGeometryReplacementOpacity(layer.RuntimeId, key.Id,
                    active, layer.FadeDuration, state.FallbackTileZooms);
                if (replacement >= 1)
                    continue;
                foreach (var instance in GetVisibleCachedTileInstances(key.Id, _displayLongitude,
                    _displayLatitude, _displayZoom, _viewportWidth, _viewportHeight, _displayHeading,
                    _displayPitch, MapCamera.LabelCollisionMargin))
                    Add(instance, tile, ComputeVectorGeometryFallbackOpacity(_displayZoom, key.Id.Zoom, replacement));
            }
        }
        if (active is not null)
        {
            foreach (var instance in MapCamera.CreateLabelCollisionScene(active).VisibleTiles)
                if (_vectorTiles.TryGetValue(new(layer.RuntimeId, instance.Id), out var tile))
                    Add(instance, tile, 1);
        }
        return tiles.ToArray();

        void Add(VisibleTile instance, VectorTileCacheEntry tile, double multiplier)
        {
            double opacity = ComputeLayerTileOpacity(Stopwatch.GetElapsedTime(tile.ReadyTimestamp),
                layer.FadeDuration, layer.Opacity);
            tiles.Add(new(instance, tile.IdentifyFeatures, tile.IdentifyLines, tile.IdentifyPolygons,
                tile.IdentifySymbols, opacity, opacity * multiplier));
        }
    }
}
