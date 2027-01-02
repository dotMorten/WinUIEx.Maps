using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using WinUIEx.Maps.Rendering.Diagnostics;
using static WinUIEx.Maps.Rendering.DirectXInterop;

namespace WinUIEx.Maps.Rendering;

/// <summary>
/// Coordinates camera publication, scene generation, layer ordering, frame rendering, and
/// the renderer-wide GPU upload worker.
/// </summary>
/// <remarks>
/// <para>
/// UI-thread callers publish camera targets and immutable layer snapshots without directly
/// touching render-thread state. Camera fields are copied under <c>_cameraSync</c> and tagged
/// with a monotonically increasing version; the render thread consumes only the newest
/// version, advances the applicable camera animation, and publishes the displayed camera
/// back for hit testing and anchored zoom calculations.
/// </para>
/// <para>
/// Each rendered frame builds a <see cref="MapScene"/>, raises <see cref="SceneChanged"/> for
/// the control to forward to <see cref="RasterTileManager"/> when required tiles change,
/// commits completed raster and icon uploads, and walks the published
/// <see cref="LayerRenderSnapshot"/> plan in order. Raster layers therefore remain behind or
/// between icon layers exactly as arranged by the UI-thread publication.
/// </para>
/// <para>
/// A separate MTA upload thread services decoded raster pixels, icon pixels, and deferred
/// native texture disposal. It creates device resources using a temporarily retained device
/// pointer, then transfers successful completions to the render thread. Generation,
/// reservation, version, and device-epoch checks in the specialized partial definitions
/// prevent stale CPU work or resources from an old device from entering the active frame.
/// </para>
/// <para>
/// Vector line and polygon frame geometry is prepared by one latest-scene background job.
/// The job consumes immutable style resolutions, projects and expands vertices, and creates
/// immutable D3D buffers through a retained device reference. The render thread only
/// validates and swaps the completed buffers, while superseded work is canceled and
/// disposed without entering the active frame.
/// </para>
/// </remarks>
internal sealed partial class MapRenderer : DirectXRenderer
{
    private readonly object _cameraSync = new();
    private readonly PanAnimation _panAnimation = new();
    private readonly ZoomAnimation _zoomAnimation = new();
    private readonly HeadingAnimation _headingAnimation = new();
    private readonly PitchAnimation _pitchAnimation = new();
    private readonly CameraAnimation _cameraAnimation = new();
    private readonly AutoResetEvent _uploadRequested = new(false);
    private readonly AutoResetEvent _uploadEnteredRenderLock = new(false);
    private int _uploadRenderLockWaiters;
    private readonly ManualResetEvent _uploadShutdown = new(false);
    private readonly ManualResetEvent _uploadThreadStopped = new(false);
    private Thread? _uploadThread;
    private int _uploadPassActive;
    private bool _hasActiveFrameFade;
    private MapScene? _scene;
    private readonly Dictionary<int, MapScene> _frameSourceScenes = [];
    private double _displayLongitude;
    private double _displayLatitude;
    private double _displayZoom;
    private double _displayHeading;
    private double _displayPitch;
    private double _targetLongitude;
    private double _targetLatitude;
    private double _targetZoom;
    private double _targetHeading;
    private double _targetPitch;
    private MapAnimationKind _targetAnimationKind;
    private double _targetViewportWidth;
    private double _targetViewportHeight;
    private int _targetMaximumTileZoom = MapCamera.MaximumTileZoom;
    private double _textScaleFactor = 1;
    private NavigationAnchor _targetZoomAnchor;
    private double _targetZoomAnchorHorizontalOffset;
    private double _targetZoomAnchorVerticalOffset;
    private bool _targetHasZoomAnchor;
    private bool _targetUsesProgrammaticAnimation;
    private bool _targetIsImmediate;
    private KeyboardNavigationState _keyboardNavigation;
    private long _lastKeyboardNavigationTimestamp;
    private double _publishedLongitude;
    private double _publishedLatitude;
    private double _publishedZoom;
    private double _publishedHeading;
    private double _publishedPitch;
    private double _publishedViewportWidth;
    private double _publishedViewportHeight;
    private bool _hasPublishedCamera;
    private ZoomAnchor? _activeZoomAnchor;
    private double _viewportWidth;
    private double _viewportHeight;
    private int _maximumTileZoom = MapCamera.MaximumTileZoom;
    private long _cameraVersion;
    private long _consumedCameraVersion;
    private long _lastCameraTargetEventTimestamp;
    private int _deviceEpoch;
    private bool _cameraInitialized;
    private bool _uploadDisposed;
    private HashSet<TileId> _lastRequiredTiles = [];
    private LayerRenderSnapshot[] _layerRenderPlan = [];
    private long _layerRenderPlanVersion;
    private bool[] _visibleMapElementLayers = [];
    private bool _traceGeometryUploads;
    private int _geometryUploadCount;
    private int _geometryDiscardCount;
    private long _geometryUploadBytes;
    private long _geometryUploadTicks;
    private Vector4? _opaqueVectorCanvas;

    public event Action<MapScene>? SceneChanged;

    internal event Action<MapScene>? DisplayedCameraChanged;

    internal event Action<MapAccessibilitySnapshot>? AccessibilitySnapshotChanged;

    internal event Action<Vector4?>? OpaqueVectorCanvasChanged;

    internal bool TryUpdateVectorStyle(long runtimeId, VectorStyleState? paint)
    {
        lock (RenderLock)
        {
            int index = Array.FindIndex(_layerRenderPlan, layer => layer.RuntimeId == runtimeId);
            if (index < 0)
                return false;
            // Keep geometry and in-flight requests. The symbol cache key includes the updated layer.
            var plan = (LayerRenderSnapshot[])_layerRenderPlan.Clone();
            plan[index] = plan[index] with { StyleState = paint };
            _layerRenderPlan = plan;
        }
        RequestRender();
        return true;
    }

