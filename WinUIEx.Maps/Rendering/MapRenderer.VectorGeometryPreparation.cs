using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using WinUIEx.Maps.Rendering.Diagnostics;

namespace WinUIEx.Maps.Rendering;

internal sealed partial class MapRenderer
{
    private readonly ConcurrentQueue<CompletedVectorGeometryPreparation>
        _completedVectorGeometryPreparations = new();
    private readonly object _vectorGeometryPreparationSync = new();
    private VectorGeometryPreparationJob? _vectorGeometryPreparationJob;
    private VectorGeometryPreparationJob? _runningVectorGeometryPreparationJob;
    internal Action? VectorGeometryPreparationStartingForTest { get; set; }
    internal int CompletedVectorGeometryPreparations => _completedVectorGeometryPreparations.Count;

    internal int ActiveVectorGeometryPreparations
    {
        get
        {
            lock (_vectorGeometryPreparationSync)
                return _runningVectorGeometryPreparationJob is null ? 0 : 1;
        }
    }

    private bool DeferVectorGeometryRebuild(
        LayerRenderSnapshot layer,
        RasterLayerState state,
        ulong fallbackMask)
    {
        if (!CanEnumerateRasterScene(_displayZoom, state.Scene!.TileZoom) ||
            (state.VectorStyleAssets?.HasExtrusions != true && (fallbackMask != 0 ||
                _zoomAnimation.IsActive || _headingAnimation.IsActive || _pitchAnimation.IsActive)))
        {
            return false;
        }

        VectorGeometryPreparationKey key = new(
            layer.RuntimeId,
            layer.Style,
            layer.Opacity,
            state.Generation,
            state.SceneVersion,
            _vectorTileVersion,
            _deviceEpoch,
            _displayZoom,
            _displayHeading,
            _displayPitch,
            _viewportWidth,
            _viewportHeight,
            state.VectorStyleAssets?.HasExtrusions == true
                ? GetExtrusionMeshBounds(state.VectorStyleAssets, state.Scene.TileZoom) : default);
        lock (_vectorGeometryPreparationSync)
        {
            if (_vectorGeometryPreparationJob?.Key == key)
            {
                return true;
            }
            if (_runningVectorGeometryPreparationJob is { } running)
            {
                // The current renderer scene is the replaceable pending request.
                // Capture it only after obsolete work releases its input/device.
                if (running.Key.RuntimeId == key.RuntimeId &&
                    (running.Key with { SceneVersion = key.SceneVersion } != key ||
                     !CanReusePreparedPan(layer, state, running)))
                    running.Cancellation.Cancel();
                return true;
            }
            if (!_completedVectorGeometryPreparations.IsEmpty)
                return true;
        }

        if (!TryCaptureVectorGeometryPreparation(
                layer,
                state,
                key,
                out VectorGeometryPreparationInput input))
        {
            return true;
        }

        CancellationTokenSource cancellation = new();
        VectorGeometryPreparationJob job = new(key, cancellation, input.Longitude, input.Latitude, input.IncludedTiles);
        lock (_vectorGeometryPreparationSync)
        {
            _vectorGeometryPreparationJob = job;
            _runningVectorGeometryPreparationJob = job;
        }
        _ = Task.Run(
                () => BuildVectorGeometryFrame(input, cancellation.Token,
                    VectorGeometryPreparationStartingForTest))
            .ContinueWith(
                task =>
                {
                    bool stale;
                    lock (_vectorGeometryPreparationSync)
                    {
                        stale = Volatile.Read(ref _uploadDisposed) ||
                            cancellation.IsCancellationRequested ||
                            !ReferenceEquals(
                                _vectorGeometryPreparationJob,
                                job);
                        if (stale && ReferenceEquals(_vectorGeometryPreparationJob, job))
                            _vectorGeometryPreparationJob = null;
                        if (!stale)
                        {
                            _runningVectorGeometryPreparationJob = null;
                            _completedVectorGeometryPreparations.Enqueue(
                                new CompletedVectorGeometryPreparation(
                                    job,
                                    task));
                        }
                    }
                    if (stale)
                    {
                        if (task.Status == TaskStatus.RanToCompletion)
                        {
                            task.Result.Dispose();
                        }
                        else
                        {
                            _ = task.Exception;
                        }
                        lock (_vectorGeometryPreparationSync)
                        {
                            _runningVectorGeometryPreparationJob = null;
                            cancellation.Dispose();
                        }
                        if (!Volatile.Read(ref _uploadDisposed))
                            RequestRender();
                        return;
                    }
                    RequestRender();
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        return true;
    }

    private bool TryCaptureVectorGeometryPreparation(
        LayerRenderSnapshot layer,
        RasterLayerState state,
        VectorGeometryPreparationKey key,
        out VectorGeometryPreparationInput input)
    {
        List<VectorLinePreparationTile> lineTiles = [];
        List<VectorPolygonPreparationTile> polygonTiles = [];
        List<VectorExtrusionPreparationTile>? extrusionTiles =
            state.VectorStyleAssets?.HasExtrusions == true &&
            state.VectorStyleAssets.HasVisibleExtrusions(_displayZoom) && NeedsExtrusionFrame(layer, state) ? [] : null;
        HashSet<TileId>? capturedMeshes = extrusionTiles is null ? null : [];
        ExtrusionFrame? reusable = extrusionTiles is null ? null : GetReusableExtrusionFrame(layer, state);
        HashSet<VectorTileInstanceKey> includedTiles = [];
        MapScene scene = CreateCurrentRasterScene(state.Scene!.TileZoom);
        if (state.VectorStyleAssets?.HasExtrusions == true)
            scene = CreateExtrusionScene(scene);
        // Do not build any resolution arrays for a capture that will be rejected
        // because a later tile is still fading.
        if (layer.FadeDuration > TimeSpan.Zero)
        {
            foreach (var visible in scene.VisibleTiles)
            {
                if (_vectorTiles.TryGetValue(new(layer.RuntimeId, visible.Id), out var tile) &&
                    ComputeLayerTileOpacity(Stopwatch.GetElapsedTime(tile.ReadyTimestamp),
                        layer.FadeDuration, layer.Opacity) < layer.Opacity)
                {
                    input = null!;
                    return false;
                }
            }
        }
        // During a flat pan, prepare already resident edge tiles too. The scheduler
        // fetches this margin for labels; this does not request additional tiles.
        bool panCoverage = CanPrepareFlatPan(state);
        if (panCoverage)
            scene = MapCamera.CreateLabelCollisionScene(scene);
        foreach (VisibleTile visibleTile in scene.VisibleTiles)
        {
            RasterTileKey tileKey = new(layer.RuntimeId, visibleTile.Id);
            if (!_vectorTiles.TryGetValue(
                    tileKey,
                    out VectorTileCacheEntry? tile))
            {
                continue;
            }

            if (panCoverage && (!state.IncludesTile(tileKey.Id) ||
                Stopwatch.GetElapsedTime(tile.ReadyTimestamp) < layer.FadeDuration))
                continue;
            tile.MarkUsed();
            includedTiles.Add(new(tileKey, visibleTile.WorldX));
            lineTiles.Add(new(
                visibleTile,
                tile.GetLines(_displayZoom)));
            polygonTiles.Add(new(
                visibleTile,
                tile.GetPolygons(_displayZoom)));
            if (extrusionTiles is not null && key.ExtrusionBounds.Contains(visibleTile.WorldX, tileKey.Id.Y) &&
                capturedMeshes!.Add(tileKey.Id) &&
                (reusable is null || !reusable.Meshes.TryGetValue(tileKey.Id, out var mesh) ||
                 mesh.Identity != tile.ExtrusionIdentity))
            {
                extrusionTiles.Add(new(tileKey.Id, tile.ExtrusionIdentity, tile.ResolveExtrusions(_displayZoom)));
            }
        }

        IntPtr devicePointer = DevicePointer;
        if (devicePointer == IntPtr.Zero)
        {
            input = null!;
            return false;
        }
        Marshal.AddRef(devicePointer);
        input = new VectorGeometryPreparationInput(
            key,
            layer,
            devicePointer,
            _displayLongitude,
            _displayLatitude,
            _displayZoom,
            _displayHeading,
            _displayPitch,
            _viewportWidth,
            _viewportHeight,
            state.VectorStyleAssets?.ResolveBackgrounds(_displayZoom) ??
                new VectorBackgroundResolution([], 0),
            lineTiles.ToArray(),
            polygonTiles.ToArray(),
            includedTiles,
            extrusionTiles?.ToArray());
        return true;
    }

    private void ApplyCompletedVectorGeometryPreparation(
        LayerRenderSnapshot layer,
        RasterLayerState state)
    {
        if (_drawingExtrusions)
            return;
        if (_completedVectorGeometryPreparations.TryPeek(out var next) &&
            next.Job.Key.RuntimeId != layer.RuntimeId)
        {
            foreach (LayerRenderSnapshot candidate in _layerRenderPlan)
            {
                if (candidate.RuntimeId == next.Job.Key.RuntimeId &&
                    candidate.IsVisible && candidate.Opacity > 0 &&
                    _displayZoom >= candidate.MinZoom && _displayZoom < candidate.MaxZoom &&
                    _rasterLayers.ContainsKey(candidate.RuntimeId))
                {
                    return;
                }
            }
        }
        while (_completedVectorGeometryPreparations.TryDequeue(
            out CompletedVectorGeometryPreparation? completed))
        {
            if (completed is null)
            {
                continue;
            }
            completed.Job.Cancellation.Dispose();
            if (completed.Task.Status != TaskStatus.RanToCompletion)
            {
                if (state.VectorStyleAssets?.HasExtrusions == true && completed.Task.Exception is { } failure)
                    MapControlEventSource.Log.VectorExtrusionPreparationFailed(failure.GetBaseException().GetType().Name);
                _ = completed.Task.Exception;
                lock (_vectorGeometryPreparationSync)
                {
                    if (ReferenceEquals(
                            _vectorGeometryPreparationJob,
                            completed.Job))
                    {
                        _vectorGeometryPreparationJob = null;
                    }
                }
                continue;
            }

            PreparedVectorGeometryFrame prepared = completed.Task.Result;
            bool currentJob;
            lock (_vectorGeometryPreparationSync)
            {
                currentJob = ReferenceEquals(
                    _vectorGeometryPreparationJob,
                    completed.Job);
                if (currentJob)
                {
                    _vectorGeometryPreparationJob = null;
                }
            }
            if (currentJob && prepared.Key.RuntimeId == layer.RuntimeId &&
                prepared.Key.Generation == state.Generation && prepared.Key.DeviceEpoch == _deviceEpoch &&
                prepared.TileSize == layer.TileSize &&
                state.VectorStyleAssets?.HasExtrusions == true &&
                state.VectorStyleAssets.CanReuseExtrusions(prepared.Zoom, _displayZoom))
            {
                AcceptExtrusionFrame(layer, state, prepared);
            }
            if (!currentJob ||
                !prepared.Key.MatchesConfiguration(
                    layer,
                    state,
                    _vectorTileVersion,
                    _deviceEpoch,
                    _displayZoom,
                    _displayHeading,
                    _displayPitch,
                    _viewportWidth,
                    _viewportHeight) ||
                (prepared.Key.SceneVersion != state.SceneVersion && !CanReusePreparedPan(layer, state, completed.Job)))
            {
                prepared.ReportCompletion(accepted: false);
                prepared.Dispose();
                continue;
            }

            VectorLineCachedBatch[]? lineBatches =
                prepared.TakeLineBatches();
            VectorPolygonCachedBatch[]? polygonBatches =
                prepared.TakePolygonBatches();
            try
            {
                VectorLineFrameCache lineCache = new(
                    layer,
                    state,
                    prepared.Key.VectorTileVersion,
                    0,
                    prepared.Longitude,
                    prepared.Latitude,
                    prepared.Zoom,
                    prepared.Heading,
                    prepared.Pitch,
                    prepared.ViewportWidth,
                    prepared.ViewportHeight,
                    lineBatches,
                    prepared.IncludedTiles,
                    prepared.LineResult,
                    prepared.LineVertexCount,
                    lineBatches.Sum(batch => batch.Buffer.ByteSize));
                VectorPolygonFrameCache? polygonCache =
                    prepared.PolygonResult.HasPatternPolygons
                        ? null
                        : new(
                            layer,
                            state,
                            prepared.Key.VectorTileVersion,
                            0,
                            prepared.Longitude,
                            prepared.Latitude,
                            prepared.Zoom,
                            prepared.Heading,
                            prepared.Pitch,
                            prepared.ViewportWidth,
                            prepared.ViewportHeight,
                            polygonBatches,
                            prepared.IncludedTiles,
                            prepared.PolygonResult,
                            prepared.PolygonVertexCount,
                            polygonBatches.Sum(batch =>
                                batch.Buffer.ByteSize));
                _vectorLineFrameCache?.Dispose();
                _vectorPolygonFrameCache?.Dispose();
                _vectorLineFrameCache = lineCache;
                _vectorPolygonFrameCache = polygonCache;
                lineBatches = null;
                if (polygonCache is not null)
                {
                    polygonBatches = null;
                }
                prepared.ReportCompletion(accepted: true);
            }
            finally
            {
                if (lineBatches is not null)
                {
                    foreach (VectorLineCachedBatch batch in lineBatches)
                    {
                        batch.Buffer.Dispose();
                    }
                }
                if (polygonBatches is not null)
                {
                    foreach (VectorPolygonCachedBatch batch in polygonBatches)
                    {
                        batch.Buffer.Dispose();
                    }
                }
                prepared.Dispose();
            }
        }
    }

    private bool CanPrepareFlatPan(RasterLayerState state) =>
        state.RenderKind == LayerRenderKind.VectorPoints && _displayPitch == 0 &&
        state.VectorStyleAssets?.HasExtrusions != true && state.FallbackTileZooms.Count == 0;

    private bool CanReusePreparedPan(
        LayerRenderSnapshot layer, RasterLayerState state, VectorGeometryPreparationJob job)
    {
        // A scene publication can race the worker even though the new viewport
        // still fits the prepared geometry. Only the scene version may differ.
        if (!CanPrepareFlatPan(state) || state.Scene is not { } scene ||
            (job.Longitude == _displayLongitude && job.Latitude == _displayLatitude) ||
            !CanEnumerateRasterScene(_displayZoom, scene.TileZoom) ||
            !TryGetVectorPanOffset(job.Longitude, job.Latitude,
                _displayLongitude, _displayLatitude, _displayZoom, _displayHeading,
                _viewportWidth, _viewportHeight, out double x, out double y) ||
            Math.Max(Math.Abs(x), Math.Abs(y)) > VectorGeometryCachePanLimit)
            return false;

        var visible = CreateCurrentRasterScene(scene.TileZoom).VisibleTiles;
        foreach (var tile in visible)
        {
            if (!state.IncludesTile(tile.Id) ||
                !job.IncludedTiles.Contains(new(new(layer.RuntimeId, tile.Id), tile.WorldX)))
                return false;
        }
        return visible.Count != 0;
    }

    private void CancelVectorGeometryPreparation()
    {
        List<CompletedVectorGeometryPreparation> completedJobs = [];
        lock (_vectorGeometryPreparationSync)
        {
            _runningVectorGeometryPreparationJob?.Cancellation.Cancel();
            _vectorGeometryPreparationJob = null;
            while (_completedVectorGeometryPreparations.TryDequeue(
                out CompletedVectorGeometryPreparation? completed))
            {
                if (completed is not null)
                {
                    completedJobs.Add(completed);
                }
            }
        }
        foreach (CompletedVectorGeometryPreparation completed in completedJobs)
        {
            completed.Job.Cancellation.Dispose();
            if (completed.Task.Status == TaskStatus.RanToCompletion)
            {
                completed.Task.Result.Dispose();
            }
            else
            {
                _ = completed.Task.Exception;
            }
        }
    }

    private static PreparedVectorGeometryFrame BuildVectorGeometryFrame(
        VectorGeometryPreparationInput input,
        CancellationToken cancellationToken,
        Action? starting = null)
    {
        bool tracePreparation = MapControlEventSource.Log.IsEnabled(
            System.Diagnostics.Tracing.EventLevel.Informational,
            MapControlEventSource.Keywords.Tiles | MapControlEventSource.Keywords.VectorTiles);
        long preparationStart = tracePreparation ? Stopwatch.GetTimestamp() : 0;
        PreparedVectorGeometryFrame? prepared = null;
        try
        {
            starting?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            prepared = new(input) { TraceTiming = tracePreparation };
            if (input.ExtrusionTiles is not null)
            {
                prepared.ExtrusionMeshes = BuildExtrusionMeshes(input, cancellationToken);
            }
            VectorPolygonPreparationTile[] polygonTiles = input.PolygonTiles;
            foreach (VectorPolygonPreparationTile tile in polygonTiles)
            {
                foreach (VectorTileStyledPolygon polygon in tile.Resolution.Polygons)
                {
                    if (polygon.Style.HasPattern)
                    {
                        prepared.PolygonResult.HasPatternPolygons = true;
                        break;
                    }
                }
                if (prepared.PolygonResult.HasPatternPolygons)
                    break;
            }
            if (prepared.PolygonResult.HasPatternPolygons)
                polygonTiles = [];
            prepared.PolygonResult.CandidatePolygonCount +=
                input.Backgrounds.Backgrounds.Length;
            prepared.PolygonResult.EvaluationFailureCount +=
                input.Backgrounds.EvaluationFailureCount;
            if (!prepared.PolygonResult.HasPatternPolygons)
                AppendVectorBackgrounds(
                input.Backgrounds,
                input.Layer.Opacity,
                input.ViewportWidth,
                input.ViewportHeight,
                VectorBackgroundCachePadding,
                prepared);
            foreach (VectorPolygonPreparationTile tile in polygonTiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                prepared.PolygonResult.CandidatePolygonCount +=
                    tile.Resolution.Polygons.Length;
                prepared.PolygonResult.EvaluationFailureCount +=
                    tile.Resolution.EvaluationFailureCount;
                foreach (VectorTileStyledPolygon polygon in
                    tile.Resolution.Polygons)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (polygon.Style.HasPattern)
                    {
                        prepared.PolygonResult.HasPatternPolygons = true;
                        continue;
                    }
                    VectorPolygonBatchKey key = new(
                        polygon.StyleLayerOrder,
                        VectorPolygonBatchKind.Fill,
                        polygon.Style.Color * (float)input.Layer.Opacity);
                    NativeGeometryBuffer buffer =
                        prepared.GetPolygonBuffer(key);
                    int triangleCount =
                        AppendProjectedVectorPolygonTriangles(
                            polygon.FillTriangles,
                            tile.Tile,
                            input.ViewportWidth,
                            input.ViewportHeight,
                            input.Heading,
                            input.Pitch,
                            VectorGeometryCachePadding,
                            polygon.Style.TranslateX,
                            polygon.Style.TranslateY,
                            polygon.Style.TranslateAnchor,
                            buffer);
                    if (triangleCount != 0)
                    {
                        prepared.PolygonResult.DrawablePolygonCount++;
                        prepared.PolygonResult.TriangleCount += triangleCount;
                    }
                    if (polygon.Style.Antialias &&
                        polygon.Style.OutlineColor is Vector4 outlineColor &&
                        outlineColor.W > 0)
                    {
                        VectorPolygonBatchKey outlineKey = new(
                            polygon.StyleLayerOrder,
                            VectorPolygonBatchKind.Outline,
                            outlineColor * (float)input.Layer.Opacity);
                        NativeGeometryBuffer outlineBuffer =
                            prepared.GetPolygonBuffer(outlineKey);
                        VectorLineStyle outlineStyle = new(
                            outlineKey.Color,
                            1,
                            VectorLineCap.Butt,
                            VectorLineJoin.Miter);
                        foreach (VectorTileRing ring in polygon.Rings)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            MapScreenPoint[] projected =
                                MapScreenPointPool.Rent(ring.Points.Length);
                            try
                            {
                                for (int index = 0;
                                    index < ring.Points.Length;
                                    index++)
                                {
                                    projected[index] = ProjectVectorPoint(
                                        ring.Points[index],
                                        tile.Tile,
                                        input.ViewportWidth,
                                        input.ViewportHeight,
                                        input.Heading,
                                        input.Pitch,
                                        polygon.Style.TranslateX,
                                        polygon.Style.TranslateY,
                                        polygon.Style.TranslateAnchor);
                                }
                                prepared.PolygonResult.OutlineTriangleCount +=
                                    AppendVectorLineTriangles(
                                        projected.AsSpan(
                                            0,
                                            ring.Points.Length),
                                        outlineStyle,
                                        input.ViewportWidth,
                                        input.ViewportHeight,
                                        VectorGeometryCachePadding,
                                        outlineBuffer);
                            }
                            finally
                            {
                                MapScreenPointPool.Return(projected);
                            }
                        }
                    }
                }
            }

            foreach (VectorLinePreparationTile tile in input.LineTiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                prepared.LineResult.CandidateLineCount +=
                    tile.Resolution.Lines.Length;
                prepared.LineResult.EvaluationFailureCount +=
                    tile.Resolution.EvaluationFailureCount;
                foreach (VectorTileStyledLine line in tile.Resolution.Lines)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    VectorLineStyle style =
                        PrepareVectorLineForRasterization(line.Style);
                    int triangleCount = AppendVectorTileLineTriangles(
                        line, style, tile.Tile, input.ViewportWidth, input.ViewportHeight,
                        input.Heading, input.Pitch, input.Layer.Opacity,
                        prepared.LineBatches, prepared.LineBatchOrder);
                    if (triangleCount != 0)
                    {
                        prepared.LineResult.DrawableLineCount++;
                        prepared.LineResult.TriangleCount += triangleCount;
                        if (!line.Style.DashArray.IsDefaultOrEmpty)
                        {
                            prepared.LineResult.DashedLineCount++;
                            prepared.LineResult.DashTriangleCount +=
                                triangleCount;
                        }
                        prepared.LineResult.AddAdvancedStyle(line.Style);
                    }
                }
            }

            prepared.Complete();
            if (tracePreparation)
                prepared.PreparationMilliseconds =
                    Stopwatch.GetElapsedTime(preparationStart).TotalMilliseconds;
            cancellationToken.ThrowIfCancellationRequested();
            long uploadStart = tracePreparation ? Stopwatch.GetTimestamp() : 0;
            prepared.PromoteToGpu(
                input.DevicePointer,
                cancellationToken);
            if (tracePreparation)
                prepared.UploadMilliseconds =
                    Stopwatch.GetElapsedTime(uploadStart).TotalMilliseconds;
            return prepared;
        }
        catch
        {
            prepared?.Dispose();
            throw;
        }
        finally
        {
            Marshal.Release(input.DevicePointer);
        }
    }

    private static void AppendVectorBackgrounds(
        VectorBackgroundResolution resolution,
        double layerOpacity,
        double viewportWidth,
        double viewportHeight,
        double viewportPadding,
        PreparedVectorGeometryFrame prepared)
    {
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
            NativeGeometryBuffer buffer =
                prepared.GetPolygonBuffer(key);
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
            prepared.PolygonResult.DrawablePolygonCount++;
            prepared.PolygonResult.TriangleCount += 2;
        }
    }

    private sealed record VectorGeometryPreparationInput(
        VectorGeometryPreparationKey Key,
        LayerRenderSnapshot Layer,
        IntPtr DevicePointer,
        double Longitude,
        double Latitude,
        double Zoom,
        double Heading,
        double Pitch,
        double ViewportWidth,
        double ViewportHeight,
        VectorBackgroundResolution Backgrounds,
        VectorLinePreparationTile[] LineTiles,
        VectorPolygonPreparationTile[] PolygonTiles,
        HashSet<VectorTileInstanceKey> IncludedTiles,
        VectorExtrusionPreparationTile[]? ExtrusionTiles = null);

    private readonly record struct VectorExtrusionPreparationTile(
        TileId Id, object Identity, VectorExtrusionResolution Resolution);

    private readonly record struct VectorLinePreparationTile(
        VisibleTile Tile,
        VectorLineResolution Resolution);

    private readonly record struct VectorPolygonPreparationTile(
        VisibleTile Tile,
        VectorPolygonResolution Resolution);

    private readonly record struct VectorGeometryPreparationKey(
        long RuntimeId,
        int Style,
        double Opacity,
        long Generation,
        long SceneVersion,
        long VectorTileVersion,
        int DeviceEpoch,
        double Zoom,
        double Heading,
        double Pitch,
        double ViewportWidth,
        double ViewportHeight,
        MapCamera.TileBounds ExtrusionBounds = default)
    {
        internal bool MatchesConfiguration(
            LayerRenderSnapshot layer,
            RasterLayerState state,
            long vectorTileVersion,
            int deviceEpoch,
            double zoom,
            double heading,
            double pitch,
            double viewportWidth,
            double viewportHeight) =>
            RuntimeId == layer.RuntimeId &&
            Style == layer.Style &&
            Opacity == layer.Opacity &&
            Generation == state.Generation &&
            VectorTileVersion == vectorTileVersion &&
            DeviceEpoch == deviceEpoch &&
            Zoom == zoom &&
            Heading == heading &&
            Pitch == pitch &&
            ViewportWidth == viewportWidth &&
            ViewportHeight == viewportHeight;
    }

    private sealed record VectorGeometryPreparationJob(
        VectorGeometryPreparationKey Key,
        CancellationTokenSource Cancellation,
        double Longitude,
        double Latitude,
        IReadOnlySet<VectorTileInstanceKey> IncludedTiles);

    private sealed record CompletedVectorGeometryPreparation(
        VectorGeometryPreparationJob Job,
        Task<PreparedVectorGeometryFrame> Task);

    private sealed class PreparedVectorGeometryFrame : IDisposable
    {
        internal PreparedVectorGeometryFrame(
            VectorGeometryPreparationInput input)
        {
            Key = input.Key;
            TileSize = input.Layer.TileSize;
            Longitude = input.Longitude;
            Latitude = input.Latitude;
            Zoom = input.Zoom;
            Heading = input.Heading;
            Pitch = input.Pitch;
            ViewportWidth = input.ViewportWidth;
            ViewportHeight = input.ViewportHeight;
            IncludedTiles = input.IncludedTiles;
        }

        internal VectorGeometryPreparationKey Key { get; }

        internal double Longitude { get; }

        internal double Latitude { get; }

        internal double Zoom { get; }

        internal double Heading { get; }

        internal double Pitch { get; }

        internal double ViewportWidth { get; }

        internal double ViewportHeight { get; }

        internal HashSet<VectorTileInstanceKey> IncludedTiles { get; }

        internal Dictionary<VectorLineBatchKey, NativeGeometryBuffer>
            LineBatches { get; } = [];

        internal List<VectorLineBatchKey> LineBatchOrder { get; } = [];

        internal Dictionary<VectorPolygonBatchKey, NativeGeometryBuffer>
            PolygonBatches { get; } = [];

        internal List<VectorPolygonBatchKey> PolygonBatchOrder { get; } = [];

        internal VectorLineRenderResult LineResult;

        internal VectorPolygonRenderResult PolygonResult;
        internal int TileSize { get; }
        internal Dictionary<TileId, ExtrusionTileMesh>? ExtrusionMeshes;

        internal int LineVertexCount { get; private set; }

        internal int PolygonVertexCount { get; private set; }

        internal double PreparationMilliseconds { get; set; }

        internal double UploadMilliseconds { get; set; }

        internal bool TraceTiming { get; init; }

        internal void ReportCompletion(bool accepted)
        {
            if (TraceTiming)
                MapControlEventSource.Log.VectorGeometryPreparationSummary(
                    Key.Style,
                    accepted ? 1 : 0,
                    LineVertexCount,
                    PolygonVertexCount,
                    PreparationMilliseconds,
                    UploadMilliseconds);
        }

        private VectorLineCachedBatch[]? CachedLineBatches { get; set; }

        private VectorPolygonCachedBatch[]? CachedPolygonBatches { get; set; }

        internal NativeGeometryBuffer GetLineBuffer(VectorLineBatchKey key)
        {
            if (!LineBatches.TryGetValue(
                    key,
                    out NativeGeometryBuffer? buffer))
            {
                buffer = new NativeGeometryBuffer();
                LineBatches.Add(key, buffer);
                LineBatchOrder.Add(key);
            }
            return buffer;
        }

        internal NativeGeometryBuffer GetPolygonBuffer(
            VectorPolygonBatchKey key)
        {
            if (!PolygonBatches.TryGetValue(
                    key,
                    out NativeGeometryBuffer? buffer))
            {
                buffer = new NativeGeometryBuffer();
                PolygonBatches.Add(key, buffer);
                PolygonBatchOrder.Add(key);
            }
            return buffer;
        }

        internal void Complete()
        {
            LineBatchOrder.Sort(CompareVectorLineBatches);
            PolygonBatchOrder.Sort(CompareVectorPolygonBatches);
            LineVertexCount =
                LineBatches.Values.Sum(buffer => buffer.Count);
            PolygonVertexCount =
                PolygonBatches.Values.Sum(buffer => buffer.Count);
            LineResult.DrawCallCount =
                LineBatches.Values.Sum(buffer => buffer.Chunks.Count);
            PolygonResult.DrawCallCount =
                PolygonBatches.Values.Sum(buffer => buffer.Chunks.Count);
        }

        internal void PromoteToGpu(
            IntPtr devicePointer,
            CancellationToken cancellationToken)
        {
            VectorLineCachedBatch[]? lineBatches = null;
            VectorPolygonCachedBatch[]? polygonBatches = null;
            try
            {
                lineBatches = CreateVectorLineCachedBatches(
                    devicePointer,
                    LineBatchOrder,
                    LineBatches,
                    cancellationToken);
                polygonBatches = CreateVectorPolygonCachedBatches(
                    devicePointer,
                    PolygonBatchOrder,
                    PolygonBatches,
                    cancellationToken);
                CachedLineBatches = lineBatches;
                CachedPolygonBatches = polygonBatches;
                lineBatches = null;
                polygonBatches = null;
            }
            finally
            {
                if (lineBatches is not null)
                {
                    foreach (VectorLineCachedBatch batch in lineBatches)
                    {
                        batch.Buffer.Dispose();
                    }
                }
                if (polygonBatches is not null)
                {
                    foreach (VectorPolygonCachedBatch batch in polygonBatches)
                    {
                        batch.Buffer.Dispose();
                    }
                }
                DisposeCpuBuffers();
            }
        }

        internal VectorLineCachedBatch[] TakeLineBatches()
        {
            VectorLineCachedBatch[] result =
                CachedLineBatches ??
                throw new InvalidOperationException(
                    "Prepared line geometry has not been uploaded.");
            CachedLineBatches = null;
            return result;
        }

        internal VectorPolygonCachedBatch[] TakePolygonBatches()
        {
            VectorPolygonCachedBatch[] result =
                CachedPolygonBatches ??
                throw new InvalidOperationException(
                    "Prepared polygon geometry has not been uploaded.");
            CachedPolygonBatches = null;
            return result;
        }

        public void Dispose()
        {
            if (ExtrusionMeshes is not null)
            {
                foreach (var mesh in ExtrusionMeshes.Values)
                    mesh.Dispose();
                ExtrusionMeshes = null;
            }
            DisposeCpuBuffers();
            if (CachedLineBatches is not null)
            {
                foreach (VectorLineCachedBatch batch in CachedLineBatches)
                {
                    batch.Buffer.Dispose();
                }
                CachedLineBatches = null;
            }
            if (CachedPolygonBatches is not null)
            {
                foreach (VectorPolygonCachedBatch batch in CachedPolygonBatches)
                {
                    batch.Buffer.Dispose();
                }
                CachedPolygonBatches = null;
            }
        }

        private void DisposeCpuBuffers()
        {
            foreach (NativeGeometryBuffer buffer in LineBatches.Values)
            {
                buffer.Dispose();
            }
            foreach (NativeGeometryBuffer buffer in PolygonBatches.Values)
            {
                buffer.Dispose();
            }
            LineBatches.Clear();
            PolygonBatches.Clear();
        }
    }
}
