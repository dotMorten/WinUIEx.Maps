using System.Buffers;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using WinUIEx.Maps.Rendering.Diagnostics;
using static WinUIEx.Maps.Rendering.DirectXInterop;

namespace WinUIEx.Maps.Rendering;

internal sealed partial class MapRenderer
{
    private VectorPolygonFrameCache? _vectorPolygonFrameCache;

    private unsafe bool DrawVectorPolygonLayer(
        IntPtr context,
        LayerRenderSnapshot layer)
    {
        if (!_rasterLayers.TryGetValue(
                layer.RuntimeId,
                out RasterLayerState? state) ||
            state.Scene is null)
        {
            if (_vectorPolygonFrameCache?.RuntimeId == layer.RuntimeId)
                _vectorPolygonFrameCache.Pending.Dispose();
            return false;
        }

        ApplyCompletedVectorGeometryPreparation(layer, state);
        if (_displayZoom < layer.MinZoom ||
            _displayZoom >= layer.MaxZoom)
        {
            if (_vectorPolygonFrameCache?.RuntimeId == layer.RuntimeId)
                _vectorPolygonFrameCache.Pending.Dispose();
            return false;
        }

        if (state.GroundPaint is not null)
            layer = layer with { StyleState = state.GroundPaint };
        ulong fallbackMask = GetFallbackZoomMask(state);
        bool hasDrawnRelief = false;
        if (_vectorPolygonFrameCache is { } cached &&
            cached.MatchesConfiguration(
                layer,
                state,
                fallbackMask,
                _displayPitch,
                _viewportWidth,
                _viewportHeight) &&
            TryGetVectorPanTransform(
                cached.Longitude,
                cached.Latitude,
                _displayLongitude,
                _displayLatitude,
                _displayZoom,
                _displayHeading,
                _displayPitch,
                _viewportWidth,
                _viewportHeight,
                out MapViewportProjectiveTransform panTransform,
                out double offsetX,
                out double offsetY) &&
            Math.Abs(offsetX) <= VectorGeometryCachePanLimit &&
            Math.Abs(offsetY) <= VectorGeometryCachePanLimit &&
            (cached.Heading == _displayHeading
                ? cached.Zoom == _displayZoom ||
                  TryScalePolygonFrame(cached, state, offsetX, offsetY, out panTransform)
                : cached.Zoom == _displayZoom && !cached.Result.HasViewportTranslation &&
                  cached.Result.FallbackInstanceCount == 0 && cached.MatchesVersions(state, _vectorTileVersion) &&
                  TryRotateVectorFrame(state, cached.RuntimeId, cached.IncludedTiles,
                      cached.Heading, offsetX, offsetY, out panTransform)))
        {
            bool versionsMatch = cached.MatchesVersions(
                state,
                _vectorTileVersion);
            bool deferredRebuild = !versionsMatch &&
                !HasPendingPolygonPatterns(layer, state) &&
                DeferVectorGeometryRebuild(layer, state, fallbackMask);
            if (versionsMatch || deferredRebuild)
            {
                Dictionary<VectorPolygonBatchKey, List<PendingGeometryDraw>>
                    pendingBatches = [];
                List<VectorPolygonBatchKey> pendingOrder = [];
                List<IDisposable> pendingOwners = [];
                try
                {
                    VectorPolygonRenderResult result = cached.Result;
                    bool activeFade = false;
                    if (!versionsMatch)
                    {
                        VectorPolygonRenderResult pendingResult = new();
                        activeFade = CollectPendingVectorPolygons(
                            layer,
                            state,
                            cached.IncludedTiles,
                            cached.Pending,
                            cached.ByteSize,
                            pendingBatches,
                            pendingOrder,
                            pendingOwners,
                            ref pendingResult,
                            out int pendingTileCount);
                        MapControlEventSource.Log
                            .VectorGeometryDeferredRebuildSummary(
                                layer.Style,
                                (int)VectorGeometryKind.Polygon,
                                pendingTileCount,
                                offsetX,
                                offsetY);
                        pendingOrder.Sort(CompareVectorPolygonBatches);
                        DrawReusedVectorPolygons(
                            context,
                            layer,
                            cached,
                            pendingBatches,
                            pendingOrder,
                            panTransform,
                            ref pendingResult,
                            ref hasDrawnRelief,
                            ref activeFade);
                        result.Add(pendingResult);
                    }
                    else
                    {
                        foreach (VectorPolygonCachedBatch batch in cached.Batches)
                        {
                            if (!IsVectorOrderVisible(batch.Key.StyleLayerOrder))
                                continue;
                            activeFade |= DrawStyleRasterBefore(context, layer, batch.Key.StyleLayerOrder, ref hasDrawnRelief);
                            DrawGpuGeometryBuffer(
                                context,
                                batch.Buffer,
                                batch.Key.DrawColor(layer.StyleState),
                                premultiplied: true,
                                panTransform);
                        }
                    }
                    activeFade |= DrawStyleRasterBefore(context, layer, int.MaxValue, ref hasDrawnRelief);
                    TraceVectorPolygonResult(layer, result);
                    MapControlEventSource.Log.VectorGeometryFrameCacheSummary(
                        layer.Style,
                        (int)VectorGeometryKind.Polygon,
                        1,
                        cached.VertexCount,
                        cached.ByteSize);
                    return activeFade || !versionsMatch;
                }
                finally
                {
                    foreach (var owner in pendingOwners)
                        owner.Dispose();
                }
            }
        }

        _vectorPolygonFrameCache?.Dispose();
        _vectorPolygonFrameCache = null;
        Dictionary<VectorPolygonBatchKey, NativeGeometryBuffer> batches = [];
        Dictionary<VectorPolygonBatchKey, List<TileVertex>> patternBatches = [];
        List<VectorPolygonBatchKey> batchOrder = [];
        try
        {
            VectorPolygonRenderResult result = new();
            AppendVectorBackgrounds(
                state.VectorStyleAssets,
                layer.Opacity,
                _displayZoom,
                _viewportWidth,
                _viewportHeight,
                VectorBackgroundCachePadding,
                batches,
                batchOrder,
                ref result);
            bool canEnumerateActiveScene = CanEnumerateRasterScene(
                _displayZoom,
                state.Scene.TileZoom);
            HashSet<int> cachedLevels = [.. state.FallbackTileZooms];
            if (!canEnumerateActiveScene)
            {
                cachedLevels.Add(state.Scene.TileZoom);
            }

            MapScene? activeScene = canEnumerateActiveScene
                ? CreateCurrentRasterScene(state.Scene.TileZoom)
                : null;
            HashSet<VectorTileInstanceKey> includedTiles = [];
            bool activeFade = CollectCachedVectorPolygons(
                layer,
                cachedLevels,
                activeScene,
                batches,
                patternBatches,
                batchOrder,
                ref result);
            if (activeScene is not null)
            {
                activeFade |= CollectVectorPolygonScene(
                    layer,
                    activeScene,
                    batches,
                    patternBatches,
                    batchOrder,
                    ref result,
                    includedTiles);
            }

            batchOrder.Sort(CompareVectorPolygonBatches);
            int vertexCount = batches.Values.Sum(buffer => buffer.Count);
            long retainedByteSize = 0;
            bool shouldRetain = !activeFade &&
                patternBatches.Count == 0 &&
                !_zoomAnimation.IsActive &&
                !_headingAnimation.IsActive &&
                !_pitchAnimation.IsActive;
            if (shouldRetain)
            {
                var cachedBatches = CreateVectorPolygonCachedBatches(DevicePointer, batchOrder, batches);
                retainedByteSize = cachedBatches.Sum(batch => batch.Buffer.ByteSize);
                foreach (var batch in cachedBatches)
                    if (IsVectorOrderVisible(batch.Key.StyleLayerOrder))
                        result.DrawCallCount += batch.Buffer.Chunks.Count;
                _vectorPolygonFrameCache = new VectorPolygonFrameCache(
                    layer, state, _vectorTileVersion, fallbackMask, _displayLongitude, _displayLatitude,
                    _displayZoom, _displayHeading, _displayPitch, _viewportWidth, _viewportHeight,
                    cachedBatches, includedTiles, result, vertexCount, retainedByteSize);
            }
            for (int index = 0; index < batchOrder.Count; index++)
            {
                var key = batchOrder[index];
                if (!IsVectorOrderVisible(key.StyleLayerOrder))
                    continue;
                activeFade |= DrawStyleRasterBefore(context, layer, key.StyleLayerOrder, ref hasDrawnRelief);
                if (_vectorPolygonFrameCache is { } retained)
                {
                    // Draw the immutable upload directly, including on the first frame.
                    DrawGpuGeometryBuffer(context, retained.Batches[index].Buffer, key.DrawColor(layer.StyleState), premultiplied: true);
                }
                else if (key.Kind == VectorPolygonBatchKind.Pattern)
                {
                    result.DrawCallCount += DrawVectorPolygonPattern(
                        context,
                        patternBatches[key],
                        key.TextureId,
                        key.Opacity);
                }
                else
                {
                    NativeGeometryBuffer buffer = batches[key];
                    DrawGeometryBuffer(
                        context,
                        buffer,
                        key.DrawColor(layer.StyleState),
                        premultiplied: true);
                    result.DrawCallCount += buffer.Chunks.Count;
                }
            }
            activeFade |= DrawStyleRasterBefore(context, layer, int.MaxValue, ref hasDrawnRelief);
            TraceVectorPolygonResult(layer, result);
            MapControlEventSource.Log.VectorGeometryFrameCacheSummary(
                layer.Style,
                (int)VectorGeometryKind.Polygon,
                0,
                vertexCount,
                retainedByteSize);
            return activeFade;
        }
        finally
        {
            foreach (NativeGeometryBuffer buffer in batches.Values)
            {
                buffer.Dispose();
            }
        }
    }