    /// <summary>
    /// Publishes the ordered layer-snapshot plan consumed by the render thread.
    /// </summary>
    public void SetLayerRenderPlan(LayerRenderSnapshot[] plan)
    {
        int layerCount = plan.Length == 0 ? 0 : plan.Max(layer => layer.LayerIndex) + 1;
        bool[] visibleMapElementLayers = new bool[layerCount];
        foreach (LayerRenderSnapshot layer in plan)
        {
            if (layer.Kind == LayerRenderKind.MapElements &&
                layer.IsVisible &&
                layer.Opacity > 0)
            {
                visibleMapElementLayers[layer.LayerIndex] = true;
            }
        }
        lock (RenderLock)
        {
            CancelVectorGeometryPreparation();
            _vectorLineFrameCache?.Pending.Dispose();
            _vectorPolygonFrameCache?.Pending.Dispose();
            ClearVectorSymbolFrameCaches();
            if (!plan.Select(layer => (layer.RuntimeId, layer.MinZoom, layer.MaxZoom))
                .SequenceEqual(_layerRenderPlan.Select(layer => (layer.RuntimeId, layer.MinZoom, layer.MaxZoom))))
                _lastRequiredTiles.Clear();
            _layerRenderPlan = plan;
            _layerRenderPlanVersion++;
            foreach (long id in _meshFrames.Keys.ToArray())
                if (!plan.Any(layer => layer.RuntimeId == id && layer.IsVisible && layer.Opacity > 0))
                    RemoveMeshes(id);
            foreach (long id in _splatFrames.Keys.ToArray())
                if (!plan.Any(layer => layer.RuntimeId == id && layer.IsVisible && layer.Opacity > 0))
                    _splatFrames.Remove(id);
            UpdatePickFrames();
            if (!plan.Any(layer => layer.Kind == LayerRenderKind.Ogc3DTiles))
                ReleaseSplatResources();
        }
        Volatile.Write(ref _visibleMapElementLayers, visibleMapElementLayers);
        RequestRender();
    }

    internal override void Resume()
    {
        StartUploadThread();
        base.Resume();
    }

    internal override void Suspend()
    {
        base.Suspend();
        // No frame can accept a worker result while suspended. Keep the displayed caches for reload.
        CancelVectorGeometryPreparation();
    }

    internal void ReleaseDormantResources()
    {
        SuspendBackgroundWork();
        ReleaseResourcesAndDetachPanel();
        ReleaseVectorSymbolWorkingMemory();
        lock (_iconSync)
        {
            _iconPixels.Clear();
            _vectorSpriteOwnership.Clear();
        }
        while (_iconPixelUploads.TryDequeue(out _))
        {
        }
        lock (_mapElementsSync)
        {
            _mapIcons.Rebuild([]);
            _mapGeometries = [];
        }
    }

    internal void SuspendBackgroundWork() => StopUploadThread();

    /// <summary>
    /// Publishes a new camera and viewport target for versioned consumption by the render
    /// thread.
    /// </summary>
    public void SetCameraTarget(
        double longitude,
        double latitude,
        double targetZoom,
        double viewportWidth,
        double viewportHeight,
        double targetHeading = 0,
        double targetPitch = 0,
        MapAnimationKind animation = MapAnimationKind.Default,
        bool useProgrammaticAnimation = false)
    {
        bool headingChanged;
        bool pitchChanged;
        double normalizedHeading = MapCamera.NormalizeHeading(targetHeading);
        double normalizedPitch = MapCamera.NormalizePitch(targetPitch);
        lock (_cameraSync)
        {
            headingChanged = _targetHeading != normalizedHeading;
            pitchChanged = _targetPitch != normalizedPitch;
            _targetLongitude = longitude;
            _targetLatitude = latitude;
            _targetZoom = targetZoom;
            _targetHeading = normalizedHeading;
            _targetPitch = normalizedPitch;
            _targetAnimationKind = animation;
            _targetViewportWidth = viewportWidth;
            _targetViewportHeight = viewportHeight;
            _targetHasZoomAnchor = false;
            _targetUsesProgrammaticAnimation = useProgrammaticAnimation;
            _targetIsImmediate = false;
            _cameraVersion++;
        }
        if (ShouldTraceCameraTarget())
        {
            MapControlEventSource.Log.CameraTargetChanged(
                longitude,
                latitude,
                targetZoom,
                viewportWidth,
                viewportHeight,
                false);
        }
        if (headingChanged)
        {
            MapControlEventSource.Log.CameraHeadingTargetChanged(
                normalizedHeading,
                false);
        }
        if (pitchChanged)
        {
            MapControlEventSource.Log.CameraPitchTargetChanged(
                normalizedPitch,
                false);
        }
        RequestRender();
    }

    /// <summary>
    /// Publishes a zoom target that keeps the geographic point beneath a viewport offset
    /// stationary throughout the animation.
    /// </summary>
    /// <returns>The camera center required at the target zoom.</returns>
    public MapCenter SetZoomTarget(
        double targetZoom,
        double horizontalOffset,
        double verticalOffset,
        double viewportWidth,
        double viewportHeight,
        double heading = 0,
        double pitch = 0,
        NavigationAnchor? meshAnchor = null)
    {
        MapCenter targetCenter;
        lock (_cameraSync)
        {
            double longitude = _hasPublishedCamera ? _publishedLongitude : _targetLongitude;
            double latitude = _hasPublishedCamera ? _publishedLatitude : _targetLatitude;
            double zoom = _hasPublishedCamera ? _publishedZoom : _targetZoom;
            NavigationAnchor anchor = meshAnchor ?? new NavigationAnchor(MapCamera.LocationAtOffset(
                longitude,
                latitude,
                zoom,
                horizontalOffset,
                verticalOffset,
                heading,
                pitch,
                viewportHeight));
            targetCenter = anchor.CenterAt(
                targetZoom,
                horizontalOffset,
                verticalOffset,
                heading,
                pitch,
                viewportHeight);

            _targetLongitude = targetCenter.Longitude;
            _targetLatitude = targetCenter.Latitude;
            _targetZoom = targetZoom;
            _targetHeading = MapCamera.NormalizeHeading(heading);
            _targetPitch = MapCamera.NormalizePitch(pitch);
            _targetAnimationKind = MapAnimationKind.Default;
            _targetViewportWidth = viewportWidth;
            _targetViewportHeight = viewportHeight;
            _targetZoomAnchor = anchor;
            _targetZoomAnchorHorizontalOffset = horizontalOffset;
            _targetZoomAnchorVerticalOffset = verticalOffset;
            _targetHasZoomAnchor = true;
            _targetUsesProgrammaticAnimation = false;
            _targetIsImmediate = false;
            _cameraVersion++;
        }
        MapControlEventSource.Log.CameraTargetChanged(
            targetCenter.Longitude,
            targetCenter.Latitude,
            targetZoom,
            viewportWidth,
            viewportHeight,
            true);
        RequestRender();
        return targetCenter;
    }

