using System.Buffers;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using WinUIEx.Maps.Rendering.Diagnostics;

namespace WinUIEx.Maps.Rendering;

internal sealed partial class MapRenderer
{
    private const double MinimumVectorLineRasterWidth = 1;
    private const double FullVectorGeometryFallbackZoomDifference = 1;
    private const double MaximumVectorGeometryFallbackZoomDifference = 2;
    private static readonly MapScreenPoint[] s_vectorLineCircleOffsets =
        CreateVectorLineCircleOffsets();
    private VectorLineFrameCache? _vectorLineFrameCache;
    internal static long VectorDashSkippedSpans;

    private unsafe bool DrawVectorLineLayer(
        IntPtr context,
        LayerRenderSnapshot layer)
    {
        if (_displayZoom < layer.MinZoom ||
            _displayZoom >= layer.MaxZoom ||
            !_rasterLayers.TryGetValue(layer.RuntimeId, out RasterLayerState? state) ||
            state.Scene is null)
        {
            if (_vectorLineFrameCache?.RuntimeId == layer.RuntimeId)
                _vectorLineFrameCache.Pending.Dispose();
            return false;
        }

        if (state.GroundPaint is not null)
            layer = layer with { StyleState = state.GroundPaint };
        ulong fallbackMask = GetFallbackZoomMask(state);
        if (_vectorLineFrameCache is { } cached &&
            cached.MatchesConfiguration(
                layer,
                state,
                fallbackMask,
                _displayZoom,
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
            (cached.Heading == _displayHeading ||
             (!cached.Result.HasRoundGeometry && cached.Result.FallbackInstanceCount == 0 &&
              cached.MatchesVersions(state, _vectorTileVersion) &&
              TryRotateVectorFrame(state, cached.RuntimeId, cached.IncludedTiles,
                  cached.Heading, offsetX, offsetY, out panTransform))))
        {
            bool versionsMatch = cached.MatchesVersions(
                state,
                _vectorTileVersion);
            // Recenter both geometry caches while the old frame still has room
            // to pan. A source tile can be wider than the entire reuse margin.
            if (versionsMatch && cached.Heading == _displayHeading && CanPrepareFlatPan(state) &&
                Math.Max(Math.Abs(offsetX), Math.Abs(offsetY)) >= VectorGeometryCachePanLimit / 2)
            {
                DeferVectorGeometryRebuild(layer, state, fallbackMask);
            }
            bool deferredRebuild = !versionsMatch &&
                DeferVectorGeometryRebuild(layer, state, fallbackMask);
            if (versionsMatch || deferredRebuild)
            {
                Dictionary<VectorLineBatchKey, List<PendingGeometryDraw>>
                    pendingBatches = [];
                List<VectorLineBatchKey> pendingOrder = [];
                List<IDisposable> pendingOwners = [];
                try
                {
                    VectorLineRenderResult result = cached.Result;
                    bool activeFade = false;
                    if (!versionsMatch)
                    {
                        VectorLineRenderResult pendingResult = new();
                        activeFade = CollectPendingVectorLines(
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
                                (int)VectorGeometryKind.Line,
                                pendingTileCount,
                                offsetX,
                                offsetY);
                        pendingOrder.Sort(CompareVectorLineBatches);
                        DrawReusedVectorLines(
                            context,
                            layer.StyleState,
                            cached,
                            pendingBatches,
                            pendingOrder,
                            panTransform,
                            ref pendingResult);
                        result.Add(pendingResult);
                    }
                    else
                    {
                        foreach (VectorLineCachedBatch batch in cached.Batches)
                        {
                            if (!IsVectorOrderVisible(batch.Key.StyleLayerOrder))
                                continue;
                            DrawGpuGeometryBuffer(
                                context,
                                batch.Buffer,
                                batch.Key.DrawColor(layer.StyleState),
                                premultiplied: true,
                                panTransform);
                        }
                    }
                    TraceVectorLineResult(layer, result);
                    MapControlEventSource.Log.VectorGeometryFrameCacheSummary(
                        layer.Style,
                        (int)VectorGeometryKind.Line,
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

        _vectorLineFrameCache?.Dispose();
        _vectorLineFrameCache = null;
        Dictionary<VectorLineBatchKey, NativeGeometryBuffer> batches = [];
        List<VectorLineBatchKey> batchOrder = [];
        try
        {
            VectorLineRenderResult result = new();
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
            bool activeFade = CollectCachedVectorLines(
                layer,
                cachedLevels,
                activeScene,
                batches,
                batchOrder,
                ref result);
            if (activeScene is not null)
            {
                activeFade |= CollectVectorLineScene(
                    layer,
                    activeScene,
                    batches,
                    batchOrder,
                    ref result,
                    includedTiles);
            }

            batchOrder.Sort(CompareVectorLineBatches);
            int vertexCount = batches.Values.Sum(buffer => buffer.Count);
            long retainedByteSize = 0;
            bool shouldRetain = !activeFade &&
                !_zoomAnimation.IsActive &&
                !_headingAnimation.IsActive &&
                !_pitchAnimation.IsActive;
            if (shouldRetain)
            {
                VectorLineCachedBatch[] cachedBatches =
                    CreateVectorLineCachedBatches(
                        DevicePointer,
                        batchOrder,
                        batches);
                retainedByteSize =
                    cachedBatches.Sum(batch => batch.Buffer.ByteSize);
                foreach (var batch in cachedBatches)
                    if (IsVectorOrderVisible(batch.Key.StyleLayerOrder))
                        result.DrawCallCount += batch.Buffer.Chunks.Count;
                _vectorLineFrameCache = new VectorLineFrameCache(
                    layer,
                    state,
                    _vectorTileVersion,
                    fallbackMask,
                    _displayLongitude,
                    _displayLatitude,
                    _displayZoom,
                    _displayHeading,
                    _displayPitch,
                    _viewportWidth,
                    _viewportHeight,
                    cachedBatches,
                    includedTiles,
                    result,
                    vertexCount,
                    retainedByteSize);
                // Draw the immutable buffers on the first frame too, instead of first
                // streaming the same vertices through the dynamic discard buffer.
                foreach (var batch in cachedBatches)
                    if (IsVectorOrderVisible(batch.Key.StyleLayerOrder))
                        DrawGpuGeometryBuffer(context, batch.Buffer, batch.Key.DrawColor(layer.StyleState), premultiplied: true);
            }
            else
            {
                foreach (VectorLineBatchKey key in batchOrder)
                {
                    if (!IsVectorOrderVisible(key.StyleLayerOrder))
                        continue;
                    NativeGeometryBuffer buffer = batches[key];
                    DrawGeometryBuffer(context, buffer, key.DrawColor(layer.StyleState), premultiplied: true);
                    result.DrawCallCount += buffer.Chunks.Count;
                }
            }
            TraceVectorLineResult(layer, result);
            MapControlEventSource.Log.VectorGeometryFrameCacheSummary(
                layer.Style,
                (int)VectorGeometryKind.Line,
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

    private bool CollectPendingVectorLines(
        LayerRenderSnapshot layer,
        RasterLayerState state,
        IReadOnlySet<VectorTileInstanceKey> includedTiles,
        PendingGeometryCache<VectorLineBatchKey, VectorLineRenderResult> cache,
        long maximumBytes,
        Dictionary<VectorLineBatchKey, List<PendingGeometryDraw>> batches,
        List<VectorLineBatchKey> batchOrder,
        List<IDisposable> pendingOwners,
        ref VectorLineRenderResult result,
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
                Dictionary<VectorLineBatchKey, NativeGeometryBuffer> native = [];
                List<VectorLineBatchKey> order = [];
                VectorLineRenderResult tileResult = new();
                try
                {
                    CollectVectorLineTile(layer with { Opacity = 1, FadeDuration = TimeSpan.Zero },
                        visibleTile, tile, native, order, ref tileResult, 1, pending: true);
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
                VectorLineBatchKey fadedKey = batchKey with { Color = batchKey.Color * (float)opacity };
                if (!batches.TryGetValue(fadedKey, out var draws))
                {
                    draws = [];
                    batches.Add(fadedKey, draws);
                    batchOrder.Add(fadedKey);
                }
                draws.Add(new(pending.Buffers[batchKey], transform));
            }
            MapControlEventSource.Log.VectorPendingGeometry((int)VectorGeometryKind.Line,
                reused ? 1 : 0, pending.Retained ? 1 : 0, cache.ByteSize);
        }
        pendingTileCount = pendingTiles.Count;
        return activeFade;
    }

    private void DrawReusedVectorLines(
        IntPtr context,
        VectorStyleState? paint,
        VectorLineFrameCache cached,
        IReadOnlyDictionary<VectorLineBatchKey, List<PendingGeometryDraw>> pending,
        IReadOnlyList<VectorLineBatchKey> pendingOrder,
        MapViewportProjectiveTransform panTransform,
        ref VectorLineRenderResult pendingResult)
    {
        int cachedIndex = 0;
        int pendingIndex = 0;
        while (cachedIndex < cached.Batches.Length ||
            pendingIndex < pendingOrder.Count)
        {
            if (pendingIndex >= pendingOrder.Count ||
                (cachedIndex < cached.Batches.Length &&
                 CompareVectorLineBatches(
                     cached.Batches[cachedIndex].Key,
                     pendingOrder[pendingIndex]) <= 0))
            {
                VectorLineCachedBatch batch = cached.Batches[cachedIndex++];
                if (!IsVectorOrderVisible(batch.Key.StyleLayerOrder))
                    continue;
                DrawGpuGeometryBuffer(
                    context,
                    batch.Buffer,
                    batch.Key.DrawColor(paint),
                    premultiplied: true,
                    panTransform);
            }
            else
            {
                VectorLineBatchKey key = pendingOrder[pendingIndex++];
                if (!IsVectorOrderVisible(key.StyleLayerOrder))
                    continue;
                foreach (var draw in pending[key])
                    pendingResult.DrawCallCount += DrawPendingGeometry(context, draw, key.DrawColor(paint));
            }
        }
    }

    private static VectorLineCachedBatch[] CreateVectorLineCachedBatches(
        IntPtr devicePointer,
        IReadOnlyList<VectorLineBatchKey> batchOrder,
        IReadOnlyDictionary<VectorLineBatchKey, NativeGeometryBuffer> batches,
        CancellationToken cancellationToken = default)
    {
        List<VectorLineCachedBatch> cached = [];
        try
        {
            foreach (VectorLineBatchKey key in batchOrder)
            {
                cancellationToken.ThrowIfCancellationRequested();
                cached.Add(new VectorLineCachedBatch(
                    key,
                    CreateGpuGeometryBuffer(
                        devicePointer,
                        batches[key],
                        cancellationToken)));
                batches[key].Dispose();
            }
            return [.. cached];
        }
        catch
        {
            foreach (VectorLineCachedBatch batch in cached)
            {
                batch.Buffer.Dispose();
            }
            throw;
        }
    }

    private static void TraceVectorLineResult(
        LayerRenderSnapshot layer,
        VectorLineRenderResult result)
    {
        MapControlEventSource.Log.VectorLineRenderBatch(
            layer.Style,
            result.CandidateLineCount,
            result.DrawableLineCount,
            result.TriangleCount,
            result.EvaluationFailureCount,
            result.DrawCallCount);
        MapControlEventSource.Log.VectorLineDecorationSummary(
            layer.Style,
            1,
            result.DashedLineCount,
            result.DashTriangleCount);
        MapControlEventSource.Log.VectorAdvancedLineStyleSummary(
            layer.Style,
            result.OffsetLineCount,
            result.GapLineCount,
            result.GradientLineCount,
            result.BlurredLineCount,
            result.MiterLineCount);
        if (result.FallbackInstanceCount != 0)
        {
            MapControlEventSource.Log.VectorLineFallbackSummary(
                layer.Style,
                result.FallbackInstanceCount,
                result.DrawnFallbackInstanceCount,
                result.SuppressedFallbackInstanceCount,
                result.MaximumFallbackZoomDifference);
            MapControlEventSource.Log.VectorGeometryFallbackOpacitySummary(
                layer.Style,
                (int)VectorGeometryKind.Line,
                result.FallbackInstanceCount,
                result.FadedFallbackInstanceCount,
                result.SuppressedFallbackInstanceCount,
                result.MinimumFallbackOpacity,
                result.MaximumFallbackOpacity);
        }
    }

    private bool CollectVectorLineScene(
        LayerRenderSnapshot layer,
        MapScene scene,
        Dictionary<VectorLineBatchKey, NativeGeometryBuffer> batches,
        List<VectorLineBatchKey> batchOrder,
        ref VectorLineRenderResult result,
        ISet<VectorTileInstanceKey>? includedTiles = null)
    {
        bool activeFade = false;
        foreach (VisibleTile visibleTile in scene.VisibleTiles)
        {
            RasterTileKey key = new(layer.RuntimeId, visibleTile.Id);
            if (_vectorTiles.TryGetValue(key, out VectorTileCacheEntry? tile))
            {
                includedTiles?.Add(new(key, visibleTile.WorldX));
                activeFade |= CollectVectorLineTile(
                    layer,
                    visibleTile,
                    tile,
                    batches,
                    batchOrder,
                    ref result,
                    opacityMultiplier: 1);
            }
        }
        return activeFade;
    }

    private bool CollectCachedVectorLines(
        LayerRenderSnapshot layer,
        IReadOnlySet<int> tileZooms,
        MapScene? activeScene,
        Dictionary<VectorLineBatchKey, NativeGeometryBuffer> batches,
        List<VectorLineBatchKey> batchOrder,
        ref VectorLineRenderResult result)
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
            double zoomDifference = Math.Abs(_displayZoom - key.Id.Zoom);
            result.FallbackInstanceCount += instances.Count;
            result.MaximumFallbackZoomDifference = Math.Max(
                result.MaximumFallbackZoomDifference,
                zoomDifference);
            double opacityMultiplier = ComputeVectorGeometryFallbackOpacity(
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
                activeFade |= CollectVectorLineTile(
                    layer,
                    instance,
                    tile,
                    batches,
                    batchOrder,
                    ref result,
                    opacityMultiplier,
                    GetVectorFallbackStyleZoom(_displayZoom, key.Id.Zoom, layer.TileSize));
            }
        }
        return activeFade;
    }

    internal static double ComputeVectorGeometryFallbackOpacity(
        double displayZoom,
        int tileZoom,
        double replacementOpacity)
    {
        if (!double.IsFinite(displayZoom))
        {
            return 0;
        }
        // Coarser geometry is still coverage, even after several skipped levels.
        // Keep the distance limit only for finer geometry retained while zooming out.
        double zoomDifference = tileZoom - displayZoom;
        double distanceOpacity = zoomDifference <=
            FullVectorGeometryFallbackZoomDifference
            ? 1
            : 1 - Math.Clamp(
                (zoomDifference - FullVectorGeometryFallbackZoomDifference) /
                (MaximumVectorGeometryFallbackZoomDifference -
                    FullVectorGeometryFallbackZoomDifference),
                0,
                1);
        return distanceOpacity *
            (1 - (double.IsNaN(replacementOpacity)
                ? 0
                : Math.Clamp(replacementOpacity, 0, 1)));
    }

    // Previously drawn fallback geometry keeps its last drawable style zoom. Tiles that
    // were never drawn use their native tier so zoom-limited coarse layers remain available.
    internal static double GetVectorFallbackStyleZoom(
        double displayZoom,
        int tileZoom,
        int tileSize) =>
        Math.Min(displayZoom, tileZoom + Math.Log2(tileSize / MapCamera.TileSize));

    internal double GetVectorGeometryReplacementOpacity(
        long sourceId,
        TileId fallbackTile,
        MapScene? activeScene,
        TimeSpan fadeDuration,
        IReadOnlySet<int>? fallbackZooms = null)
    {
        if (activeScene is null)
        {
            return 0;
        }
        _rasterLayers.TryGetValue(sourceId, out RasterLayerState? state);
        bool hasOverlap = false;
        double replacementOpacity = 1;
        foreach (TileId activeTile in activeScene.RequiredTiles)
        {
            if ((state is not null && !state.IncludesTile(activeTile)) ||
                !TilesOverlap(fallbackTile, activeTile))
            {
                continue;
            }
            hasOverlap = true;
            double coveredOpacity = 0;
            if (_vectorTiles.TryGetValue(
                    new RasterTileKey(sourceId, activeTile),
                    out VectorTileCacheEntry? tile))
            {
                coveredOpacity = ComputeLayerTileOpacity(
                    Stopwatch.GetElapsedTime(tile.ReadyTimestamp), fadeDuration, 1);
            }
            // A nearer cached ancestor can replace older, more generalized coverage
            // without waiting for the final zoom. Never count another source or finer tiles.
            if (coveredOpacity < 1 && fallbackZooms is not null)
            {
                foreach (int zoom in fallbackZooms)
                {
                    if (zoom <= fallbackTile.Zoom || zoom >= activeTile.Zoom)
                    {
                        continue;
                    }
                    int shift = activeTile.Zoom - zoom;
                    TileId ancestor = new(zoom, activeTile.X >> shift, activeTile.Y >> shift);
                    if (_vectorTiles.TryGetValue(new RasterTileKey(sourceId, ancestor), out tile))
                    {
                        coveredOpacity = Math.Max(coveredOpacity, ComputeLayerTileOpacity(
                            Stopwatch.GetElapsedTime(tile.ReadyTimestamp), fadeDuration, 1));
                    }
                }
            }
            if (coveredOpacity <= 0)
            {
                return 0;
            }
            replacementOpacity = Math.Min(
                replacementOpacity,
                coveredOpacity);
        }
        return hasOverlap ? replacementOpacity : 0;
    }

    private bool CollectVectorLineTile(
        LayerRenderSnapshot layer,
        VisibleTile visibleTile,
        VectorTileCacheEntry tile,
        Dictionary<VectorLineBatchKey, NativeGeometryBuffer> batches,
        List<VectorLineBatchKey> batchOrder,
        ref VectorLineRenderResult result,
        double opacityMultiplier,
        double? styleZoom = null,
        bool pending = false)
    {
        tile.MarkUsed();
        VectorLineResolution resolution = tile.GetLines(
            styleZoom ?? _displayZoom, isFallback: styleZoom.HasValue, displayZoom: _displayZoom);
        result.CandidateLineCount += resolution.Lines.Length;
        result.EvaluationFailureCount += resolution.EvaluationFailureCount;
        double tileOpacity = ComputeLayerTileOpacity(
            Stopwatch.GetElapsedTime(tile.ReadyTimestamp),
            layer.FadeDuration,
            layer.Opacity);
        double opacity = tileOpacity * opacityMultiplier;
        // Animated views stream this geometry once. Only reusable frames need a pan margin.
        bool transient = !pending && (_zoomAnimation.IsActive || _headingAnimation.IsActive ||
            _pitchAnimation.IsActive || tileOpacity < layer.Opacity);
        foreach (VectorTileStyledLine line in resolution.Lines)
        {
            if (transient && !IsVectorOrderVisible(line.StyleLayerOrder))
                continue;
            VectorLineStyle rasterStyle =
                PrepareVectorLineForRasterization(line.Style);
            int triangleCount = AppendVectorTileLineTriangles(
                line, rasterStyle, visibleTile, _viewportWidth, _viewportHeight,
                _displayHeading, _displayPitch, opacity, batches, batchOrder, transient);
            if (triangleCount == 0)
            {
                continue;
            }
            result.DrawableLineCount++;
            result.TriangleCount += triangleCount;
            if (!line.Style.DashArray.IsDefaultOrEmpty)
            {
                result.DashedLineCount++;
                result.DashTriangleCount += triangleCount;
            }
            result.AddAdvancedStyle(line.Style);
        }
        return tileOpacity < layer.Opacity;
    }

    private static int AppendVectorTileLineTriangles(
        VectorTileStyledLine line, VectorLineStyle style, VisibleTile tile,
        double width, double height, double heading, double pitch, double opacity,
        Dictionary<VectorLineBatchKey, NativeGeometryBuffer> batches,
        List<VectorLineBatchKey> batchOrder, bool transient = false)
    {
        // Preserve tips of miters whose centers are outside the viewport.
        double padding = transient
            ? Math.Min(VectorGeometryCachePadding,
                2 + (style.Width / 2 + style.Blur) * Math.Max(1, style.MiterLimit))
            : VectorGeometryCachePadding;
        MapScreenPoint[] projected = MapScreenPointPool.Rent(
            line.ProjectedPointCount + (line.IsClosed ? 1 : 0));
        try
        {
            if (!line.IsClosed)
            {
                ProjectVectorLine(line.Points, tile, width, height, heading, pitch,
                    projected.AsSpan(0, line.Points.Length));
                return AppendStyledVectorLineTriangles(projected.AsSpan(0, line.Points.Length),
                    style, line.StyleLayerOrder, opacity, width, height,
                    padding, batches, batchOrder);
            }

            MapCamera.ViewportProjection projection = new(heading, pitch, height);
            int triangles = 0, count = 0;
            int segments = line.Points.Length;
            if (segments < 3)
                return 0;
            if (line.Points[0] == line.Points[^1])
                segments--;
            int first = 0;
            for (int i = 0; i < segments; i++)
            {
                VectorTilePoint point = line.Points[i];
                if (point.X < 0 || point.X > 1 || point.Y < 0 || point.Y > 1)
                {
                    first = i;
                    break;
                }
            }
            VectorTilePoint previousEnd = default;
            for (int i = 1; i <= segments; i++)
            {
                VectorTilePoint start = line.Points[(first + i - 1) % segments];
                VectorTilePoint end = line.Points[(first + i) % segments];
                if (!TryClipVectorPolygonOutlineSegment(start, end, out var clippedStart, out var clippedEnd))
                {
                    Flush();
                    continue;
                }
                if (count != 0 && previousEnd != clippedStart)
                    Flush();
                if (count == 0)
                    projected[count++] = ProjectVectorPoint(clippedStart, tile, width, height, projection);
                projected[count++] = ProjectVectorPoint(clippedEnd, tile, width, height, projection);
                previousEnd = clippedEnd;
                if (clippedEnd != end)
                    Flush();
            }
            Flush();
            return triangles;

            void Flush()
            {
                if (count >= 2)
                    triangles += AppendStyledVectorLineTriangles(projected.AsSpan(0, count),
                        style, line.StyleLayerOrder, opacity, width, height,
                        padding, batches, batchOrder);
                count = 0;
            }
        }
        finally
        {
            MapScreenPointPool.Return(projected);
        }
    }

    internal static VectorLineStyle PrepareVectorLineForRasterization(
        VectorLineStyle style)
    {
        if (style.Width >= MinimumVectorLineRasterWidth)
        {
            return style;
        }
        double coverage = Math.Clamp(
            style.Width / MinimumVectorLineRasterWidth,
            0,
            1);
        return style with
        {
            Color = style.Color * (float)coverage,
            Width = MinimumVectorLineRasterWidth,
            Gradient = VectorLineGradientStop.ApplyOpacity(style.Gradient, (float)coverage),
        };
    }

    private static int AppendStyledVectorLineTriangles(
        ReadOnlySpan<MapScreenPoint> points,
        VectorLineStyle style,
        int styleLayerOrder,
        double opacity,
        double viewportWidth,
        double viewportHeight,
        double viewportPadding,
        Dictionary<VectorLineBatchKey, NativeGeometryBuffer> batches,
        List<VectorLineBatchKey> batchOrder)
    {
        if (points.Length < 2)
            return 0;
        double[]? rental = null;
        try
        {
            ReadOnlySpan<double> distances = default;
            if (!style.Gradient.IsDefaultOrEmpty)
            {
                rental = ArrayPool<double>.Shared.Rent(points.Length);
                rental[0] = 0;
                for (int index = 1; index < points.Length; index++)
                {
                    double deltaX = points[index].X - points[index - 1].X;
                    double deltaY = points[index].Y - points[index - 1].Y;
                    rental[index] = rental[index - 1] +
                        Math.Sqrt((deltaX * deltaX) + (deltaY * deltaY));
                }
                distances = rental.AsSpan(0, points.Length);
            }
            return AppendStyledVectorLineTriangles(
                points, distances, style, styleLayerOrder, opacity,
                viewportWidth, viewportHeight, viewportPadding, batches, batchOrder);
        }
        finally
        {
            if (rental is not null)
                ArrayPool<double>.Shared.Return(rental);
        }
    }

    private static int AppendStyledVectorLineTriangles(
        ReadOnlySpan<MapScreenPoint> points,
        ReadOnlySpan<double> distances,
        VectorLineStyle style,
        int styleLayerOrder,
        double opacity,
        double viewportWidth,
        double viewportHeight,
        double viewportPadding,
        Dictionary<VectorLineBatchKey, NativeGeometryBuffer> batches,
        List<VectorLineBatchKey> batchOrder)
    {
        int triangleCount = 0;
        if (style.Blur > 0)
        {
            for (int pass = 0; pass < 3; pass++)
            {
                double amount = (3 - pass) / 3d;
                triangleCount += AppendVectorLineColorRuns(
                    points,
                    distances,
                    style with
                    {
                        Width = style.Width + (style.Blur * amount * 2),
                        Blur = 0,
                    },
                    styleLayerOrder,
                    pass,
                    opacity * (0.1 + (pass * 0.08)),
                    viewportWidth,
                    viewportHeight,
                    viewportPadding,
                    batches,
                    batchOrder);
            }
        }
        triangleCount += AppendVectorLineColorRuns(
            points,
            distances,
            style with { Blur = 0 },
            styleLayerOrder,
            3,
            opacity,
            viewportWidth,
            viewportHeight,
            viewportPadding,
            batches,
            batchOrder);
        return triangleCount;
    }

    private static int AppendVectorLineColorRuns(
        ReadOnlySpan<MapScreenPoint> points,
        ReadOnlySpan<double> distances,
        VectorLineStyle style,
        int styleLayerOrder,
        int passOrder,
        double opacity,
        double viewportWidth,
        double viewportHeight,
        double viewportPadding,
        Dictionary<VectorLineBatchKey, NativeGeometryBuffer> batches,
        List<VectorLineBatchKey> batchOrder)
    {
        if (style.Gradient.IsDefaultOrEmpty)
        {
            VectorLineBatchKey key = new(
                styleLayerOrder,
                passOrder,
                style.Color * (float)opacity);
            return AppendVectorLineTriangles(
                points,
                style with { Color = key.Color },
                viewportWidth,
                viewportHeight,
                viewportPadding,
                GetOrCreateVectorLineBuffer(key, batches, batchOrder));
        }

        double totalLength = distances[^1];
        if (!double.IsFinite(totalLength) || totalLength <= 1e-7)
        {
            return 0;
        }

        int triangleCount = 0;
        VectorLineStyle segmentStyle = style with
        {
            Cap = VectorLineCap.Butt,
            Join = VectorLineJoin.Bevel,
            Gradient = [],
        };
        Span<MapScreenPoint> segment = stackalloc MapScreenPoint[2];
        for (int index = 0; index + 1 < points.Length; index++)
        {
            double segmentLength = distances[index + 1] - distances[index];
            int subdivisionCount = (int)Math.Clamp(
                Math.Ceiling(segmentLength / 8),
                1,
                64);
            MapScreenPoint start = points[index];
            MapScreenPoint end = points[index + 1];
            for (int subdivision = 0;
                subdivision < subdivisionCount;
                subdivision++)
            {
                double startAmount = subdivision / (double)subdivisionCount;
                double endAmount = (subdivision + 1d) / subdivisionCount;
                double progress = (
                    distances[index] +
                    (segmentLength * ((startAmount + endAmount) / 2))) /
                    totalLength;
                Vector4 color = QuantizeLineGradientColor(
                    ResolveLineGradientColor(style.Gradient, progress) *
                        (float)opacity);
                VectorLineBatchKey key = new(
                    styleLayerOrder,
                    passOrder,
                    color);
                segment[0] = new MapScreenPoint(
                    start.X + ((end.X - start.X) * startAmount),
                    start.Y + ((end.Y - start.Y) * startAmount));
                segment[1] = new MapScreenPoint(
                    start.X + ((end.X - start.X) * endAmount),
                    start.Y + ((end.Y - start.Y) * endAmount));
                triangleCount += AppendVectorLineTriangles(
                    segment,
                    segmentStyle with { Color = color },
                    viewportWidth,
                    viewportHeight,
                    viewportPadding,
                    GetOrCreateVectorLineBuffer(key, batches, batchOrder));
            }
        }
        return triangleCount;
    }

    private static NativeGeometryBuffer GetOrCreateVectorLineBuffer(
        VectorLineBatchKey key,
        Dictionary<VectorLineBatchKey, NativeGeometryBuffer> batches,
        List<VectorLineBatchKey> batchOrder)
    {
        if (!batches.TryGetValue(key, out NativeGeometryBuffer? buffer))
        {
            buffer = new NativeGeometryBuffer();
            batches.Add(key, buffer);
            batchOrder.Add(key);
        }
        return buffer;
    }

    internal static Vector4 ResolveLineGradientColor(
        ImmutableArray<VectorLineGradientStop> stops,
        double progress)
    {
        if (stops.IsDefaultOrEmpty)
        {
            return default;
        }
        progress = Math.Clamp(progress, 0, 1);
        if (progress <= stops[0].Offset)
        {
            return stops[0].Color;
        }
        for (int index = 1; index < stops.Length; index++)
        {
            if (progress > stops[index].Offset)
            {
                continue;
            }
            VectorLineGradientStop previous = stops[index - 1];
            VectorLineGradientStop next = stops[index];
            double amount = (progress - previous.Offset) /
                (next.Offset - previous.Offset);
            return Vector4.Lerp(
                previous.Color,
                next.Color,
                (float)amount);
        }
        return stops[^1].Color;
    }

    internal static VectorLineStyleBatchMetrics GetVectorLineStyleBatchMetrics(
        IReadOnlyList<MapScreenPoint> points,
        VectorLineStyle style,
        double viewportWidth,
        double viewportHeight)
    {
        Dictionary<VectorLineBatchKey, NativeGeometryBuffer> batches = [];
        List<VectorLineBatchKey> order = [];
        try
        {
            int triangleCount = AppendStyledVectorLineTriangles(
                points is MapScreenPoint[] array ? array : points.ToArray(),
                style,
                0,
                1,
                viewportWidth,
                viewportHeight,
                0,
                batches,
                order);
            return new VectorLineStyleBatchMetrics(
                batches.Count,
                triangleCount,
                order.Select(key => key.PassOrder).Distinct().Count());
        }
        finally
        {
            foreach (NativeGeometryBuffer buffer in batches.Values)
            {
                buffer.Dispose();
            }
        }
    }

    private static Vector4 QuantizeLineGradientColor(Vector4 color) =>
        new(
            MathF.Round(color.X * 32) / 32,
            MathF.Round(color.Y * 32) / 32,
            MathF.Round(color.Z * 32) / 32,
            MathF.Round(color.W * 32) / 32);

    internal readonly record struct VectorLineStyleBatchMetrics(
        int BatchCount,
        int TriangleCount,
        int PassCount);

    internal static MapScreenPoint[] ProjectVectorLine(
        ReadOnlySpan<VectorTilePoint> points,
        VisibleTile tile,
        double viewportWidth,
        double viewportHeight,
        double heading,
        double pitch)
    {
        MapScreenPoint[] projected = new MapScreenPoint[points.Length];
        ProjectVectorLine(
            points,
            tile,
            viewportWidth,
            viewportHeight,
            heading,
            pitch,
            projected);
        return projected;
    }

    private static void ProjectVectorLine(
        ReadOnlySpan<VectorTilePoint> points,
        VisibleTile tile,
        double viewportWidth,
        double viewportHeight,
        double heading,
        double pitch,
        Span<MapScreenPoint> projected)
    {
        MapCamera.ViewportProjection projection = new(heading, pitch, viewportHeight);
        for (int index = 0; index < points.Length; index++)
        {
            projected[index] = ProjectVectorPoint(
                points[index],
                tile,
                viewportWidth,
                viewportHeight,
                projection);
        }
        if (projected.Length > points.Length)
            projected[points.Length] = projected[0];
    }

    private static MapScreenPoint ProjectVectorPoint(
        VectorTilePoint point,
        VisibleTile tile,
        double viewportWidth,
        double viewportHeight,
        double heading,
        double pitch)
        => ProjectVectorPoint(point, tile, viewportWidth, viewportHeight,
            new MapCamera.ViewportProjection(heading, pitch, viewportHeight));

    private static MapScreenPoint ProjectVectorPoint(
        VectorTilePoint point,
        VisibleTile tile,
        double viewportWidth,
        double viewportHeight,
        in MapCamera.ViewportProjection projection,
        double translateX = 0,
        double translateY = 0,
        VectorTranslateAnchor translateAnchor = VectorTranslateAnchor.Map)
    {
        double x = tile.Left + (point.X * tile.Size) - (viewportWidth / 2);
        double y = tile.Top + (point.Y * tile.Size) - (viewportHeight / 2);
        if (translateAnchor == VectorTranslateAnchor.Map)
        {
            x += translateX;
            y += translateY;
        }
        projection.Transform(x, y, out x, out y);
        if (translateAnchor == VectorTranslateAnchor.Viewport)
        {
            x += translateX;
            y += translateY;
        }
        return new MapScreenPoint(
            x + (viewportWidth / 2),
            y + (viewportHeight / 2));
    }

    internal static MapScreenPoint[] ExpandVectorLineTriangles(
        IReadOnlyList<MapScreenPoint> points,
        VectorLineStyle style,
        double viewportWidth,
        double viewportHeight)
    {
        using NativeGeometryBuffer triangles = new();
        MapScreenPoint[] source = points as MapScreenPoint[] ??
            points.ToArray();
        AppendVectorLineTriangles(
            source,
            style,
            viewportWidth,
            viewportHeight,
            0,
            triangles);
        return triangles.ToArray();
    }

    private static int AppendVectorLineTriangles(
        ReadOnlySpan<MapScreenPoint> points,
        VectorLineStyle style,
        double viewportWidth,
        double viewportHeight,
        double viewportPadding,
        NativeGeometryBuffer triangles)
    {
        if (points.Length < 2 ||
            style.Width <= 0 ||
            viewportWidth <= 0 ||
            viewportHeight <= 0)
        {
            return 0;
        }

        if (style.Offset != 0 || style.GapWidth > 0)
        {
            MapScreenPoint[] center = OffsetVectorLine(points, style.Offset);
            VectorLineStyle centeredStyle = style with
            {
                Offset = 0,
                GapWidth = 0,
            };
            if (style.GapWidth <= 0)
            {
                return AppendVectorLineTriangles(
                    center,
                    centeredStyle,
                    viewportWidth,
                    viewportHeight,
                    viewportPadding,
                    triangles);
            }
            double bandOffset = (style.GapWidth + style.Width) / 2;
            int gapInitialCount = triangles.Count;
            AppendVectorLineTriangles(
                OffsetVectorLine(center, bandOffset),
                centeredStyle,
                viewportWidth,
                viewportHeight,
                viewportPadding,
                triangles);
            AppendVectorLineTriangles(
                OffsetVectorLine(center, -bandOffset),
                centeredStyle,
                viewportWidth,
                viewportHeight,
                viewportPadding,
                triangles);
            return (triangles.Count - gapInitialCount) / 3;
        }

        if (!style.DashArray.IsDefaultOrEmpty)
        {
            return AppendDashedVectorLineTriangles(
                points,
                style with { DashArray = [] },
                style.DashArray.AsSpan(),
                viewportWidth,
                viewportHeight,
                viewportPadding,
                triangles);
        }

        int initialCount = triangles.Count;
        double halfWidth = style.Width / 2;
        bool closed = points.Length > 2 && points[0] == points[^1];
        for (int index = 0; index + 1 < points.Length; index++)
        {
            MapScreenPoint start = points[index];
            MapScreenPoint end = points[index + 1];
            double deltaX = end.X - start.X;
            double deltaY = end.Y - start.Y;
            double length = Math.Sqrt((deltaX * deltaX) + (deltaY * deltaY));
            if (!double.IsFinite(length) || length <= 1e-7)
            {
                continue;
            }
            double unitX = deltaX / length;
            double unitY = deltaY / length;
            if (!closed && style.Cap == VectorLineCap.Square)
            {
                if (index == 0)
                {
                    start = new MapScreenPoint(
                        start.X - (unitX * halfWidth),
                        start.Y - (unitY * halfWidth));
                }
                if (index + 2 == points.Length)
                {
                    end = new MapScreenPoint(
                        end.X + (unitX * halfWidth),
                        end.Y + (unitY * halfWidth));
                }
            }
            if (!RectangleIntersectsViewport(
                    start,
                    end,
                    halfWidth,
                    viewportWidth,
                    viewportHeight,
                    viewportPadding))
            {
                continue;
            }

            double perpendicularX = -unitY * halfWidth;
            double perpendicularY = unitX * halfWidth;
            MapScreenPoint first = new(
                start.X + perpendicularX,
                start.Y + perpendicularY);
            MapScreenPoint second = new(
                end.X + perpendicularX,
                end.Y + perpendicularY);
            MapScreenPoint third = new(
                end.X - perpendicularX,
                end.Y - perpendicularY);
            MapScreenPoint fourth = new(
                start.X - perpendicularX,
                start.Y - perpendicularY);
            AddQuad(triangles, first, second, third, fourth);
        }

        for (int index = closed ? 0 : 1; index + 1 < points.Length; index++)
        {
            MapScreenPoint previous = points[index == 0 ? points.Length - 2 : index - 1];
            MapScreenPoint join = points[index];
            MapScreenPoint next = points[index + 1];
            if (!PointNearViewport(
                    join,
                    halfWidth,
                    viewportWidth,
                    viewportHeight,
                    viewportPadding))
            {
                continue;
            }
            if (style.Join == VectorLineJoin.Round)
            {
                AddCircle(triangles, join, halfWidth);
            }
            else if (style.Join == VectorLineJoin.Miter)
            {
                AddMiterJoin(
                    triangles,
                    previous,
                    join,
                    next,
                    halfWidth,
                    style.MiterLimit);
            }
            else
            {
                AddBevelJoin(triangles, previous, join, next, halfWidth);
            }
        }
        if (!closed && style.Cap == VectorLineCap.Round)
        {
            if (PointNearViewport(
                    points[0],
                    halfWidth,
                    viewportWidth,
                    viewportHeight,
                    viewportPadding))
            {
                AddCircle(triangles, points[0], halfWidth);
            }
            if (PointNearViewport(
                    points[^1],
                    halfWidth,
                    viewportWidth,
                    viewportHeight,
                    viewportPadding))
            {
                AddCircle(triangles, points[^1], halfWidth);
            }
        }
        return (triangles.Count - initialCount) / 3;
    }

    private static MapScreenPoint[] OffsetVectorLine(
        ReadOnlySpan<MapScreenPoint> points,
        double offset)
    {
        if (offset == 0)
        {
            return points.ToArray();
        }
        MapScreenPoint[] result = new MapScreenPoint[points.Length];
        bool closed = points.Length > 2 && points[0] == points[^1];
        for (int index = 0; index < points.Length; index++)
        {
            MapScreenPoint previous = points[closed && (index == 0 || index == points.Length - 1)
                ? points.Length - 2 : Math.Max(0, index - 1)];
            MapScreenPoint current = points[index];
            MapScreenPoint next = points[closed && index == points.Length - 1
                ? 1 : Math.Min(points.Length - 1, index + 1)];
            bool hasPrevious = TryGetRightNormal(
                previous,
                current,
                out MapScreenPoint previousNormal);
            bool hasNext = TryGetRightNormal(
                current,
                next,
                out MapScreenPoint nextNormal);
            if (!hasPrevious && !hasNext)
            {
                result[index] = current;
                continue;
            }
            if (!hasPrevious)
            {
                previousNormal = nextNormal;
            }
            if (!hasNext)
            {
                nextNormal = previousNormal;
            }
            double miterX = previousNormal.X + nextNormal.X;
            double miterY = previousNormal.Y + nextNormal.Y;
            double miterLength = Math.Sqrt(
                (miterX * miterX) + (miterY * miterY));
            double denominator = miterLength <= 1e-7
                ? 0
                : ((miterX / miterLength) * nextNormal.X) +
                  ((miterY / miterLength) * nextNormal.Y);
            double scale = Math.Abs(denominator) <= 0.25
                ? offset
                : offset / denominator;
            scale = Math.Clamp(
                scale,
                -Math.Abs(offset) * 4,
                Math.Abs(offset) * 4);
            result[index] = miterLength <= 1e-7
                ? new MapScreenPoint(
                    current.X + (nextNormal.X * offset),
                    current.Y + (nextNormal.Y * offset))
                : new MapScreenPoint(
                    current.X + ((miterX / miterLength) * scale),
                    current.Y + ((miterY / miterLength) * scale));
        }
        return result;
    }

    private static bool TryGetRightNormal(
        MapScreenPoint start,
        MapScreenPoint end,
        out MapScreenPoint normal)
    {
        double deltaX = end.X - start.X;
        double deltaY = end.Y - start.Y;
        double length = Math.Sqrt((deltaX * deltaX) + (deltaY * deltaY));
        if (!double.IsFinite(length) || length <= 1e-7)
        {
            normal = default;
            return false;
        }
        normal = new MapScreenPoint(deltaY / length, -deltaX / length);
        return true;
    }

    private static int AppendDashedVectorLineTriangles(
        ReadOnlySpan<MapScreenPoint> points,
        VectorLineStyle style,
        ReadOnlySpan<double> dashArray,
        double viewportWidth,
        double viewportHeight,
        double viewportPadding,
        NativeGeometryBuffer triangles)
    {
        const double epsilon = 1e-7;
        int initialCount = triangles.Count;
        int dashIndex = 0;
        double dashRemaining = dashArray[0];
        bool draw = true;
        List<MapScreenPoint> span = [];
        double period = 0;
        foreach (double length in dashArray)
            if (length > epsilon)
                period += length;
        if ((dashArray.Length & 1) != 0)
            period *= 2;
        bool canSkip = double.IsFinite(period) && period > epsilon;
        double clipPadding = viewportPadding + style.Width * Math.Max(1, style.MiterLimit) + 2;

        for (int segmentIndex = 0;
            segmentIndex + 1 < points.Length;
            segmentIndex++)
        {
            MapScreenPoint segmentStart = points[segmentIndex];
            MapScreenPoint segmentEnd = points[segmentIndex + 1];
            double deltaX = segmentEnd.X - segmentStart.X;
            double deltaY = segmentEnd.Y - segmentStart.Y;
            double segmentLength = Math.Sqrt(
                (deltaX * deltaX) + (deltaY * deltaY));
            if (!double.IsFinite(segmentLength) || segmentLength <= epsilon)
            {
                continue;
            }

            double consumed = 0;
            double visibleEnd = segmentLength;
            if (canSkip)
            {
                double visibleStart;
                if (TryGetVectorDashVisibleInterval(segmentStart, segmentEnd, viewportWidth,
                        viewportHeight, clipPadding, out double enter, out double leave))
                {
                    visibleStart = enter * segmentLength;
                    visibleEnd = leave * segmentLength;
                }
                else
                {
                    visibleStart = visibleEnd = segmentLength;
                }
                double skipped = WholeDashPeriods(visibleStart, period);
                if (skipped > 0)
                {
                    FlushClippedDashSpan(span, style, viewportWidth, viewportHeight, viewportPadding, triangles);
                    consumed = skipped;
                    RecordVectorDashSkip();
                }
            }
            while (consumed < segmentLength - epsilon)
            {
                int skippedEntries = 0;
                while (dashRemaining <= epsilon &&
                    skippedEntries++ < dashArray.Length)
                {
                    if (draw && span.Count >= 2)
                    {
                        AppendVectorLineTriangles(
                            CollectionsMarshal.AsSpan(span),
                            style,
                            viewportWidth,
                            viewportHeight,
                            viewportPadding,
                            triangles);
                        span.Clear();
                    }
                    dashIndex = (dashIndex + 1) % dashArray.Length;
                    draw = !draw;
                    dashRemaining = dashArray[dashIndex];
                }
                if (dashRemaining <= epsilon)
                {
                    break;
                }

                double length = Math.Min(
                    dashRemaining,
                    segmentLength - consumed);
                double startAmount = consumed / segmentLength;
                double endAmount = (consumed + length) / segmentLength;
                MapScreenPoint start = new(
                    segmentStart.X + (deltaX * startAmount),
                    segmentStart.Y + (deltaY * startAmount));
                MapScreenPoint end = new(
                    segmentStart.X + (deltaX * endAmount),
                    segmentStart.Y + (deltaY * endAmount));
                if (draw)
                {
                    AddDistinctPoint(span, start);
                    AddDistinctPoint(span, end);
                }
                consumed += length;
                dashRemaining -= length;
                if (canSkip && consumed >= visibleEnd)
                {
                    double skipped = WholeDashPeriods(segmentLength - consumed, period);
                    if (skipped > 0)
                    {
                        FlushClippedDashSpan(span, style, viewportWidth, viewportHeight, viewportPadding, triangles);
                        consumed += skipped;
                        RecordVectorDashSkip();
                    }
                }
            }
        }

        if (draw && span.Count >= 2)
        {
            AppendVectorLineTriangles(
                CollectionsMarshal.AsSpan(span),
                style,
                viewportWidth,
                viewportHeight,
                viewportPadding,
                triangles);
        }
        return (triangles.Count - initialCount) / 3;
    }

    // Whole periods preserve the current dash index, remaining length, and on/off
    // phase. Padding keeps the artificial split caps/joins outside visible coverage.
    private static double WholeDashPeriods(double distance, double period)
    {
        double skipped = Math.Floor(distance / period) * period;
        return skipped > distance ? Math.Max(0, skipped - period) : skipped;
    }

    private static void FlushClippedDashSpan(List<MapScreenPoint> span, VectorLineStyle style,
        double width, double height, double padding, NativeGeometryBuffer triangles)
    {
        if (span.Count >= 2)
            AppendVectorLineTriangles(CollectionsMarshal.AsSpan(span), style, width, height, padding, triangles);
        span.Clear();
    }

    private static void RecordVectorDashSkip()
    {
        if (MapControlEventSource.Log.IsEnabled(System.Diagnostics.Tracing.EventLevel.Verbose,
                MapControlEventSource.Keywords.Frames))
            Interlocked.Increment(ref VectorDashSkippedSpans);
    }

    private static bool TryGetVectorDashVisibleInterval(MapScreenPoint start, MapScreenPoint end,
        double width, double height, double padding, out double enter, out double leave)
    {
        double lower = 0, upper = 1;
        double dx = end.X - start.X, dy = end.Y - start.Y;
        bool visible = Clip(-dx, start.X + padding) && Clip(dx, width + padding - start.X) &&
            Clip(-dy, start.Y + padding) && Clip(dy, height + padding - start.Y);
        enter = lower;
        leave = upper;
        return visible;

        bool Clip(double direction, double distance)
        {
            if (direction == 0)
                return distance >= 0;
            double amount = distance / direction;
            if (direction < 0)
            {
                if (amount > upper)
                    return false;
                lower = Math.Max(lower, amount);
            }
            else
            {
                if (amount < lower)
                    return false;
                upper = Math.Min(upper, amount);
            }
            return true;
        }
    }

    private static void AddDistinctPoint(
        List<MapScreenPoint> points,
        MapScreenPoint point)
    {
        if (points.Count == 0 ||
            Math.Abs(points[^1].X - point.X) > 1e-7 ||
            Math.Abs(points[^1].Y - point.Y) > 1e-7)
        {
            points.Add(point);
        }
    }

    private static void AddQuad(
        NativeGeometryBuffer triangles,
        MapScreenPoint first,
        MapScreenPoint second,
        MapScreenPoint third,
        MapScreenPoint fourth)
    {
        triangles.Add(first);
        triangles.Add(second);
        triangles.Add(third);
        triangles.Add(first);
        triangles.Add(third);
        triangles.Add(fourth);
    }

    private static void AddBevelJoin(
        NativeGeometryBuffer triangles,
        MapScreenPoint previous,
        MapScreenPoint join,
        MapScreenPoint next,
        double radius)
    {
        if (!TryGetPerpendicular(previous, join, radius, out MapScreenPoint first) ||
            !TryGetPerpendicular(join, next, radius, out MapScreenPoint second))
        {
            return;
        }
        triangles.Add(join);
        triangles.Add(new MapScreenPoint(join.X + first.X, join.Y + first.Y));
        triangles.Add(new MapScreenPoint(join.X + second.X, join.Y + second.Y));
        triangles.Add(join);
        triangles.Add(new MapScreenPoint(join.X - first.X, join.Y - first.Y));
        triangles.Add(new MapScreenPoint(join.X - second.X, join.Y - second.Y));
    }

    private static void AddMiterJoin(
        NativeGeometryBuffer triangles,
        MapScreenPoint previous,
        MapScreenPoint join,
        MapScreenPoint next,
        double radius,
        double miterLimit)
    {
        if (!TryGetPerpendicular(previous, join, radius, out MapScreenPoint first) ||
            !TryGetPerpendicular(join, next, radius, out MapScreenPoint second))
        {
            return;
        }
        AddMiterSide(
            triangles,
            previous,
            join,
            next,
            first,
            second,
            radius,
            miterLimit);
        AddMiterSide(
            triangles,
            previous,
            join,
            next,
            new MapScreenPoint(-first.X, -first.Y),
            new MapScreenPoint(-second.X, -second.Y),
            radius,
            miterLimit);
    }

    private static void AddMiterSide(
        NativeGeometryBuffer triangles,
        MapScreenPoint previous,
        MapScreenPoint join,
        MapScreenPoint next,
        MapScreenPoint firstOffset,
        MapScreenPoint secondOffset,
        double radius,
        double miterLimit)
    {
        MapScreenPoint first = new(
            join.X + firstOffset.X,
            join.Y + firstOffset.Y);
        MapScreenPoint second = new(
            join.X + secondOffset.X,
            join.Y + secondOffset.Y);
        if (!TryIntersectLines(
                new MapScreenPoint(
                    previous.X + firstOffset.X,
                    previous.Y + firstOffset.Y),
                first,
                second,
                new MapScreenPoint(
                    next.X + secondOffset.X,
                    next.Y + secondOffset.Y),
                out MapScreenPoint miter))
        {
            AddJoinTriangle(triangles, join, first, second);
            return;
        }
        double miterX = miter.X - join.X;
        double miterY = miter.Y - join.Y;
        double length = Math.Sqrt((miterX * miterX) + (miterY * miterY));
        if (!double.IsFinite(length) || length > radius * miterLimit)
        {
            AddJoinTriangle(triangles, join, first, second);
            return;
        }
        // The tip triangle alone leaves the center-to-bevel wedge uncovered.
        AddQuad(triangles, join, first, miter, second);
    }

    private static void AddJoinTriangle(
        NativeGeometryBuffer triangles,
        MapScreenPoint join,
        MapScreenPoint first,
        MapScreenPoint second)
    {
        triangles.Add(join);
        triangles.Add(first);
        triangles.Add(second);
    }

    private static bool TryIntersectLines(
        MapScreenPoint firstStart,
        MapScreenPoint firstEnd,
        MapScreenPoint secondStart,
        MapScreenPoint secondEnd,
        out MapScreenPoint intersection)
    {
        double firstX = firstEnd.X - firstStart.X;
        double firstY = firstEnd.Y - firstStart.Y;
        double secondX = secondEnd.X - secondStart.X;
        double secondY = secondEnd.Y - secondStart.Y;
        double denominator = (firstX * secondY) - (firstY * secondX);
        if (Math.Abs(denominator) <= 1e-7)
        {
            intersection = default;
            return false;
        }
        double deltaX = secondStart.X - firstStart.X;
        double deltaY = secondStart.Y - firstStart.Y;
        double amount = ((deltaX * secondY) - (deltaY * secondX)) /
            denominator;
        intersection = new MapScreenPoint(
            firstStart.X + (firstX * amount),
            firstStart.Y + (firstY * amount));
        return double.IsFinite(intersection.X) &&
            double.IsFinite(intersection.Y);
    }

    private static bool TryGetPerpendicular(
        MapScreenPoint start,
        MapScreenPoint end,
        double radius,
        out MapScreenPoint perpendicular)
    {
        double deltaX = end.X - start.X;
        double deltaY = end.Y - start.Y;
        double length = Math.Sqrt((deltaX * deltaX) + (deltaY * deltaY));
        if (!double.IsFinite(length) || length <= 1e-7)
        {
            perpendicular = default;
            return false;
        }
        perpendicular = new MapScreenPoint(
            (-deltaY / length) * radius,
            (deltaX / length) * radius);
        return true;
    }

    private static MapScreenPoint[] CreateVectorLineCircleOffsets()
    {
        const int segmentCount = 8;
        MapScreenPoint[] offsets = new MapScreenPoint[segmentCount];
        for (int index = 1; index <= segmentCount; index++)
        {
            double angle = index * Math.Tau / segmentCount;
            offsets[index - 1] = new MapScreenPoint(
                Math.Cos(angle),
                Math.Sin(angle));
        }
        return offsets;
    }

    private static void AddCircle(
        NativeGeometryBuffer triangles,
        MapScreenPoint center,
        double radius)
    {
        int segmentCount = MapGeometryOperations.GetRoundArcSegmentCount(Math.Tau, radius);
        MapScreenPoint previous = new(center.X + radius, center.Y);
        for (int index = 0; index < segmentCount; index++)
        {
            MapScreenPoint offset;
            if (segmentCount == s_vectorLineCircleOffsets.Length)
            {
                offset = s_vectorLineCircleOffsets[index];
            }
            else
            {
                (double sine, double cosine) = Math.SinCos((index + 1) * Math.Tau / segmentCount);
                offset = new MapScreenPoint(cosine, sine);
            }
            MapScreenPoint current = new(
                center.X + (offset.X * radius),
                center.Y + (offset.Y * radius));
            triangles.Add(center);
            triangles.Add(previous);
            triangles.Add(current);
            previous = current;
        }
    }

    private static bool RectangleIntersectsViewport(
        MapScreenPoint start,
        MapScreenPoint end,
        double padding,
        double viewportWidth,
        double viewportHeight,
        double viewportPadding) =>
        Math.Min(start.X, end.X) - padding <
            viewportWidth + viewportPadding &&
        Math.Min(start.Y, end.Y) - padding <
            viewportHeight + viewportPadding &&
        Math.Max(start.X, end.X) + padding > -viewportPadding &&
        Math.Max(start.Y, end.Y) + padding > -viewportPadding;

    private static bool PointNearViewport(
        MapScreenPoint point,
        double padding,
        double viewportWidth,
        double viewportHeight,
        double viewportPadding) =>
        point.X + padding > -viewportPadding &&
        point.Y + padding > -viewportPadding &&
        point.X - padding < viewportWidth + viewportPadding &&
        point.Y - padding < viewportHeight + viewportPadding;

    private static ulong GetFallbackZoomMask(RasterLayerState state)
    {
        ulong mask = 0;
        foreach (int zoom in state.FallbackTileZooms)
        {
            mask |= 1UL << zoom;
        }
        return mask;
    }

    private readonly record struct VectorLineBatchKey(
        int StyleLayerOrder,
        int PassOrder,
        Vector4 Color)
    {
        internal Vector4 DrawColor(VectorStyleState? paint) =>
            paint?.Resolve(StyleLayerOrder, false, Color) ?? Color;
    }

    private static int CompareVectorLineBatches(
        VectorLineBatchKey left,
        VectorLineBatchKey right)
    {
        int order = left.StyleLayerOrder.CompareTo(right.StyleLayerOrder);
        return order != 0 ? order : left.PassOrder.CompareTo(right.PassOrder);
    }

    private sealed record VectorLineCachedBatch(
        VectorLineBatchKey Key,
        GpuGeometryBuffer Buffer);

    private sealed class VectorLineFrameCache(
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
        VectorLineCachedBatch[] batches,
        HashSet<VectorTileInstanceKey> includedTiles,
        VectorLineRenderResult result,
        int vertexCount,
        long byteSize) : IDisposable
    {
        private long Generation { get; } = state.GroundGeneration;
        private int TileZoom { get; } = state.Scene!.TileZoom;

        private long SceneVersion { get; } = state.SceneVersion;

        private long VectorTileVersion { get; } = vectorTileVersion;

        internal double Longitude { get; } = longitude;
        internal double Heading { get; } = heading;
        internal long RuntimeId { get; } = layer.RuntimeId;

        internal double Latitude { get; } = latitude;

        internal VectorLineCachedBatch[] Batches { get; } = batches;

        internal IReadOnlySet<VectorTileInstanceKey> IncludedTiles { get; } =
            includedTiles;

        internal VectorLineRenderResult Result { get; } = result;

        internal int VertexCount { get; } = vertexCount;

        internal long ByteSize { get; } = byteSize;

        internal PendingGeometryCache<VectorLineBatchKey, VectorLineRenderResult> Pending { get; } = new();

        internal bool MatchesConfiguration(
            LayerRenderSnapshot currentLayer,
            RasterLayerState currentState,
            ulong currentFallbackMask,
            double currentZoom,
            double currentPitch,
            double currentViewportWidth,
            double currentViewportHeight) =>
            layer.RuntimeId == currentLayer.RuntimeId &&
            layer.Opacity == currentLayer.Opacity &&
            Generation == currentState.GroundGeneration &&
            TileZoom == currentState.Scene?.TileZoom &&
            fallbackMask == currentFallbackMask &&
            zoom == currentZoom &&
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
            foreach (VectorLineCachedBatch batch in Batches)
            {
                batch.Buffer.Dispose();
            }
        }
    }

    private struct VectorLineRenderResult
    {
        public VectorLineRenderResult()
        {
            MinimumFallbackOpacity = 1;
        }

        internal int CandidateLineCount;
        internal int DrawableLineCount;
        internal int TriangleCount;
        internal int EvaluationFailureCount;
        internal int DrawCallCount;
        internal int DashedLineCount;
        internal int DashTriangleCount;
        internal int OffsetLineCount;
        internal int GapLineCount;
        internal int GradientLineCount;
        internal int BlurredLineCount;
        internal int MiterLineCount;
        internal bool HasRoundGeometry;
        internal int FallbackInstanceCount;
        internal readonly int DrawnFallbackInstanceCount => FallbackInstanceCount - SuppressedFallbackInstanceCount;
        internal int FadedFallbackInstanceCount;
        internal int SuppressedFallbackInstanceCount;
        internal double MaximumFallbackZoomDifference;
        internal double MinimumFallbackOpacity;
        internal double MaximumFallbackOpacity;

        internal void Add(VectorLineRenderResult other)
        {
            CandidateLineCount += other.CandidateLineCount;
            DrawableLineCount += other.DrawableLineCount;
            TriangleCount += other.TriangleCount;
            EvaluationFailureCount += other.EvaluationFailureCount;
            DrawCallCount += other.DrawCallCount;
            DashedLineCount += other.DashedLineCount;
            DashTriangleCount += other.DashTriangleCount;
            OffsetLineCount += other.OffsetLineCount;
            GapLineCount += other.GapLineCount;
            GradientLineCount += other.GradientLineCount;
            BlurredLineCount += other.BlurredLineCount;
            MiterLineCount += other.MiterLineCount;
            HasRoundGeometry |= other.HasRoundGeometry;
        }

        internal void AddAdvancedStyle(VectorLineStyle style)
        {
            // Round fans are tessellated relative to the viewport axes.
            HasRoundGeometry |= style.Cap == VectorLineCap.Round || style.Join == VectorLineJoin.Round;
            OffsetLineCount += style.Offset != 0 ? 1 : 0;
            GapLineCount += style.GapWidth > 0 ? 1 : 0;
            GradientLineCount += !style.Gradient.IsDefaultOrEmpty ? 1 : 0;
            BlurredLineCount += style.Blur > 0 ? 1 : 0;
            MiterLineCount += style.Join == VectorLineJoin.Miter ? 1 : 0;
        }
    }

    private enum VectorGeometryKind
    {
        Line = 1,
        Polygon = 2,
    }
}