    private bool HasPendingPolygonPatterns(LayerRenderSnapshot layer, RasterLayerState state)
    {
        if (!CanEnumerateRasterScene(_displayZoom, state.Scene!.TileZoom))
            return true;
        foreach (var visible in CreateCurrentRasterScene(state.Scene.TileZoom).VisibleTiles)
            if (_vectorTiles.TryGetValue(new(layer.RuntimeId, visible.Id), out var tile) &&
                tile.HasPolygonPatterns(_displayZoom))
                return true;
        return false;
    }

    private bool CollectPendingVectorPolygons(
        LayerRenderSnapshot layer,
        RasterLayerState state,
        IReadOnlySet<VectorTileInstanceKey> includedTiles,
        PendingGeometryCache<VectorPolygonBatchKey, VectorPolygonRenderResult> cache,
        long maximumBytes,
        Dictionary<VectorPolygonBatchKey, List<PendingGeometryDraw>> batches,
        List<VectorPolygonBatchKey> batchOrder,
        List<IDisposable> pendingOwners,
        ref VectorPolygonRenderResult result,
        out int pendingTileCount)
    {
        pendingTileCount = 0;
        if (!CanEnumerateRasterScene(_displayZoom, state.Scene!.TileZoom))
        {
            return false;
        }

        bool activeFade = false;
        HashSet<RasterTileKey> pendingTiles = [];
        HashSet<VectorTileInstanceKey> visible = [];
        MapScene scene = CreateCurrentRasterScene(state.Scene.TileZoom);
        foreach (var tile in scene.VisibleTiles)
        {
            VectorTileInstanceKey instance = new(new(layer.RuntimeId, tile.Id), tile.WorldX);
            if (!includedTiles.Contains(instance))
                visible.Add(instance);
        }
        cache.Trim(visible);
        foreach (VisibleTile visibleTile in scene.VisibleTiles)
        {
            RasterTileKey key = new(layer.RuntimeId, visibleTile.Id);
            if (includedTiles.Contains(new(key, visibleTile.WorldX)) ||
                !_vectorTiles.TryGetValue(key, out VectorTileCacheEntry? tile))
            {
                continue;
            }
            pendingTiles.Add(key);
            tile.MarkUsed();
            double opacity = ComputeLayerTileOpacity(Stopwatch.GetElapsedTime(tile.ReadyTimestamp),
                layer.FadeDuration, layer.Opacity);
            activeFade |= opacity < layer.Opacity;
            VectorTileInstanceKey instance = new(key, visibleTile.WorldX);
            bool reused = TryGetPendingGeometry(cache, instance, tile, out var pending, out var transform);
            if (!reused)
            {
                Dictionary<VectorPolygonBatchKey, NativeGeometryBuffer> native = [];
                List<VectorPolygonBatchKey> order = [];
                Dictionary<VectorPolygonBatchKey, List<TileVertex>> patterns = [];
                VectorPolygonRenderResult tileResult = new();
                try
                {
                    CollectVectorPolygonTile(layer with { Opacity = 1, FadeDuration = TimeSpan.Zero },
                        visibleTile, tile, native, patterns, order, ref tileResult, 1, pending: true);
                    pending = new(tile, _displayLongitude, _displayLatitude, native, order, tileResult);
                    cache.Admit(instance, pending, maximumBytes, DevicePointer);
                    if (!pending.Retained)
                        pendingOwners.Add(pending);
                    TryGetVectorPanTransform(_displayLongitude, _displayLatitude, _displayLongitude,
                        _displayLatitude, _displayZoom, _displayHeading, _displayPitch,
                        _viewportWidth, _viewportHeight, out transform, out _, out _);
                }
                catch
                {
                    pending?.Dispose();
                    foreach (var buffer in native.Values)
                        buffer.Dispose();
                    throw;
                }
            }
            result.Add(pending!.Result);
            foreach (var batchKey in pending.Order)
            {
                VectorPolygonBatchKey fadedKey = batchKey with { Color = batchKey.Color * (float)opacity };
                if (!batches.TryGetValue(fadedKey, out var draws))
                {
                    draws = [];
                    batches.Add(fadedKey, draws);
                    batchOrder.Add(fadedKey);
                }
                draws.Add(new(pending.Buffers[batchKey], transform));
            }
            MapControlEventSource.Log.VectorPendingGeometry((int)VectorGeometryKind.Polygon,
                reused ? 1 : 0, pending.Retained ? 1 : 0, cache.ByteSize);
        }
        pendingTileCount = pendingTiles.Count;
        return activeFade;
    }