    /// <summary>
    /// Publishes a camera that the render thread applies on its next frame without pan or
    /// zoom interpolation.
    /// </summary>
    /// <remarks>
    /// Direct touch manipulations use this path so the rendered map remains under the
    /// fingers. Discrete input uses the animated camera-target methods instead.
    /// </remarks>
    public void SetCameraTargetImmediately(
        double longitude,
        double latitude,
        double targetZoom,
        double viewportWidth,
        double viewportHeight,
        double targetHeading = 0,
        double targetPitch = 0)
    {
        bool headingChanged;
        bool pitchChanged;
        double normalizedHeading = MapCamera.NormalizeHeading(targetHeading);
        double normalizedPitch = MapCamera.NormalizePitch(targetPitch);
        lock (_cameraSync)
        {
            headingChanged = _targetHeading != normalizedHeading;
            pitchChanged = _targetPitch != normalizedPitch;
            _targetLongitude = longitude;
            _targetLatitude = latitude;
            _targetZoom = targetZoom;
            _targetHeading = normalizedHeading;
            _targetPitch = normalizedPitch;
            _targetAnimationKind = MapAnimationKind.None;
            _targetViewportWidth = viewportWidth;
            _targetViewportHeight = viewportHeight;
            _targetHasZoomAnchor = false;
            _targetUsesProgrammaticAnimation = false;
            _targetIsImmediate = true;
            _cameraVersion++;
        }
        if (ShouldTraceCameraTarget())
        {
            MapControlEventSource.Log.CameraTargetChanged(
                longitude,
                latitude,
                targetZoom,
                viewportWidth,
                viewportHeight,
                false);
        }
        if (headingChanged)
        {
            MapControlEventSource.Log.CameraHeadingTargetChanged(
                normalizedHeading,
                true);
        }
        if (pitchChanged)
        {
            MapControlEventSource.Log.CameraPitchTargetChanged(
                normalizedPitch,
                true);
        }
        RequestRender();
    }

    /// <summary>
    /// Publishes the currently held navigation keys for render-thread continuous navigation.
    /// </summary>
    public void SetKeyboardNavigation(KeyboardNavigationState navigation)
    {
        lock (_cameraSync)
        {
            _keyboardNavigation = navigation;
            _lastKeyboardNavigationTimestamp = 0;
        }
        RequestRender();
    }

    /// <summary>
    /// Gets the most recently displayed camera for committing a completed keyboard gesture.
    /// </summary>
    public bool TryGetDisplayedCamera(out MapCenter center, out double zoom)
    {
        return TryGetDisplayedCamera(out center, out zoom, out _);
    }

    public bool TryGetDisplayedCamera(
        out MapCenter center,
        out double zoom,
        out double heading)
    {
        return TryGetDisplayedCamera(out center, out zoom, out heading, out _);
    }

    public bool TryGetDisplayedCamera(
        out MapCenter center,
        out double zoom,
        out double heading,
        out double pitch)
    {
        lock (_cameraSync)
        {
            center = new MapCenter(_publishedLongitude, _publishedLatitude);
            zoom = _publishedZoom;
            heading = _publishedHeading;
            pitch = _publishedPitch;
            return _hasPublishedCamera;
        }
    }

    /// <summary>
    /// Determines whether camera-target telemetry is enabled and rate-limits high-frequency
    /// updates to one event per 100 milliseconds.
    /// </summary>
    private bool ShouldTraceCameraTarget()
    {
        if (!MapControlEventSource.Log.IsEnabled(
            System.Diagnostics.Tracing.EventLevel.Informational,
            MapControlEventSource.Keywords.Camera))
        {
            return false;
        }

        long timestamp = Stopwatch.GetTimestamp();
        long previous = Interlocked.Read(ref _lastCameraTargetEventTimestamp);
        if (previous != 0 &&
            Stopwatch.GetElapsedTime(previous, timestamp) < TimeSpan.FromMilliseconds(100))
        {
            return false;
        }

        Interlocked.Exchange(ref _lastCameraTargetEventTimestamp, timestamp);
        return true;
    }

    /// <summary>
    /// Converts a viewport offset using the latest camera state published by the render
    /// thread.
    /// </summary>
    public bool TryGetLocationFromOffset(double offsetX, double offsetY, out MapCenter location)
    {
        lock (_cameraSync)
        {
            if (!_hasPublishedCamera)
            {
                location = default;
                return false;
            }

            return MapCamera.TryGetLocationFromOffset(
                _publishedLongitude,
                _publishedLatitude,
                _publishedZoom,
                _publishedViewportWidth,
                _publishedViewportHeight,
                offsetX,
                offsetY,
                _publishedHeading,
                _publishedPitch,
                out location);
        }
    }

    /// <summary>
    /// Publishes the source-zoom ceiling used by subsequent scene generations.
    /// </summary>
    public void SetMaximumTileZoom(int maximumTileZoom)
    {
        lock (_cameraSync)
        {
            _targetMaximumTileZoom = Math.Clamp(maximumTileZoom, 0, MapCamera.MaximumTileZoom);
            _cameraVersion++;
        }
        RequestRender();
    }

    internal void SetTextScaleFactor(double textScaleFactor)
    {
        double normalized =
            double.IsFinite(textScaleFactor) && textScaleFactor > 0
                ? textScaleFactor
                : 1;
        if (Interlocked.Exchange(ref _textScaleFactor, normalized) != normalized)
        {
            RequestRender();
        }
    }

    /// <summary>
    /// Applies camera and upload completions, then draws visible raster and icon layers in
    /// published plan order.
    /// </summary>
    /// <remarks>
    /// Runs on the render thread while the base renderer holds the render lock. A further
    /// frame is requested while any raster fade remains active.
    /// </remarks>
    protected override unsafe void RenderFrame()
    {
        bool traceFrame = MapControlEventSource.Log.IsEnabled(
            System.Diagnostics.Tracing.EventLevel.Verbose,
            MapControlEventSource.Keywords.Frames);
        _traceGeometryUploads = traceFrame;
        if (traceFrame)
        {
            _geometryUploadCount = 0;
            _geometryDiscardCount = 0;
            _geometryUploadBytes = 0;
            _geometryUploadTicks = 0;
            _symbolUploadCount = 0;
            _symbolDiscardCount = 0;
            _symbolUploadBytes = 0;
            _symbolUploadTicks = 0;
        }
        long frameStart = traceFrame ? Stopwatch.GetTimestamp() : 0;
        UpdateCameraScene();
        long cameraEnd = traceFrame ? Stopwatch.GetTimestamp() : 0;
        ProcessCompletedRasterUploads();
        ProcessCompletedVectorTiles();
        ProcessCompletedIconUploads();
        UpdateOpaqueVectorCanvas();
        long commitEnd = traceFrame ? Stopwatch.GetTimestamp() : 0;
        long rasterTicks = 0, polygonTicks = 0, lineTicks = 0, symbolTicks = 0;

        IntPtr context = ContextPointer;
        SetRasterizer(context, _rasterizerPointer);
        SetBlendState(context, _blendStatePointer);
        SetInputLayout(context, _inputLayoutPointer);
        SetVertexBuffer(context, _vertexBufferPointer, (uint)Marshal.SizeOf<TileVertex>());
        SetIndexBuffer(context, _indexBufferPointer);
        SetVertexShader(context, _vertexShaderPointer, _constantBufferPointer);

        _hasActiveFrameFade = false;
        MapScene? activeScene = _scene;
        if (activeScene is null)
        {
            return;
        }

        LayerRenderSnapshot[] plan = _layerRenderPlan;
        bool hasRasterFade = false;
        // A new scene can restore cached zooms even when every displayed tile is
        // already opaque. Retire them before either geometry cache checks its key.
        foreach (var layer in plan)
        {
            if (layer.Kind == LayerRenderKind.VectorPoints && layer.IsVisible && layer.Opacity > 0 &&
                _displayZoom >= layer.MinZoom && _displayZoom < layer.MaxZoom &&
                _rasterLayers.TryGetValue(layer.RuntimeId, out var state))
                RetireCoveredVectorFallbacks(layer, state);
        }
        VectorAccessibilityCacheKey accessibilityKey =
            CreateVectorAccessibilityCacheKey(activeScene);
        bool updateAccessibility =
            _lastVectorAccessibilityCacheKey != accessibilityKey;
        List<MapAccessibilityFeature> accessibilityFeatures =
            _vectorAccessibilityFeatures;
        if (updateAccessibility)
        {
            accessibilityFeatures.Clear();
        }
        int accessibilityStyle = 0;
        long accessibilitySceneVersion = 0;
        bool usedLineComposite = false;
        try
        {
            // Resolve higher layers first. The base waits for its hybrid raster
            // fallback pass before preparing its own symbols.
            long prepareStart = traceFrame ? Stopwatch.GetTimestamp() : 0;
            for (int i = plan.Length - 1; i > 0; i--)
            {
                var upper = plan[i];
                if (upper.IsVisible && upper.Opacity > 0 && upper.RasterOverlayParentId == 0 &&
                    upper.Kind is LayerRenderKind.VectorPoints or LayerRenderKind.HybridTiles)
                    hasRasterFade |= PrepareVectorPointLayer(plan, i);
            }
            if (traceFrame)
                symbolTicks += Stopwatch.GetTimestamp() - prepareStart;
            int nextPass = _symbolPasses.Count - 1;
            for (int planIndex = 0; planIndex < plan.Length; planIndex++)
            {
                LayerRenderSnapshot layer = plan[planIndex];
                if (!layer.IsVisible || layer.Opacity <= 0 || layer.RasterOverlayParentId != 0)
                {
                    continue;
                }
                if (layer.Kind == LayerRenderKind.Ogc3DTiles)
                {
                    if (_meshFrames.TryGetValue(layer.RuntimeId, out var mesh))
                        DrawMeshes(context, mesh, activeScene, (float)layer.Opacity);
                    else if (_splatFrames.TryGetValue(layer.RuntimeId, out var frame) && frame.Count != 0)
                        DrawSplats(context, frame, (float)layer.Opacity,
                            frame.Camera?.ReprojectTo(activeScene) ?? Matrix4x4.Identity);
                    continue;
                }
                if (layer.Kind == LayerRenderKind.RasterTiles ||
                    (layer.Kind == LayerRenderKind.HybridTiles &&
                     layer.Style != (int)MapStyle.RoadShadedRelief))
                {
                    long stageStart = traceFrame ? Stopwatch.GetTimestamp() : 0;
                    SetBlendState(context, _blendStatePointer);
                    SetInputLayout(context, _inputLayoutPointer);
                    SetVertexBuffer(
                        context,
                        _vertexBufferPointer,
                        (uint)Marshal.SizeOf<TileVertex>());
                    SetIndexBuffer(context, _indexBufferPointer);
                    SetVertexShader(
                        context,
                        _vertexShaderPointer,
                        _constantBufferPointer);
                    hasRasterFade |= DrawRasterTileLayer(context, layer);
                    if (traceFrame)
                    {
                        rasterTicks += Stopwatch.GetTimestamp() - stageStart;
                    }
                }
                if (layer.Kind is
                    LayerRenderKind.VectorPoints or LayerRenderKind.HybridTiles)
                {
                    long stageStart = traceFrame ? Stopwatch.GetTimestamp() : 0;
                    bool hasExtrusions = _rasterLayers.TryGetValue(layer.RuntimeId, out var extrusionSource) &&
                        extrusionSource.VectorStyleAssets?.HasExtrusions == true;
                    if (hasExtrusions)
                        hasRasterFade |= DrawVectorExtrudedLayer(context, layer, extrusionSource!);
                    else if (layer.LineCompositeOpacity >= 1)
                        hasRasterFade |= DrawVectorPolygonLayer(context, layer);
                    if (traceFrame)
                    {
                        long end = Stopwatch.GetTimestamp();
                        polygonTicks += end - stageStart;
                        stageStart = end;
                    }
                    if (!hasExtrusions && layer.LineCompositeOpacity < 1)
                    {
                        if (planIndex == 0 || plan[planIndex - 1].LayerIndex != layer.LayerIndex ||
                            plan[planIndex - 1].LineCompositeOpacity >= 1)
                        {
                            hasRasterFade |= DrawCompositedTrafficLines(context, plan, planIndex, out bool used);
                            usedLineComposite |= used;
                        }
                    }
                    else if (!hasExtrusions)
                    {
                        hasRasterFade |= DrawVectorLineLayer(context, layer);
                    }
                    if (traceFrame)
                    {
                        long end = Stopwatch.GetTimestamp();
                        lineTicks += end - stageStart;
                        stageStart = end;
                    }
                    if (planIndex == 0)
                    {
                        hasRasterFade |= PrepareVectorPointLayer(plan, planIndex);
                        nextPass = _symbolPasses.Count - 1;
                    }
                    if (nextPass >= 0 && _symbolPasses[nextPass].Index == planIndex)
                    {
                        var pass = _symbolPasses[nextPass--];
                        DrawPreparedVectorBatches(context, pass.Frame.Batches, pass.Pan);
                    }
                    if (traceFrame)
                    {
                        symbolTicks += Stopwatch.GetTimestamp() - stageStart;
                    }
                    if (updateAccessibility)
                    {
                        CollectVectorAccessibilityFeatures(
                            layer,
                            accessibilityFeatures,
                            ref accessibilitySceneVersion);
                        accessibilityStyle = layer.Style;
                    }
                }
            }
            long labelStart = traceFrame ? Stopwatch.GetTimestamp() : 0;
            for (int i = _symbolPasses.Count - 1; i >= 0; i--)
            {
                var pass = _symbolPasses[i];
                DrawPreparedVectorBatches(context, pass.Frame.Labels, pass.Pan);
            }
            if (traceFrame)
                symbolTicks += Stopwatch.GetTimestamp() - labelStart;
        }
        finally
        {
            EndSymbolPasses();
        }
        foreach (var layer in plan)
        {
            if (layer.Kind == LayerRenderKind.MapElements && layer.IsVisible && layer.Opacity > 0)
                DrawMapElements(context, layer.LayerIndex, layer.Opacity);
        }
        if (!usedLineComposite && _lineCompositeTarget != IntPtr.Zero)
            ReleaseLineComposite();
        if (_extrusions is not null)
            TrimExtrusions();
        if (updateAccessibility)
        {
            PublishAccessibilitySnapshot(
                activeScene,
                accessibilityFeatures,
                accessibilityStyle,
                accessibilitySceneVersion);
            _lastVectorAccessibilityCacheKey = accessibilityKey;
        }
        TrimRasterTileCache();
        TrimVectorTileCache(activeScene);
        _hasActiveFrameFade = hasRasterFade;
        if (hasRasterFade)
        {
            RequestRender();
        }
        if (traceFrame)
        {
            MapControlEventSource.Log.GeometryScratchMemory(
                DiagnosticRendererId,
                DiagnosticFrameId,
                Interlocked.Read(ref NativeGeometryBuffer.AllocatedBytes),
                Interlocked.Read(ref NativeGeometryBuffer.ReleasedBytes));
            MapControlEventSource.Log.VectorDashWork(DiagnosticRendererId, DiagnosticFrameId,
                Interlocked.Read(ref VectorDashSkippedSpans));
            long decodedBytes = 0, symbolBytes = 0, projectionBytes = 0;
            long ownedFeatureBytes = 0, derivedBytes = 0;
            foreach (VectorTileCacheEntry tile in _vectorTiles.Values)
            {
                decodedBytes += tile.DecodedByteSize;
                symbolBytes += tile.SymbolPayloadBytes;
                projectionBytes += tile.ProjectionIndexBytes;
                derivedBytes += tile.DerivedByteSize;
                ownedFeatureBytes += tile.ByteSize - tile.DerivedByteSize;
            }
            MapControlEventSource.Log.VectorRetainedMemory(
                DiagnosticRendererId,
                DiagnosticFrameId,
                decodedBytes,
                symbolBytes,
                projectionBytes,
                (_vectorLineFrameCache?.ByteSize ?? 0) +
                    (_vectorPolygonFrameCache?.ByteSize ?? 0),
                ActiveVectorGeometryPreparations,
                _completedVectorGeometryPreparations.Count);
            MapControlEventSource.Log.VectorCacheOwnership(
                DiagnosticRendererId, DiagnosticFrameId, ownedFeatureBytes, derivedBytes,
                (_vectorLineFrameCache?.Pending.ByteSize ?? 0) +
                    (_vectorPolygonFrameCache?.Pending.ByteSize ?? 0), _vectorTiles.Count);
            long otherTicks = Stopwatch.GetTimestamp() - commitEnd -
                rasterTicks - polygonTicks - lineTicks - symbolTicks;
            double millisecondsPerTick = 1000d / Stopwatch.Frequency;
            MapControlEventSource.Log.MapFrameStageTiming(
                DiagnosticRendererId,
                DiagnosticFrameId,
                (cameraEnd - frameStart) * millisecondsPerTick,
                (commitEnd - cameraEnd) * millisecondsPerTick,
                rasterTicks * millisecondsPerTick,
                polygonTicks * millisecondsPerTick,
                lineTicks * millisecondsPerTick,
                symbolTicks * millisecondsPerTick,
                otherTicks * millisecondsPerTick);
            MapControlEventSource.Log.GeometryStreamUploadTiming(
                DiagnosticRendererId,
                DiagnosticFrameId,
                _geometryUploadCount,
                _geometryDiscardCount,
                _geometryUploadCount - _geometryDiscardCount,
                _geometryUploadBytes,
                _geometryUploadTicks * millisecondsPerTick);
            MapControlEventSource.Log.SymbolInstanceUploadTiming(
                DiagnosticRendererId,
                DiagnosticFrameId,
                _symbolUploadCount,
                _symbolDiscardCount,
                _symbolUploadCount - _symbolDiscardCount,
                _symbolUploadBytes,
                (long)IconInstanceCapacity * sizeof(IconInstance),
                _symbolUploadTicks * millisecondsPerTick);
        }
    }