    private static void AppendVectorBackgrounds(
        VectorStyleAssets? styleAssets,
        double layerOpacity,
        double zoom,
        double viewportWidth,
        double viewportHeight,
        double viewportPadding,
        Dictionary<VectorPolygonBatchKey, NativeGeometryBuffer> batches,
        List<VectorPolygonBatchKey> batchOrder,
        ref VectorPolygonRenderResult result)
    {
        if (styleAssets is null)
        {
            return;
        }

        VectorBackgroundResolution resolution =
            styleAssets.ResolveBackgrounds(zoom);
        result.CandidatePolygonCount += resolution.Backgrounds.Length;
        result.EvaluationFailureCount += resolution.EvaluationFailureCount;
        foreach (VectorResolvedBackground background in
            resolution.Backgrounds)
        {
            Vector4 color =
                background.Style.Color * (float)layerOpacity;
            if (color.W <= 0)
            {
                continue;
            }

            VectorPolygonBatchKey key = new(
                background.StyleLayerOrder,
                VectorPolygonBatchKind.Fill,
                color);
            NativeGeometryBuffer buffer = GetOrCreatePolygonBuffer(
                key,
                batches,
                batchOrder);
            double left = -viewportPadding;
            double top = -viewportPadding;
            double right = viewportWidth + viewportPadding;
            double bottom = viewportHeight + viewportPadding;
            buffer.Add(new MapScreenPoint(left, top));
            buffer.Add(new MapScreenPoint(right, top));
            buffer.Add(new MapScreenPoint(right, bottom));
            buffer.Add(new MapScreenPoint(left, top));
            buffer.Add(new MapScreenPoint(right, bottom));
            buffer.Add(new MapScreenPoint(left, bottom));
            result.DrawablePolygonCount++;
            result.TriangleCount += 2;
        }
    }

    private void DrawReusedVectorPolygons(
        IntPtr context,
        LayerRenderSnapshot layer,
        VectorPolygonFrameCache cached,
        IReadOnlyDictionary<VectorPolygonBatchKey, List<PendingGeometryDraw>> pending,
        IReadOnlyList<VectorPolygonBatchKey> pendingOrder,
        MapViewportProjectiveTransform panTransform,
        ref VectorPolygonRenderResult pendingResult,
        ref bool hasDrawnRelief,
        ref bool activeFade)
    {
        int cachedIndex = 0;
        int pendingIndex = 0;
        while (cachedIndex < cached.Batches.Length ||
            pendingIndex < pendingOrder.Count)
        {
            if (pendingIndex >= pendingOrder.Count ||
                (cachedIndex < cached.Batches.Length &&
                 CompareVectorPolygonBatches(
                     cached.Batches[cachedIndex].Key,
                     pendingOrder[pendingIndex]) <= 0))
            {
                VectorPolygonCachedBatch batch =
                    cached.Batches[cachedIndex++];
                if (!IsVectorOrderVisible(batch.Key.StyleLayerOrder))
                    continue;
                activeFade |= DrawStyleRasterBefore(context, layer, batch.Key.StyleLayerOrder, ref hasDrawnRelief);
                DrawGpuGeometryBuffer(
                    context,
                    batch.Buffer,
                    batch.Key.DrawColor(layer.StyleState),
                    premultiplied: true,
                    panTransform);
            }
            else
            {
                VectorPolygonBatchKey key = pendingOrder[pendingIndex++];
                if (!IsVectorOrderVisible(key.StyleLayerOrder))
                    continue;
                activeFade |= DrawStyleRasterBefore(context, layer, key.StyleLayerOrder, ref hasDrawnRelief);
                foreach (var draw in pending[key])
                    pendingResult.DrawCallCount += DrawPendingGeometry(context, draw, key.DrawColor(layer.StyleState));
            }
        }
    }

    private static VectorPolygonCachedBatch[] CreateVectorPolygonCachedBatches(
        IntPtr devicePointer,
        IReadOnlyList<VectorPolygonBatchKey> batchOrder,
        IReadOnlyDictionary<VectorPolygonBatchKey, NativeGeometryBuffer> batches,
        CancellationToken cancellationToken = default)
    {
        List<VectorPolygonCachedBatch> cached = [];
        try
        {
            foreach (VectorPolygonBatchKey key in batchOrder)
            {
                cancellationToken.ThrowIfCancellationRequested();
                cached.Add(new VectorPolygonCachedBatch(
                    key,
                    CreateGpuGeometryBuffer(
                        devicePointer,
                        batches[key],
                        cancellationToken)));
            }
            return [.. cached];
        }
        catch
        {
            foreach (VectorPolygonCachedBatch batch in cached)
            {
                batch.Buffer.Dispose();
            }
            throw;
        }
    }

    private static void TraceVectorPolygonResult(
        LayerRenderSnapshot layer,
        VectorPolygonRenderResult result)
    {
        MapControlEventSource.Log.VectorPolygonRenderBatch(
            layer.Style,
            result.CandidatePolygonCount,
            result.DrawablePolygonCount,
            result.TriangleCount,
            result.EvaluationFailureCount,
            result.SuppressedFallbackInstanceCount,
            result.DrawCallCount);
        MapControlEventSource.Log.VectorPolygonDecorationSummary(
            layer.Style,
            result.PatternPolygonCount,
            result.PatternTriangleCount,
            result.OutlineTriangleCount);
        if (result.FallbackInstanceCount != 0)
        {
            MapControlEventSource.Log.VectorGeometryFallbackOpacitySummary(
                layer.Style,
                (int)VectorGeometryKind.Polygon,
                result.FallbackInstanceCount,
                result.FadedFallbackInstanceCount,
                result.SuppressedFallbackInstanceCount,
                result.MinimumFallbackOpacity,
                result.MaximumFallbackOpacity);
        }
    }

    private bool TryScalePolygonFrame(VectorPolygonFrameCache cached, RasterLayerState state,
        double offsetX, double offsetY, out MapViewportProjectiveTransform transform)
    {
        transform = default;
        if (_displayPitch != 0 || state.FallbackTileZooms.Count != 0 ||
            cached.Result.HasPixelSizedGeometry || cached.Result.FallbackInstanceCount != 0 ||
            !cached.MatchesVersions(state, _vectorTileVersion) ||
            !CanEnumerateRasterScene(_displayZoom, state.Scene!.TileZoom) ||
            state.VectorStyleAssets is not { } assets || assets.HasExtrusions ||
            !assets.CanScalePolygonFrame(cached.Zoom, _displayZoom))
            return false;

        // The inverse-transformed viewport must stay inside the original triangle culling margin.
        double scale = Math.Pow(2, _displayZoom - cached.Zoom);
        if (scale is < 0.5 or > 2 ||
            (_viewportWidth / 2 + Math.Abs(offsetX)) / scale > _viewportWidth / 2 + VectorGeometryCachePanLimit ||
            (_viewportHeight / 2 + Math.Abs(offsetY)) / scale > _viewportHeight / 2 + VectorGeometryCachePanLimit)
            return false;

        var scene = CreateCurrentRasterScene(state.Scene.TileZoom);
        foreach (var visible in scene.VisibleTiles)
        {
            RasterTileKey key = new(cached.RuntimeId, visible.Id);
            if (!_vectorTiles.TryGetValue(key, out var tile))
                continue;
            if (!cached.IncludedTiles.Contains(new(key, visible.WorldX)) || tile.StyleAssets != assets)
                return false;
            // Keep the last drawable style tier current for subsequent fallback transitions.
            tile.GetPolygons(_displayZoom);
        }
        transform = new(new((float)scale, 0, (float)offsetX, 0), new(0, (float)scale, (float)offsetY, 0));
        return true;
    }