    /// <summary>
    /// Hands the just-released render lock to the bounded texture upload worker when it is
    /// waiting, avoiding starvation during continuous fades or camera animation.
    /// </summary>
    protected override void OnRenderPassCompleted()
    {
        if (Volatile.Read(ref _uploadRenderLockWaiters) != 0)
        {
            _uploadEnteredRenderLock.WaitOne(TimeSpan.FromMilliseconds(16));
        }
    }

    private void UpdateOpaqueVectorCanvas()
    {
        Vector4? canvas = null;
        foreach (LayerRenderSnapshot layer in _layerRenderPlan)
        {
            if (!layer.IsVisible || layer.Opacity < 1 ||
                layer.Kind is not (LayerRenderKind.VectorPoints or LayerRenderKind.HybridTiles) ||
                !_rasterLayers.TryGetValue(layer.RuntimeId, out RasterLayerState? state) ||
                state.VectorStyleAssets is null)
            {
                continue;
            }

            Vector4 color = default;
            foreach (VectorResolvedBackground background in
                state.VectorStyleAssets.ResolveBackgrounds(_displayZoom).Backgrounds)
            {
                var paint = layer.StyleState?.Resolve(background.StyleLayerOrder, false, background.Style.Color)
                    ?? background.Style.Color;
                color = paint + color * (1 - paint.W);
            }
            if (color.W >= 0.999f)
            {
                canvas = new Vector4(color.X, color.Y, color.Z, 1);
                break;
            }
        }
        if (_opaqueVectorCanvas == canvas)
        {
            return;
        }
        _opaqueVectorCanvas = canvas;
        OpaqueVectorCanvasChanged?.Invoke(canvas);
    }

    protected override bool CanCompleteFrameCaptures()
    {
        if (_hasActiveFrameFade ||
            _cameraAnimation.IsActive ||
            _zoomAnimation.IsActive ||
            _panAnimation.IsActive ||
            _headingAnimation.IsActive ||
            _pitchAnimation.IsActive ||
            !_completedVectorTiles.IsEmpty ||
            Volatile.Read(ref _uploadPassActive) != 0 ||
            !_rasterPixelUploads.IsEmpty ||
            !_completedRasterUploads.IsEmpty ||
            !_iconPixelUploads.IsEmpty ||
            !_completedIconUploads.IsEmpty)
        {
            return false;
        }

        lock (_vectorGeometryPreparationSync)
        {
            return _vectorGeometryPreparationJob is null &&
                _runningVectorGeometryPreparationJob is null &&
                _completedVectorGeometryPreparations.IsEmpty;
        }
    }

    /// <summary>
    /// Advances camera animations, publishes the displayed camera, and raises scene changes
    /// when the required tile set differs.
    /// </summary>
    private void UpdateCameraScene()
    {
        _frameSourceScenes.Clear();
        ApplyPublishedCameraTarget();
        if (!_cameraInitialized || _viewportWidth <= 0 || _viewportHeight <= 0)
        {
            return;
        }

        long timestamp = Stopwatch.GetTimestamp();
        if (_cameraAnimation.IsActive)
        {
            _cameraAnimation.GetCamera(
                timestamp,
                out MapCenter displayCenter,
                out _displayZoom,
                out _displayHeading,
                out _displayPitch);
            _displayLongitude = displayCenter.Longitude;
            _displayLatitude = displayCenter.Latitude;
            if (!_cameraAnimation.IsActive)
            {
                _panAnimation.Reset(_displayLongitude, _displayLatitude);
                _zoomAnimation.Reset(_displayZoom);
                _headingAnimation.Reset(_displayHeading);
                _pitchAnimation.Reset(_displayPitch);
            }
        }
        else
        {
            _displayZoom = _zoomAnimation.GetZoom(timestamp);
            _displayHeading = _headingAnimation.GetHeading(timestamp);
            _displayPitch = _pitchAnimation.GetPitch(timestamp);
            ZoomAnchor? zoomAnchor = _activeZoomAnchor;
            MapCenter displayCenter = zoomAnchor is null
                ? _panAnimation.GetCenter(timestamp)
                : zoomAnchor.Value.Location.CenterAt(
                    _displayZoom,
                    zoomAnchor.Value.HorizontalOffset,
                    zoomAnchor.Value.VerticalOffset,
                    _displayHeading,
                    _displayPitch,
                    _viewportHeight);
            _displayLongitude = displayCenter.Longitude;
            _displayLatitude = displayCenter.Latitude;
            if (zoomAnchor is not null)
            {
                _panAnimation.Reset(_displayLongitude, _displayLatitude);
                if (!_zoomAnimation.IsActive)
                {
                    _activeZoomAnchor = null;
                }
            }
        }
        bool isKeyboardNavigationActive = ApplyKeyboardNavigation(timestamp);
        lock (_cameraSync)
        {
            _publishedLongitude = _displayLongitude;
            _publishedLatitude = _displayLatitude;
            _publishedZoom = _displayZoom;
            _publishedHeading = _displayHeading;
            _publishedPitch = _displayPitch;
            _publishedViewportWidth = _viewportWidth;
            _publishedViewportHeight = _viewportHeight;
            _hasPublishedCamera = true;
        }
        int tileZoom = Math.Min((int)Math.Floor(_displayZoom), _maximumTileZoom);
        MapScene? scene = _scene;
        double previousZoom = scene?.Zoom ?? double.NaN;
        if (scene is null ||
            scene.Longitude != _displayLongitude ||
            scene.Latitude != _displayLatitude ||
            scene.Zoom != _displayZoom ||
            scene.TileZoom != tileZoom ||
            scene.ViewportWidth != _viewportWidth ||
            scene.ViewportHeight != _viewportHeight ||
            scene.Heading != _displayHeading ||
            scene.Pitch != _displayPitch)
        {
            scene = MapCamera.CreateScene(
                _displayLongitude,
                _displayLatitude,
                _displayZoom,
                tileZoom,
                _viewportWidth,
                _viewportHeight,
                _displayHeading,
                _displayPitch);
        }
        Volatile.Write(ref _scene, scene);
        _frameSourceScenes.Add(tileZoom, scene);
        DisplayedCameraChanged?.Invoke(scene);

        IReadOnlyList<TileId> requiredTiles = _extrusions is not null || _extrusionCoverageInvalidated
            ? CreateExtrusionScene(scene).RequiredTiles : scene.RequiredTiles;
        bool crossedLayerZoomLimit = previousZoom != scene.Zoom &&
            _layerRenderPlan.Any(layer =>
                (previousZoom >= layer.MinZoom && previousZoom < layer.MaxZoom) !=
                (scene.Zoom >= layer.MinZoom && scene.Zoom < layer.MaxZoom) ||
                (layer.RoundRasterSourceZoom && layer.IsVisible && layer.Opacity > 0 &&
                 scene.Zoom >= layer.MinZoom && scene.Zoom < layer.MaxZoom &&
                 CustomRasterTileAcquisitionSession.GetSourceZoom(previousZoom + .5, layer.TileSize) !=
                 CustomRasterTileAcquisitionSession.GetSourceZoom(scene.Zoom + .5, layer.TileSize)));
        if (_extrusionCoverageInvalidated || crossedLayerZoomLimit || !_lastRequiredTiles.SetEquals(requiredTiles))
        {
            _extrusionCoverageInvalidated = false;
            _lastRequiredTiles.Clear();
            _lastRequiredTiles.UnionWith(requiredTiles);
            MapControlEventSource.Log.SceneChanged(
                scene.TileZoom,
                scene.RequiredTiles.Count,
                scene.Longitude,
                scene.Latitude,
                scene.Zoom);
            SceneChanged?.Invoke(scene);
        }

        if (_cameraAnimation.IsActive ||
            _zoomAnimation.IsActive ||
            _panAnimation.IsActive ||
            _headingAnimation.IsActive ||
            _pitchAnimation.IsActive ||
            isKeyboardNavigationActive)
        {
            RequestRender();
        }
    }