    private bool CollectVectorPolygonScene(
        LayerRenderSnapshot layer,
        MapScene scene,
        Dictionary<VectorPolygonBatchKey, NativeGeometryBuffer> batches,
        Dictionary<VectorPolygonBatchKey, List<TileVertex>> patternBatches,
        List<VectorPolygonBatchKey> batchOrder,
        ref VectorPolygonRenderResult result,
        ISet<VectorTileInstanceKey>? includedTiles = null)
    {
        bool activeFade = false;
        foreach (VisibleTile visibleTile in scene.VisibleTiles)
        {
            RasterTileKey key = new(layer.RuntimeId, visibleTile.Id);
            if (_vectorTiles.TryGetValue(key, out VectorTileCacheEntry? tile))
            {
                includedTiles?.Add(new(key, visibleTile.WorldX));
                activeFade |= CollectVectorPolygonTile(
                    layer,
                    visibleTile,
                    tile,
                    batches,
                    patternBatches,
                    batchOrder,
                    ref result,
                    opacityMultiplier: 1);
            }
        }
        return activeFade;
    }

    private bool CollectCachedVectorPolygons(
        LayerRenderSnapshot layer,
        IReadOnlySet<int> tileZooms,
        MapScene? activeScene,
        Dictionary<VectorPolygonBatchKey, NativeGeometryBuffer> batches,
        Dictionary<VectorPolygonBatchKey, List<TileVertex>> patternBatches,
        List<VectorPolygonBatchKey> batchOrder,
        ref VectorPolygonRenderResult result)
    {
        bool activeFade = false;
        foreach ((RasterTileKey key, VectorTileCacheEntry tile) in _vectorTiles)
        {
            if (key.SourceId != layer.RuntimeId ||
                !tileZooms.Contains(key.Id.Zoom))
            {
                continue;
            }
            IReadOnlyList<VisibleTile> instances = GetVisibleCachedTileInstances(
                key.Id,
                _displayLongitude,
                _displayLatitude,
                _displayZoom,
                _viewportWidth,
                _viewportHeight,
                _displayHeading,
                _displayPitch);
            if (instances.Count == 0)
            {
                continue;
            }
            result.FallbackInstanceCount += instances.Count;
            double opacityMultiplier = ComputeVectorPolygonFallbackOpacity(
                _displayZoom,
                key.Id.Zoom,
                GetVectorGeometryReplacementOpacity(
                    layer.RuntimeId,
                    key.Id,
                    activeScene,
                    layer.FadeDuration,
                    tileZooms));
            result.MinimumFallbackOpacity = Math.Min(
                result.MinimumFallbackOpacity,
                opacityMultiplier);
            result.MaximumFallbackOpacity = Math.Max(
                result.MaximumFallbackOpacity,
                opacityMultiplier);
            if (opacityMultiplier <= 0)
            {
                result.SuppressedFallbackInstanceCount += instances.Count;
                continue;
            }
            if (opacityMultiplier < 1)
            {
                result.FadedFallbackInstanceCount += instances.Count;
            }
            foreach (VisibleTile instance in instances)
            {
                activeFade |= CollectVectorPolygonTile(
                    layer,
                    instance,
                    tile,
                    batches,
                    patternBatches,
                    batchOrder,
                    ref result,
                    opacityMultiplier,
                    GetVectorFallbackStyleZoom(_displayZoom, key.Id.Zoom, layer.TileSize));
            }
        }
        return activeFade;
    }

    /// <summary>
    /// Keeps polygon fallback coverage in place until replacement geometry is fully opaque,
    /// avoiding translucent tile rectangles from source-over crossfading.
    /// </summary>
    internal static double ComputeVectorPolygonFallbackOpacity(
        double displayZoom,
        int tileZoom,
        double replacementOpacity) =>
        replacementOpacity >= 1
            ? 0
            : ComputeVectorGeometryFallbackOpacity(
                displayZoom,
                tileZoom,
                0);

    private bool CollectVectorPolygonTile(
        LayerRenderSnapshot layer,
        VisibleTile visibleTile,
        VectorTileCacheEntry tile,
        Dictionary<VectorPolygonBatchKey, NativeGeometryBuffer> batches,
        Dictionary<VectorPolygonBatchKey, List<TileVertex>> patternBatches,
        List<VectorPolygonBatchKey> batchOrder,
        ref VectorPolygonRenderResult result,
        double opacityMultiplier,
        double? styleZoom = null,
        bool pending = false)
    {
        tile.MarkUsed();
        VectorPolygonResolution resolution = tile.GetPolygons(
            styleZoom ?? _displayZoom, isFallback: styleZoom.HasValue, displayZoom: _displayZoom);
        result.CandidatePolygonCount += resolution.Polygons.Length;
        result.EvaluationFailureCount += resolution.EvaluationFailureCount;
        double tileOpacity = ComputeLayerTileOpacity(
            Stopwatch.GetElapsedTime(tile.ReadyTimestamp),
            layer.FadeDuration,
            layer.Opacity);
        double opacity = tileOpacity * opacityMultiplier;
        bool transient = !pending && (_zoomAnimation.IsActive || _headingAnimation.IsActive ||
            _pitchAnimation.IsActive || tileOpacity < layer.Opacity);
        foreach (VectorTileStyledPolygon polygon in resolution.Polygons)
        {
            if (transient && !IsVectorOrderVisible(polygon.StyleLayerOrder))
                continue;
            result.IncludeStyle(polygon.Style);
            int triangleCount = 0;
            if (polygon.Style.HasPattern)
            {
                result.HasPatternPolygons = true;
                result.PatternPolygonCount++;
                VectorPolygonBatchKey patternKey = new(
                    polygon.StyleLayerOrder,
                    VectorPolygonBatchKind.Pattern,
                    default,
                    polygon.Style.PatternTextureId,
                    polygon.Style.Opacity * opacity);
                if (!patternBatches.TryGetValue(
                        patternKey,
                        out List<TileVertex>? patternBuffer))
                {
                    patternBuffer = [];
                    patternBatches.Add(patternKey, patternBuffer);
                    batchOrder.Add(patternKey);
                }
                triangleCount = AppendProjectedVectorPolygonPattern(
                    polygon.FillTriangles,
                    visibleTile,
                    _viewportWidth,
                    _viewportHeight,
                    _displayHeading,
                    _displayPitch,
                    0, // Patterns are always streamed, never reused for panning.
                    polygon.Style.PatternWidth,
                    polygon.Style.PatternHeight,
                    polygon.Style.TranslateX,
                    polygon.Style.TranslateY,
                    polygon.Style.TranslateAnchor,
                    patternBuffer);
            }
            else
            {
                VectorPolygonBatchKey fillKey = new(
                    polygon.StyleLayerOrder,
                    VectorPolygonBatchKind.Fill,
                    polygon.Style.Color * (float)opacity);
                NativeGeometryBuffer fillBuffer =
                    GetOrCreatePolygonBuffer(
                        fillKey,
                        batches,
                        batchOrder);
                triangleCount = AppendProjectedVectorPolygonTriangles(
                    polygon.FillTriangles,
                    visibleTile,
                    _viewportWidth,
                    _viewportHeight,
                    _displayHeading,
                    _displayPitch,
                    VectorGeometryCachePadding,
                    polygon.Style.TranslateX,
                    polygon.Style.TranslateY,
                    polygon.Style.TranslateAnchor,
                    fillBuffer);
            }
            int outlineTriangleCount = AppendVectorPolygonOutline(
                polygon,
                visibleTile,
                opacity,
                batches,
                batchOrder);
            if (triangleCount == 0)
            {
                result.OutlineTriangleCount += outlineTriangleCount;
                continue;
            }
            result.DrawablePolygonCount++;
            result.TriangleCount += triangleCount;
            if (polygon.Style.HasPattern)
            {
                result.PatternTriangleCount += triangleCount;
            }
            result.OutlineTriangleCount += outlineTriangleCount;
        }
        return tileOpacity < layer.Opacity;
    }