    /// <summary>
    /// Applies the latest held-key state once its hold threshold has elapsed.
    /// </summary>
    private bool ApplyKeyboardNavigation(long timestamp)
    {
        KeyboardNavigationState navigation;
        lock (_cameraSync)
        {
            navigation = _keyboardNavigation;
        }

        if (!navigation.HasInput)
        {
            _lastKeyboardNavigationTimestamp = 0;
            return false;
        }

        TimeSpan heldDuration = Stopwatch.GetElapsedTime(navigation.StartTimestamp, timestamp);
        if (heldDuration < KeyboardNavigationState.HoldThreshold)
        {
            return true;
        }

        long previousTimestamp = _lastKeyboardNavigationTimestamp;
        _lastKeyboardNavigationTimestamp = timestamp;
        if (previousTimestamp == 0)
        {
            return true;
        }

        double elapsedSeconds = Stopwatch.GetElapsedTime(previousTimestamp, timestamp).TotalSeconds;
        double distance = Math.Min(_viewportWidth, _viewportHeight) *
            KeyboardNavigationState.PanViewportFractionsPerSecond *
            elapsedSeconds;
        MapCenter center = MapCamera.PanByPixels(
            _displayLongitude,
            _displayLatitude,
            _displayZoom,
            -navigation.HorizontalDirection * distance,
            -navigation.VerticalDirection * distance,
            _displayHeading,
            _displayPitch,
            _viewportHeight);
        _displayLongitude = center.Longitude;
        _displayLatitude = center.Latitude;
        _displayZoom = Math.Clamp(
            _displayZoom + (navigation.ZoomDirection *
                KeyboardNavigationState.ZoomLevelsPerSecond * elapsedSeconds),
            0,
            MapCamera.MaximumTileZoom);
        _displayHeading = MapCamera.NormalizeHeading(
            _displayHeading + (navigation.HeadingDirection *
                KeyboardNavigationState.HeadingDegreesPerSecond * elapsedSeconds));
        _displayPitch = MapCamera.NormalizePitch(
            _displayPitch + (navigation.PitchDirection *
                KeyboardNavigationState.PitchDegreesPerSecond * elapsedSeconds));
        _activeZoomAnchor = null;
        _panAnimation.Reset(_displayLongitude, _displayLatitude);
        _zoomAnimation.Reset(_displayZoom);
        _headingAnimation.Reset(_displayHeading);
        _pitchAnimation.Reset(_displayPitch);
        _cameraAnimation.Reset(
            _displayLongitude,
            _displayLatitude,
            _displayZoom,
            _displayHeading,
            _displayPitch);
        return true;
    }