    private int AppendVectorPolygonOutline(
        VectorTileStyledPolygon polygon,
        VisibleTile tile,
        double opacity,
        Dictionary<VectorPolygonBatchKey, NativeGeometryBuffer> batches,
        List<VectorPolygonBatchKey> batchOrder)
    {
        if (!polygon.Style.Antialias ||
            polygon.Style.OutlineColor is not Vector4 outlineColor ||
            outlineColor.W <= 0)
        {
            return 0;
        }
        VectorPolygonBatchKey key = new(
            polygon.StyleLayerOrder,
            VectorPolygonBatchKind.Outline,
            outlineColor * (float)opacity);
        NativeGeometryBuffer buffer = GetOrCreatePolygonBuffer(
            key,
            batches,
            batchOrder);
        VectorLineStyle outlineStyle = new(
            key.Color,
            1,
            VectorLineCap.Butt,
            VectorLineJoin.Miter);
        return AppendVectorPolygonOutlineTriangles(
            polygon.Rings,
            tile,
            _viewportWidth,
            _viewportHeight,
            _displayHeading,
            _displayPitch,
            VectorGeometryCachePadding,
            outlineStyle,
            polygon.Style.TranslateX,
            polygon.Style.TranslateY,
            polygon.Style.TranslateAnchor,
            buffer);
    }

    internal static MapScreenPoint[] ExpandVectorPolygonOutlineTriangles(
        IReadOnlyList<VectorTileRing> rings,
        VisibleTile tile,
        double viewportWidth,
        double viewportHeight,
        double heading,
        double pitch)
    {
        using NativeGeometryBuffer triangles = new();
        AppendVectorPolygonOutlineTriangles(
            rings,
            tile,
            viewportWidth,
            viewportHeight,
            heading,
            pitch,
            0,
            new VectorLineStyle(
                Vector4.One,
                1,
                VectorLineCap.Butt,
                VectorLineJoin.Miter),
            0,
            0,
            VectorTranslateAnchor.Map,
            triangles);
        return triangles.ToArray();
    }