    /// <summary>
    /// Consumes the latest versioned camera target and retargets pan or anchored-zoom
    /// animation state on the render thread.
    /// </summary>
    private void ApplyPublishedCameraTarget()
    {
        double longitude;
        double latitude;
        double zoom;
        double heading;
        double pitch;
        double viewportWidth;
        double viewportHeight;
        int maximumTileZoom;
        NavigationAnchor zoomAnchor;
        double zoomAnchorHorizontalOffset;
        double zoomAnchorVerticalOffset;
        bool hasZoomAnchor;
        bool usesProgrammaticAnimation;
        bool isImmediate;
        MapAnimationKind animationKind;
        long version;
        lock (_cameraSync)
        {
            version = _cameraVersion;
            if (version == _consumedCameraVersion)
            {
                return;
            }

            longitude = _targetLongitude;
            latitude = _targetLatitude;
            zoom = _targetZoom;
            heading = _targetHeading;
            pitch = _targetPitch;
            viewportWidth = _targetViewportWidth;
            viewportHeight = _targetViewportHeight;
            maximumTileZoom = _targetMaximumTileZoom;
            zoomAnchor = _targetZoomAnchor;
            zoomAnchorHorizontalOffset = _targetZoomAnchorHorizontalOffset;
            zoomAnchorVerticalOffset = _targetZoomAnchorVerticalOffset;
            hasZoomAnchor = _targetHasZoomAnchor;
            usesProgrammaticAnimation = _targetUsesProgrammaticAnimation;
            isImmediate = _targetIsImmediate;
            animationKind = _targetAnimationKind;
        }

        long timestamp = Stopwatch.GetTimestamp();
        _viewportWidth = viewportWidth;
        _viewportHeight = viewportHeight;
        _maximumTileZoom = maximumTileZoom;
        if (!_cameraInitialized)
        {
            _displayLongitude = longitude;
            _displayLatitude = latitude;
            _displayZoom = zoom;
            _displayHeading = heading;
            _displayPitch = pitch;
            _panAnimation.Reset(longitude, latitude);
            _zoomAnimation.Reset(zoom);
            _headingAnimation.Reset(heading);
            _pitchAnimation.Reset(pitch);
            _cameraAnimation.Reset(longitude, latitude, zoom, heading, pitch);
            _cameraInitialized = true;
        }
        else if (isImmediate)
        {
            _displayLongitude = longitude;
            _displayLatitude = latitude;
            _displayZoom = zoom;
            _displayHeading = heading;
            _displayPitch = pitch;
            _activeZoomAnchor = null;
            _panAnimation.Reset(longitude, latitude);
            _zoomAnimation.Reset(zoom);
            _headingAnimation.Reset(heading);
            _pitchAnimation.Reset(pitch);
            _cameraAnimation.Reset(longitude, latitude, zoom, heading, pitch);
        }
        else
        {
            MapCenter center = new(longitude, latitude);
            if (usesProgrammaticAnimation && !hasZoomAnchor)
            {
                if (!_cameraAnimation.HasTarget(center, zoom, heading, pitch))
                {
                    _activeZoomAnchor = null;
                    _panAnimation.Reset(_displayLongitude, _displayLatitude);
                    _zoomAnimation.Reset(_displayZoom);
                    _headingAnimation.Reset(_displayHeading);
                    _pitchAnimation.Reset(_displayPitch);
                    _cameraAnimation.SetTarget(
                        _displayLongitude,
                        _displayLatitude,
                        _displayZoom,
                        _displayHeading,
                        _displayPitch,
                        longitude,
                        latitude,
                        zoom,
                        heading,
                        pitch,
                        _viewportWidth,
                        _viewportHeight,
                        timestamp,
                        animationKind);
                }
            }
            else
            {
                _cameraAnimation.Reset(
                    _displayLongitude,
                    _displayLatitude,
                    _displayZoom,
                    _displayHeading,
                    _displayPitch);
                bool centerChanged = !hasZoomAnchor && _panAnimation.Target != center;
                bool headingChanged = _headingAnimation.TargetHeading != heading;
                bool pitchChanged = _pitchAnimation.TargetPitch != pitch;
                if (hasZoomAnchor && _zoomAnimation.TargetZoom != zoom)
                {
                    _activeZoomAnchor = new ZoomAnchor(
                        zoomAnchor,
                        zoomAnchorHorizontalOffset,
                        zoomAnchorVerticalOffset);
                    _panAnimation.Reset(_displayLongitude, _displayLatitude);
                }
                else
                {
                    _activeZoomAnchor = null;
                }
                if (centerChanged)
                {
                    _panAnimation.SetTarget(
                        _displayLongitude,
                        _displayLatitude,
                        longitude,
                        latitude,
                        timestamp,
                        animationKind);
                }
                if (_zoomAnimation.TargetZoom != zoom)
                {
                    _zoomAnimation.SetTarget(
                        _displayZoom,
                        zoom,
                        timestamp,
                        animationKind);
                }
                if (headingChanged)
                {
                    _headingAnimation.SetTarget(
                        _displayHeading,
                        heading,
                        timestamp,
                        animationKind);
                }
                if (pitchChanged)
                {
                    _pitchAnimation.SetTarget(
                        _displayPitch,
                        pitch,
                        timestamp,
                        animationKind);
                }
            }
        }
        _consumedCameraVersion = version;
    }


    /// <summary>
    /// Stops and joins the upload worker, releases base rendering resources, clears retained
    /// icon state, and disposes upload synchronization handles.
    /// </summary>
    public override void Dispose()
    {
        if (_uploadDisposed)
        {
            return;
        }
        _uploadDisposed = true;
        CancelVectorGeometryPreparation();
        StopUploadThread();

        base.Dispose();
        ReleaseVectorSymbolWorkingMemory();
        lock (_iconSync)
        {
            _iconPixels.Clear();
        }
        lock (_mapElementsSync)
        {
            _mapIcons.Rebuild([]);
            _mapGeometries = [];
        }
        _uploadRequested.Dispose();
        _uploadEnteredRenderLock.Dispose();
        _uploadShutdown.Dispose();
        _uploadThreadStopped.Dispose();
    }

    private void StartUploadThread()
    {
        if (_uploadDisposed || _uploadThread is not null)
        {
            return;
        }

        _uploadShutdown.Reset();
        _uploadThreadStopped.Reset();
        Thread thread = new(UploadLoop)
        {
            IsBackground = true,
            Name = "Map tile GPU upload thread",
        };
        thread.SetApartmentState(ApartmentState.MTA);
        _uploadThread = thread;
        thread.Start();
    }

    private void StopUploadThread()
    {
        Thread? thread = _uploadThread;
        if (thread is null)
        {
            return;
        }

        _uploadShutdown.Set();
        _uploadRequested.Set();
        if (thread.IsAlive && thread != Thread.CurrentThread)
        {
            _uploadThreadStopped.WaitOne();
        }
        _uploadThread = null;
    }



    /// <summary>
    /// Services queued raster and icon GPU uploads on the dedicated MTA worker until
    /// shutdown, draining deferred texture disposals around each pass.
    /// </summary>
    private void UploadLoop()
    {
        WaitHandle[] handles = [_uploadRequested, _uploadShutdown];
        try
        {
            while (WaitHandle.WaitAny(handles) == 0)
            {
                if (_uploadShutdown.WaitOne(0))
                {
                    return;
                }
                Interlocked.Exchange(ref _uploadPassActive, 1);
                try
                {
                    DrainTextureDisposals();
                    ProcessIconPixelUploads();
                    ProcessRasterPixelUploads();
                    DrainTextureDisposals();
                }
                finally
                {
                    Interlocked.Exchange(ref _uploadPassActive, 0);
                    RequestRender();
                }
            }
        }
        finally
        {
            _uploadThreadStopped.Set();
        }
    }








    /// <summary>
    /// Retains the geographic location and viewport offset that must remain stationary during
    /// an anchored zoom animation.
    /// </summary>
    private readonly record struct ZoomAnchor(
        NavigationAnchor Location,
        double HorizontalOffset,
        double VerticalOffset);

}