    private static int AppendVectorPolygonOutlineTriangles(
        IReadOnlyList<VectorTileRing> rings,
        VisibleTile tile,
        double viewportWidth,
        double viewportHeight,
        double heading,
        double pitch,
        double viewportPadding,
        VectorLineStyle outlineStyle,
        double translateX,
        double translateY,
        VectorTranslateAnchor translateAnchor,
        NativeGeometryBuffer buffer,
        CancellationToken cancellationToken = default)
    {
        int triangleCount = 0;
        MapCamera.ViewportProjection projection = new(heading, pitch, viewportHeight);
        foreach (VectorTileRing ring in rings)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ring.Points.Length < 3)
                continue;
            MapScreenPoint[] projected =
                MapScreenPointPool.Rent(ring.Points.Length + 2);
            try
            {
                int count = 0;
                VectorTilePoint previousEnd = default;
                int first = 0;
                // MVT ClosePath closes the ring without repeating the first point.
                int segments = ring.Points[0] == ring.Points[^1]
                    ? ring.Points.Length - 1 : ring.Points.Length;
                // Keep a real corner from becoming an artificial path endpoint.
                for (int index = 0; index < segments; index++)
                {
                    VectorTilePoint point = ring.Points[index];
                    if (point.X < 0 || point.X > 1 || point.Y < 0 || point.Y > 1)
                    {
                        first = index;
                        break;
                    }
                }
                for (int index = 1; index <= segments; index++)
                {
                    VectorTilePoint originalStart = ring.Points[(first + index - 1) % segments];
                    VectorTilePoint originalEnd = ring.Points[(first + index) % segments];
                    if (!TryClipVectorPolygonOutlineSegment(
                            originalStart, originalEnd, out VectorTilePoint start, out VectorTilePoint end))
                    {
                        Flush();
                        continue;
                    }
                    if (count != 0 && previousEnd != start)
                        Flush();
                    if (count == 0)
                        projected[count++] = Project(start);
                    projected[count++] = Project(end);
                    previousEnd = end;
                    if (end != originalEnd)
                        Flush();
                }
                Flush();

                MapScreenPoint Project(VectorTilePoint point) => ProjectVectorPoint(
                    point, tile, viewportWidth, viewportHeight, projection,
                    translateX, translateY, translateAnchor);

                void Flush()
                {
                    if (count >= 2)
                        triangleCount += AppendVectorLineTriangles(
                            projected.AsSpan(0, count), outlineStyle, viewportWidth,
                            viewportHeight, viewportPadding, buffer);
                    count = 0;
                }
            }
            finally
            {
                MapScreenPointPool.Return(projected);
            }
        }
        return triangleCount;
    }

    // MVT rings can close at the edge of their buffer (Azure footprints use 600/4096).
    // Clip original outline segments, not a clipped polygon: closing the latter would
    // invent a stroked tile edge, while stroking the buffer paints across adjacent tiles.
    internal static bool TryClipVectorPolygonOutlineSegment(
        VectorTilePoint start,
        VectorTilePoint end,
        out VectorTilePoint clippedStart,
        out VectorTilePoint clippedEnd)
    {
        clippedStart = start;
        clippedEnd = end;
        double dx = end.X - start.X, dy = end.Y - start.Y;
        double enter = 0, leave = 1;
        if (!Clip(-dx, start.X) || !Clip(dx, 1 - start.X) ||
            !Clip(-dy, start.Y) || !Clip(dy, 1 - start.Y) || leave <= enter)
            return false;
        if (enter > 0)
            clippedStart = new(start.X + dx * enter, start.Y + dy * enter);
        if (leave < 1)
            clippedEnd = new(start.X + dx * leave, start.Y + dy * leave);
        return clippedStart != clippedEnd;

        bool Clip(double direction, double distance)
        {
            if (direction == 0)
                return distance >= 0;
            double fraction = distance / direction;
            if (direction < 0)
            {
                if (fraction > leave)
                    return false;
                enter = Math.Max(enter, fraction);
            }
            else
            {
                if (fraction < enter)
                    return false;
                leave = Math.Min(leave, fraction);
            }
            return true;
        }
    }

    internal static Vector2[] GetVectorPolygonPatternTextureCoordinates(
        IReadOnlyList<VectorTilePoint> points,
        VisibleTile tile,
        double patternWidth,
        double patternHeight)
    {
        double phaseX = PositiveModulo(
            tile.WorldX * tile.Size,
            patternWidth);
        double phaseY = PositiveModulo(
            tile.Id.Y * tile.Size,
            patternHeight);
        return points.Select(point => new Vector2(
            (float)((phaseX + (point.X * tile.Size)) / patternWidth),
            (float)((phaseY + (point.Y * tile.Size)) / patternHeight)))
            .ToArray();
    }

    private static NativeGeometryBuffer GetOrCreatePolygonBuffer(
        VectorPolygonBatchKey key,
        Dictionary<VectorPolygonBatchKey, NativeGeometryBuffer> batches,
        List<VectorPolygonBatchKey> batchOrder)
    {
        if (!batches.TryGetValue(key, out NativeGeometryBuffer? buffer))
        {
            buffer = new NativeGeometryBuffer();
            batches.Add(key, buffer);
            batchOrder.Add(key);
        }
        return buffer;
    }

    internal static MapScreenPoint[] ProjectVectorPolygonTriangles(
        ReadOnlySpan<VectorTilePoint> triangles,
        VisibleTile tile,
        double viewportWidth,
        double viewportHeight,
        double heading,
        double pitch) =>
        ProjectVectorPolygonTriangles(
            triangles,
            tile,
            viewportWidth,
            viewportHeight,
            heading,
            pitch,
            default);

    internal static MapScreenPoint[] ProjectVectorPolygonTriangles(
        ReadOnlySpan<VectorTilePoint> triangles,
        VisibleTile tile,
        double viewportWidth,
        double viewportHeight,
        double heading,
        double pitch,
        VectorFillStyle style)
    {
        if (triangles.Length < 3)
        {
            return [];
        }
        using NativeGeometryBuffer projected = new();
        AppendProjectedVectorPolygonTriangles(
            triangles,
            tile,
            viewportWidth,
            viewportHeight,
            heading,
            pitch,
            0,
            style.TranslateX,
            style.TranslateY,
            style.TranslateAnchor,
            projected);
        return projected.ToArray();
    }

    private static int AppendProjectedVectorPolygonTriangles(
        ReadOnlySpan<VectorTilePoint> triangles,
        VisibleTile tile,
        double viewportWidth,
        double viewportHeight,
        double heading,
        double pitch,
        double viewportPadding,
        double translateX,
        double translateY,
        VectorTranslateAnchor translateAnchor,
        NativeGeometryBuffer visible)
    {
        int initialCount = visible.Count;
        MapCamera.ViewportProjection projection = new(heading, pitch, viewportHeight);
        Span<VectorTilePoint> clippedA = stackalloc VectorTilePoint[12];
        Span<VectorTilePoint> clippedB = stackalloc VectorTilePoint[12];
        for (int index = 0; index + 2 < triangles.Length; index += 3)
        {
            int clippedCount = ClipVectorTileTriangle(
                triangles[index],
                triangles[index + 1],
                triangles[index + 2],
                clippedA,
                clippedB);
            for (int clippedIndex = 1;
                clippedIndex + 1 < clippedCount;
                clippedIndex++)
            {
                AppendProjectedVectorPolygonTriangle(
                    clippedA[0],
                    clippedA[clippedIndex],
                    clippedA[clippedIndex + 1],
                    tile,
                    viewportWidth,
                    viewportHeight,
                    projection,
                    viewportPadding,
                    translateX,
                    translateY,
                    translateAnchor,
                    visible);
            }
        }
        return (visible.Count - initialCount) / 3;
    }

    private static void AppendProjectedVectorPolygonTriangle(
        VectorTilePoint firstSource,
        VectorTilePoint secondSource,
        VectorTilePoint thirdSource,
        VisibleTile tile,
        double viewportWidth,
        double viewportHeight,
        in MapCamera.ViewportProjection projection,
        double viewportPadding,
        double translateX,
        double translateY,
        VectorTranslateAnchor translateAnchor,
        NativeGeometryBuffer visible)
    {
        MapScreenPoint first = ProjectVectorPoint(
            firstSource,
            tile,
            viewportWidth,
            viewportHeight,
            projection,
            translateX,
            translateY,
            translateAnchor);
        MapScreenPoint second = ProjectVectorPoint(
            secondSource,
            tile,
            viewportWidth,
            viewportHeight,
            projection,
            translateX,
            translateY,
            translateAnchor);
        MapScreenPoint third = ProjectVectorPoint(
            thirdSource,
            tile,
            viewportWidth,
            viewportHeight,
            projection,
            translateX,
            translateY,
            translateAnchor);
        double left = Math.Min(first.X, Math.Min(second.X, third.X));
        double top = Math.Min(first.Y, Math.Min(second.Y, third.Y));
        double right = Math.Max(first.X, Math.Max(second.X, third.X));
        double bottom = Math.Max(first.Y, Math.Max(second.Y, third.Y));
        if (left >= viewportWidth + viewportPadding ||
            top >= viewportHeight + viewportPadding ||
            right <= -viewportPadding ||
            bottom <= -viewportPadding)
        {
            return;
        }
        visible.Add(first);
        visible.Add(second);
        visible.Add(third);
    }

    private static int AppendProjectedVectorPolygonPattern(
        ReadOnlySpan<VectorTilePoint> triangles,
        VisibleTile tile,
        double viewportWidth,
        double viewportHeight,
        double heading,
        double pitch,
        double viewportPadding,
        double patternWidth,
        double patternHeight,
        double translateX,
        double translateY,
        VectorTranslateAnchor translateAnchor,
        List<TileVertex> visible)
    {
        int initialCount = visible.Count;
        MapCamera.ViewportProjection projection = new(heading, pitch, viewportHeight);
        double phaseX = PositiveModulo(
            tile.WorldX * tile.Size,
            patternWidth);
        double phaseY = PositiveModulo(
            tile.Id.Y * tile.Size,
            patternHeight);
        Span<VectorTilePoint> clippedA = stackalloc VectorTilePoint[12];
        Span<VectorTilePoint> clippedB = stackalloc VectorTilePoint[12];
        for (int index = 0; index + 2 < triangles.Length; index += 3)
        {
            int clippedCount = ClipVectorTileTriangle(
                triangles[index],
                triangles[index + 1],
                triangles[index + 2],
                clippedA,
                clippedB);
            for (int clippedIndex = 1;
                clippedIndex + 1 < clippedCount;
                clippedIndex++)
            {
                AppendProjectedVectorPolygonPatternTriangle(
                    clippedA[0],
                    clippedA[clippedIndex],
                    clippedA[clippedIndex + 1],
                    tile,
                    viewportWidth,
                    viewportHeight,
                    projection,
                    viewportPadding,
                    patternWidth,
                    patternHeight,
                    phaseX,
                    phaseY,
                    translateX,
                    translateY,
                    translateAnchor,
                    visible);
            }
        }
        return (visible.Count - initialCount) / 3;
    }

    private static void AppendProjectedVectorPolygonPatternTriangle(
        VectorTilePoint firstSource,
        VectorTilePoint secondSource,
        VectorTilePoint thirdSource,
        VisibleTile tile,
        double viewportWidth,
        double viewportHeight,
        in MapCamera.ViewportProjection projection,
        double viewportPadding,
        double patternWidth,
        double patternHeight,
        double phaseX,
        double phaseY,
        double translateX,
        double translateY,
        VectorTranslateAnchor translateAnchor,
        List<TileVertex> visible)
    {
        MapScreenPoint first = ProjectVectorPoint(
            firstSource,
            tile,
            viewportWidth,
            viewportHeight,
            projection,
            translateX,
            translateY,
            translateAnchor);
        MapScreenPoint second = ProjectVectorPoint(
            secondSource,
            tile,
            viewportWidth,
            viewportHeight,
            projection,
            translateX,
            translateY,
            translateAnchor);
        MapScreenPoint third = ProjectVectorPoint(
            thirdSource,
            tile,
            viewportWidth,
            viewportHeight,
            projection,
            translateX,
            translateY,
            translateAnchor);
        double left = Math.Min(first.X, Math.Min(second.X, third.X));
        double top = Math.Min(first.Y, Math.Min(second.Y, third.Y));
        double right = Math.Max(first.X, Math.Max(second.X, third.X));
        double bottom = Math.Max(first.Y, Math.Max(second.Y, third.Y));
        if (left >= viewportWidth + viewportPadding ||
            top >= viewportHeight + viewportPadding ||
            right <= -viewportPadding ||
            bottom <= -viewportPadding)
        {
            return;
        }
        visible.Add(CreatePatternVertex(
            first,
            firstSource,
            tile.Size,
            phaseX,
            phaseY,
            patternWidth,
            patternHeight));
        visible.Add(CreatePatternVertex(
            second,
            secondSource,
            tile.Size,
            phaseX,
            phaseY,
            patternWidth,
            patternHeight));
        visible.Add(CreatePatternVertex(
            third,
            thirdSource,
            tile.Size,
            phaseX,
            phaseY,
            patternWidth,
            patternHeight));
    }

    internal static int ClipVectorTileTriangle(
        VectorTilePoint first,
        VectorTilePoint second,
        VectorTilePoint third,
        Span<VectorTilePoint> clipped,
        Span<VectorTilePoint> scratch)
    {
        clipped[0] = first;
        clipped[1] = second;
        clipped[2] = third;
        if (IsInsideVectorTile(first) &&
            IsInsideVectorTile(second) &&
            IsInsideVectorTile(third))
        {
            return 3;
        }
        if (first.X < 0 && second.X < 0 && third.X < 0 ||
            first.X > 1 && second.X > 1 && third.X > 1 ||
            first.Y < 0 && second.Y < 0 && third.Y < 0 ||
            first.Y > 1 && second.Y > 1 && third.Y > 1)
        {
            return 0;
        }
        int count = ClipVectorTilePolygon(
            clipped[..3],
            scratch,
            VectorTileClipEdge.Left);
        count = ClipVectorTilePolygon(
            scratch[..count],
            clipped,
            VectorTileClipEdge.Right);
        count = ClipVectorTilePolygon(
            clipped[..count],
            scratch,
            VectorTileClipEdge.Top);
        return ClipVectorTilePolygon(
            scratch[..count],
            clipped,
            VectorTileClipEdge.Bottom);
    }

    private static bool IsInsideVectorTile(VectorTilePoint point) =>
        point.X is >= 0 and <= 1 &&
        point.Y is >= 0 and <= 1;

    private static int ClipVectorTilePolygon(
        ReadOnlySpan<VectorTilePoint> input,
        Span<VectorTilePoint> output,
        VectorTileClipEdge edge)
    {
        if (input.IsEmpty)
        {
            return 0;
        }

        int count = 0;
        VectorTilePoint previous = input[^1];
        bool previousInside = IsInsideVectorTileEdge(previous, edge);
        foreach (VectorTilePoint current in input)
        {
            bool currentInside = IsInsideVectorTileEdge(current, edge);
            if (currentInside != previousInside)
            {
                output[count++] = IntersectVectorTileEdge(
                    previous,
                    current,
                    edge);
            }
            if (currentInside)
            {
                output[count++] = current;
            }
            previous = current;
            previousInside = currentInside;
        }
        return count;
    }

    private static bool IsInsideVectorTileEdge(
        VectorTilePoint point,
        VectorTileClipEdge edge) =>
        edge switch
        {
            VectorTileClipEdge.Left => point.X >= 0,
            VectorTileClipEdge.Right => point.X <= 1,
            VectorTileClipEdge.Top => point.Y >= 0,
            _ => point.Y <= 1,
        };

    private static VectorTilePoint IntersectVectorTileEdge(
        VectorTilePoint start,
        VectorTilePoint end,
        VectorTileClipEdge edge)
    {
        double boundary = edge is
            VectorTileClipEdge.Right or VectorTileClipEdge.Bottom
            ? 1
            : 0;
        bool vertical = edge is
            VectorTileClipEdge.Left or VectorTileClipEdge.Right;
        double startValue = vertical ? start.X : start.Y;
        double endValue = vertical ? end.X : end.Y;
        double amount = (boundary - startValue) /
            (endValue - startValue);
        return vertical
            ? new VectorTilePoint(
                boundary,
                start.Y + ((end.Y - start.Y) * amount))
            : new VectorTilePoint(
                start.X + ((end.X - start.X) * amount),
                boundary);
    }

    private static TileVertex CreatePatternVertex(
        MapScreenPoint projected,
        VectorTilePoint source,
        double tileSize,
        double phaseX,
        double phaseY,
        double patternWidth,
        double patternHeight) =>
        new(
            new Vector2((float)projected.X, (float)projected.Y),
            new Vector2(
                (float)((phaseX + (source.X * tileSize)) / patternWidth),
                (float)((phaseY + (source.Y * tileSize)) / patternHeight)));

    private static double PositiveModulo(double value, double modulus)
    {
        double result = value % modulus;
        return result < 0 ? result + modulus : result;
    }

    private unsafe int DrawVectorPolygonPattern(
        IntPtr context,
        List<TileVertex> vertices,
        long textureId,
        double opacity)
    {
        if (vertices.Count < 3 ||
            opacity <= 0 ||
            !_iconTextures.TryGetValue(textureId, out TileTexture? texture))
        {
            return 0;
        }
        TileConstants constants = new(
            new Vector4(
                (float)(2 / Viewport.Width),
                (float)(-2 / Viewport.Height),
                -1,
                1),
            new Vector4(1, 0, 0, 1),
            new Vector4(1, 0, 1, 0),
            new Vector4((float)opacity, 0, 0, 0));
        UpdateSubresource(context, _constantBufferPointer, &constants);
        SetBlendState(context, _premultipliedBlendStatePointer);
        SetInputLayout(context, _inputLayoutPointer);
        SetVertexBuffer(
            context,
            _patternVertexBufferPointer,
            (uint)Marshal.SizeOf<TileVertex>());
        SetVertexShader(
            context,
            _vertexShaderPointer,
            _constantBufferPointer);
        SetPixelShader(
            context,
            _iconPixelShaderPointer,
            texture.ViewPointer,
            _patternSamplerPointer,
            _constantBufferPointer);

        int drawCallCount = 0;
        Span<TileVertex> remaining = CollectionsMarshal.AsSpan(vertices);
        while (!remaining.IsEmpty)
        {
            int count = Math.Min(GeometryVertexCapacity, remaining.Length);
            count -= count % 3;
            if (count == 0)
            {
                break;
            }
            uint startVertex;
            fixed (TileVertex* vertexPointer = remaining)
            {
                uint byteOffset = WriteGeometryVertices(
                    context,
                    _patternVertexBufferPointer,
                    ref _patternStreamCursor,
                    vertexPointer,
                    count * sizeof(TileVertex),
                    GeometryVertexCapacity * sizeof(TileVertex));
                startVertex = byteOffset / (uint)sizeof(TileVertex);
            }
            DrawVertices(context, (uint)count, startVertex);
            drawCallCount++;
            remaining = remaining[count..];
        }
        return drawCallCount;
    }

    private readonly record struct VectorPolygonBatchKey(
        int StyleLayerOrder,
        VectorPolygonBatchKind Kind,
        Vector4 Color,
        long TextureId = 0,
        double Opacity = 1)
    {
        internal Vector4 DrawColor(VectorStyleState? paint) =>
            paint?.Resolve(StyleLayerOrder, Kind == VectorPolygonBatchKind.Outline, Color) ?? Color;
    }

    private enum VectorPolygonBatchKind
    {
        Fill,
        Pattern,
        Outline,
    }

    private enum VectorTileClipEdge
    {
        Left,
        Right,
        Top,
        Bottom,
    }

    private static int CompareVectorPolygonBatches(
        VectorPolygonBatchKey left,
        VectorPolygonBatchKey right)
    {
        int order = left.StyleLayerOrder.CompareTo(right.StyleLayerOrder);
        return order != 0 ? order : left.Kind.CompareTo(right.Kind);
    }

    private sealed record VectorPolygonCachedBatch(
        VectorPolygonBatchKey Key,
        GpuGeometryBuffer Buffer);

    private sealed class VectorPolygonFrameCache(
        LayerRenderSnapshot layer,
        RasterLayerState state,
        long vectorTileVersion,
        ulong fallbackMask,
        double longitude,
        double latitude,
        double zoom,
        double heading,
        double pitch,
        double viewportWidth,
        double viewportHeight,
        VectorPolygonCachedBatch[] batches,
        HashSet<VectorTileInstanceKey> includedTiles,
        VectorPolygonRenderResult result,
        int vertexCount,
        long byteSize) : IDisposable
    {
        private long Generation { get; } = state.GroundGeneration;
        private int TileZoom { get; } = state.Scene!.TileZoom;

        private long SceneVersion { get; } = state.SceneVersion;

        private long VectorTileVersion { get; } = vectorTileVersion;

        internal double Longitude { get; } = longitude;
        internal double Zoom { get; } = zoom;
        internal double Heading { get; } = heading;
        internal long RuntimeId { get; } = layer.RuntimeId;

        internal double Latitude { get; } = latitude;

        internal VectorPolygonCachedBatch[] Batches { get; } = batches;

        internal IReadOnlySet<VectorTileInstanceKey> IncludedTiles { get; } =
            includedTiles;

        internal VectorPolygonRenderResult Result { get; } = result;

        internal int VertexCount { get; } = vertexCount;

        internal long ByteSize { get; } = byteSize;

        internal PendingGeometryCache<VectorPolygonBatchKey, VectorPolygonRenderResult> Pending { get; } = new();

        internal bool MatchesConfiguration(
            LayerRenderSnapshot currentLayer,
            RasterLayerState currentState,
            ulong currentFallbackMask,
            double currentPitch,
            double currentViewportWidth,
            double currentViewportHeight) =>
            layer.RuntimeId == currentLayer.RuntimeId &&
            layer.Opacity == currentLayer.Opacity &&
            Generation == currentState.GroundGeneration &&
            TileZoom == currentState.Scene?.TileZoom &&
            fallbackMask == currentFallbackMask &&
            pitch == currentPitch &&
            viewportWidth == currentViewportWidth &&
            viewportHeight == currentViewportHeight;

        internal bool MatchesVersions(
            RasterLayerState currentState,
            long currentVectorTileVersion) =>
            SceneVersion == currentState.SceneVersion &&
            VectorTileVersion == currentVectorTileVersion;

        public void Dispose()
        {
            Pending.Dispose();
            foreach (VectorPolygonCachedBatch batch in Batches)
            {
                batch.Buffer.Dispose();
            }
        }
    }

    private struct VectorPolygonRenderResult
    {
        public VectorPolygonRenderResult()
        {
            MinimumFallbackOpacity = 1;
        }

        internal int CandidatePolygonCount;
        internal int DrawablePolygonCount;
        internal int TriangleCount;
        internal int OutlineTriangleCount;
        internal int PatternPolygonCount;
        internal int PatternTriangleCount;
        internal bool HasPatternPolygons;
        internal bool HasPixelSizedGeometry;
        internal bool HasViewportTranslation;
        internal int EvaluationFailureCount;
        internal int FallbackInstanceCount;
        internal int FadedFallbackInstanceCount;
        internal int SuppressedFallbackInstanceCount;
        internal double MinimumFallbackOpacity;
        internal double MaximumFallbackOpacity;
        internal int DrawCallCount;

        internal void IncludeStyle(VectorFillStyle style)
        {
            bool translated = style.TranslateX != 0 || style.TranslateY != 0;
            HasPixelSizedGeometry |= translated || (style.Antialias && style.OutlineColor is { W: > 0 });
            HasViewportTranslation |= translated && style.TranslateAnchor == VectorTranslateAnchor.Viewport;
        }

        internal void Add(VectorPolygonRenderResult other)
        {
            HasPixelSizedGeometry |= other.HasPixelSizedGeometry;
            HasViewportTranslation |= other.HasViewportTranslation;
            CandidatePolygonCount += other.CandidatePolygonCount;
            DrawablePolygonCount += other.DrawablePolygonCount;
            TriangleCount += other.TriangleCount;
            OutlineTriangleCount += other.OutlineTriangleCount;
            PatternPolygonCount += other.PatternPolygonCount;
            PatternTriangleCount += other.PatternTriangleCount;
            HasPatternPolygons |= other.HasPatternPolygons;
            EvaluationFailureCount += other.EvaluationFailureCount;
            DrawCallCount += other.DrawCallCount;
        }
    }
}
