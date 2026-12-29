using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Diagnostics;
using System.Numerics;
using WinUIEx.Maps.Rendering.Diagnostics;
using static WinUIEx.Maps.Rendering.DirectXInterop;

namespace WinUIEx.Maps.Rendering;

/// <summary>
/// Commits decoded Azure vector tiles and renders style-resolved sprite symbols as
/// GPU-instanced textured quads.
/// </summary>
internal sealed partial class MapRenderer
{
    private const long MaximumVectorCacheBytes = 32 * 1024 * 1024;
    private readonly ConcurrentQueue<QueuedVectorTile> _completedVectorTiles = new();
    private readonly Dictionary<RasterTileKey, VectorTileCacheEntry> _vectorTiles = [];
    private readonly Dictionary<long, PreparedVectorSymbolFrame>
        _vectorSymbolFrameCaches = [];
    private readonly VectorSymbolRenderWorkspace _vectorSymbolWorkspace = new();
    private readonly List<MapAccessibilityFeature> _vectorAccessibilityFeatures = [];
    private readonly Dictionary<string, MapAccessibilityFeature>
        _uniqueVectorAccessibilityFeatures =
            new(StringComparer.OrdinalIgnoreCase);
    private readonly List<MapAccessibilityFeature>
        _orderedVectorAccessibilityFeatures = [];
    private readonly AccessibilityFeatureComparer
        _accessibilityFeatureComparer = new();
    private readonly string?[] _lastAccessibilityFeatureNames = new string?[8];
    private int _lastAccessibilityFeatureCount;
    private VectorAccessibilityCacheKey? _lastVectorAccessibilityCacheKey;
    private long _vectorTileVersion;
    private long _iconTextureVersion;
    private long _vectorSymbolFrameBuildCount;

    internal long VectorSymbolFrameBuildCountForBenchmark =>
        _vectorSymbolFrameBuildCount;


    internal bool HasVectorStyleRefresh(RasterTileKey key, long generation)
    {
        lock (RenderLock)
            return _rasterLayers.TryGetValue(key.SourceId, out var state) &&
                state.Generation == generation && state.RefreshTimestamp != 0 &&
                (state.Restyling || _vectorTiles.ContainsKey(key));
    }

    internal VectorTileFeatureCollection? GetRetainedVectorFeatures(
        RasterTileKey key, long generation, VectorStyleAssets assets, int style)
    {
        VectorStyleAssets? previous;
        Lazy<VectorStyleState?>? comparison;
        lock (RenderLock)
        {
            if (!_rasterLayers.TryGetValue(key.SourceId, out var state) || state.Generation != generation)
                return null;
            if (!state.Restyling)
                return _vectorTiles.GetValueOrDefault(key)?.IdentifyFeatures;
            previous = state.VectorStyleAssets;
            var paint = state.GroundPaint;
            comparison = previous is not null
                ? state.GroundComparison ??= new(() => assets.ReconcileGround(previous, paint))
                : null;
        }

        // Compare documents on the acquisition worker, outside the render lock.
        var ground = comparison?.Value;
        lock (RenderLock)
        {
            if (!_rasterLayers.TryGetValue(key.SourceId, out var state) || state.Generation != generation)
                return null;
            if (state.Restyling)
            {
                state.Restyling = false;
                state.GroundComparison = null;
                RemoveVectorSpriteTextures(key.SourceId);
                int retained = 0;
                if (comparison is not null)
                {
                    // Switch all zoom levels together, including offscreen and fallback tiles.
                    // Keep them due for bounded texture preparation when they become active.
                    foreach (var (tileKey, tile) in _vectorTiles)
                    {
                        if (tileKey.SourceId != key.SourceId)
                            continue;
                        _vectorTiles[tileKey] = new(tile.IdentifyFeatures, assets, style)
                        {
                            ReadyTimestamp = tile.ReadyTimestamp,
                            ContentTimestamp = 0,
                        };
                        retained++;
                    }
                    if (ground is null)
                        OnVectorTilesChanged(disposeGeometryCaches: true, key.SourceId);
                    else
                        ClearVectorSymbolFrameCaches();
                }
                else
                {
                    RemoveVectorTilesLocked(key.SourceId, releaseGeometryCaches: true);
                    state.FallbackTileZooms.Clear();
                    state.RefreshTimestamp = 0;
                }
                if (ground is null)
                    state.GroundGeneration = generation;
                state.GroundPaint = ground;
                state.VectorStyleAssets = assets;
                _extrusionCoverageInvalidated |= assets.HasExtrusions || previous?.HasExtrusions == true;
                _lastVectorAccessibilityCacheKey = null;
                MapControlEventSource.Log.VectorStyleRebound(retained, ground is null ? 0 : 1);
                RequestRender();
            }
            return _vectorTiles.GetValueOrDefault(key)?.IdentifyFeatures;
        }
    }

    /// <summary>
    /// Reserves shared tile-pipeline capacity, registers referenced sprite crops with the
    /// icon upload pipeline, and queues decoded features for generation-checked commit.
    /// </summary>
    public async Task<bool> QueueVectorTileAsync(
        VectorTileData tile,
        CancellationToken cancellationToken)
    {
        await _pendingRasterUploadCapacity.WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        long reservation;
        lock (RenderLock)
        {
            reservation = _pendingRasterTiles.TryReserve(tile.Key);
            if (!_rasterLayers.TryGetValue(
                    tile.Key.SourceId,
                    out RasterLayerState? state) ||
                tile.Generation != state.Generation ||
                state.RenderKind != LayerRenderKind.VectorPoints ||
                ContainsCurrentTile(state, tile.Key) ||
                reservation == 0)
            {
                if (reservation != 0)
                {
                    _pendingRasterTiles.Release(tile.Key, reservation);
                }
                _pendingRasterUploadCapacity.Release();
                return false;
            }
            QueueVectorSpriteTextures(
                tile.Key.SourceId,
                tile.SpriteTextures);
        }

        _completedVectorTiles.Enqueue(new QueuedVectorTile(tile, reservation));
        RequestRender();
        return true;
    }

    /// <summary>
    /// Reserves one shared upload slot for satellite pixels and vector labels that must
    /// commit atomically for the same hybrid Azure tile.
    /// </summary>
    public async Task<bool> QueueHybridTileAsync(
        VectorTileData tile,
        CancellationToken cancellationToken)
    {
        if (tile.Background is not RasterTileData background)
        {
            throw new InvalidDataException(
                "A hybrid vector tile has no raster background.");
        }
        if (background.Key != tile.Key ||
            background.Generation != tile.Generation)
        {
            throw new InvalidDataException(
                "A hybrid vector tile background has inconsistent identity.");
        }
        await _pendingRasterUploadCapacity.WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        long reservation;
        lock (RenderLock)
        {
            reservation = _pendingRasterTiles.TryReserve(tile.Key);
            if (!_rasterLayers.TryGetValue(
                    tile.Key.SourceId,
                    out RasterLayerState? state) ||
                tile.Generation != state.Generation ||
                state.RenderKind != LayerRenderKind.HybridTiles ||
                reservation == 0)
            {
                if (reservation != 0)
                {
                    _pendingRasterTiles.Release(tile.Key, reservation);
                }
                _pendingRasterUploadCapacity.Release();
                return false;
            }
            if (_vectorTiles.ContainsKey(tile.Key) ||
                _rasterTiles.ContainsKey(tile.Key))
            {
                bool removedVector = _vectorTiles.Remove(tile.Key);
                if (_rasterTiles.Remove(tile.Key, out TileTexture? orphaned))
                {
                    QueueTextureDisposal(orphaned);
                }
                if (removedVector)
                {
                    OnVectorTilesChanged(disposeGeometryCaches: true, tile.Key.SourceId);
                }
            }
            QueueVectorSpriteTextures(
                tile.Key.SourceId,
                tile.SpriteTextures);
        }

        _rasterPixelUploads.Enqueue(
            new QueuedRasterTileUpload(background, reservation, tile));
        _uploadRequested.Set();
        return true;
    }

    /// <summary>
    /// Accepts decoded vector features only while their source generation remains current.
    /// </summary>
    private void ProcessCompletedVectorTiles()
    {
        int acceptedCount = 0;
        int staleDroppedCount = 0;
        int acceptedPointCount = 0;
        int preparedSpriteCount = 0;
        int style = -1;
        while (_completedVectorTiles.TryDequeue(out QueuedVectorTile completed))
        {
            _pendingRasterUploadCapacity.Release();
            _pendingRasterTiles.Release(
                completed.Tile.Key,
                completed.Reservation);
            if (!_rasterLayers.TryGetValue(
                    completed.Tile.Key.SourceId,
                    out RasterLayerState? state) ||
                state.Generation != completed.Tile.Generation ||
                state.RenderKind != LayerRenderKind.VectorPoints ||
                ContainsCurrentTile(state, completed.Tile.Key))
            {
                staleDroppedCount++;
                continue;
            }

            bool replacing = _vectorTiles.TryGetValue(completed.Tile.Key, out var previous);
            var entry = new VectorTileCacheEntry(
                completed.Tile.Features,
                completed.Tile.StyleAssets,
                completed.Tile.Style);
            if (previous is not null)
                entry.ReadyTimestamp = previous.ReadyTimestamp;
            _vectorTiles[completed.Tile.Key] = entry;
            if (state.VectorStyleAssets?.HasExtrusions != true && completed.Tile.StyleAssets.HasExtrusions)
                _extrusionCoverageInvalidated = true;
            state.VectorStyleAssets = completed.Tile.StyleAssets;
            if (state.GroundPaint is not null && previous?.ContentTimestamp == 0 &&
                ReferenceEquals(previous.IdentifyFeatures, completed.Tile.Features))
                ClearVectorSymbolFrameCaches();
            else
                OnVectorTilesChanged(disposeGeometryCaches: replacing, completed.Tile.Key.SourceId);
            acceptedCount++;
            acceptedPointCount += completed.Tile.Features.PointCount;
            preparedSpriteCount += completed.Tile.SpriteTextures.Length;
            style = completed.Tile.Style;
        }

        if (acceptedCount != 0 || staleDroppedCount != 0)
        {
            long cacheBytes = MapControlEventSource.Log.IsEnabled(
                System.Diagnostics.Tracing.EventLevel.Informational,
                MapControlEventSource.Keywords.Tiles |
                    MapControlEventSource.Keywords.VectorTiles)
                ? _vectorTiles.Values.Sum(tile => tile.DecodedByteSize)
                : 0;
            MapControlEventSource.Log.VectorTileCommitSummary(
                style,
                acceptedCount,
                staleDroppedCount,
                acceptedPointCount,
                preparedSpriteCount,
                _vectorTiles.Count,
                cacheBytes);
        }
    }

    private void RetireCoveredVectorFallbacks(LayerRenderSnapshot layer, RasterLayerState state)
    {
        if (state.FallbackTileZooms.Count != 0 && state.Scene is { } source &&
            CanEnumerateRasterScene(_displayZoom, source.TileZoom) &&
            HasCompleteVectorCoverage(layer.RuntimeId, CreateCurrentRasterScene(source.TileZoom),
                state.IncludesTile, layer.FadeDuration))
            state.FallbackTileZooms.Clear();
    }

    private readonly List<(int Index, PreparedVectorSymbolFrame Frame, Vector2 Pan, bool Temporary)> _symbolPasses = [];
    private readonly List<LabelCollisionRectangle> _higherLabels = [];
    private long _higherLabelVersion;

    private bool PrepareVectorPointLayer(LayerRenderSnapshot[] plan, int index)
    {
        LayerRenderSnapshot layer = plan[index];
        if (_displayZoom < layer.MinZoom ||
            _displayZoom >= layer.MaxZoom ||
            !_rasterLayers.TryGetValue(layer.RuntimeId, out RasterLayerState? state) ||
            state.Scene is null)
        {
            return false;
        }

        // Hybrid sources must give the raster pass first use of shared fallback levels.
        if (layer.Kind == LayerRenderKind.HybridTiles)
            RetireCoveredVectorFallbacks(layer, state);
        bool canEnumerateActiveScene = CanEnumerateRasterScene(
            _displayZoom,
            state.Scene.TileZoom);
        MapScene? activeScene = canEnumerateActiveScene && state.FallbackTileZooms.Count != 0
            ? CreateCurrentRasterScene(state.Scene.TileZoom)
            : null;

        VectorRenderResult renderResult = default;
        VectorSymbolRenderCacheKey cacheKey = new(
            layer with { StyleState = null },
            layer.StyleState?.SymbolRevision ?? 0,
            _vectorTileVersion,
            _iconTextureVersion,
            _deviceEpoch,
            state.SceneVersion,
            GetFallbackZoomSignature(state.FallbackTileZooms),
            _displayLongitude,
            _displayLatitude,
            _displayZoom,
            _displayHeading,
            _displayPitch,
            _viewportWidth,
            _viewportHeight,
            Volatile.Read(ref _textScaleFactor),
            _higherLabelVersion);
        Vector2 pan = default;
        if (_vectorSymbolFrameCaches.TryGetValue(
                layer.RuntimeId,
                out PreparedVectorSymbolFrame? cachedFrame) &&
            (cachedFrame.Key == cacheKey ||
             (canEnumerateActiveScene && state.FallbackTileZooms.Count == 0 &&
              cachedFrame.PanWindow.Enabled &&
              cachedFrame.TryProject(cacheKey, CreateCurrentRasterScene(state.Scene.TileZoom), out pan))))
        {
            if (pan != default)
                MapControlEventSource.Log.VectorSymbolPanReuse(cachedFrame.Batches.Length + cachedFrame.Labels.Length);
            QueueSymbolPass(index, cachedFrame, pan, false);
            LogVectorRenderResult(layer.Style, cachedFrame.RenderResult);
            return false;
        }
        if (cachedFrame is not null)
        {
            _vectorSymbolFrameCaches.Remove(layer.RuntimeId);
            cachedFrame.Dispose();
        }

        VectorSymbolRenderWorkspace workspace = _vectorSymbolWorkspace;
        _vectorSymbolFrameBuildCount++;
        workspace.ResetFrame();
        long nextCollisionGroup = 0;
        HashSet<int> cachedLevels = [.. state.FallbackTileZooms];
        if (!canEnumerateActiveScene)
        {
            cachedLevels.Add(state.Scene.TileZoom);
        }
        workspace.Projection.PanWindow = cachedLevels.Count == 0 && _displayPitch == 0
            ? new SymbolPanWindow(MapCamera.LabelCollisionMargin) : default;

        bool activeFade = CollectCachedVectorLevels(
            layer,
            cachedLevels,
            activeScene,
            workspace,
            ref renderResult,
            ref nextCollisionGroup);
        if (canEnumerateActiveScene)
        {
            activeScene ??= CreateCurrentRasterScene(state.Scene.TileZoom);
            activeFade |= CollectVectorScene(
                layer,
                activeScene,
                workspace,
                ref renderResult,
                ref nextCollisionGroup);
        }

        FindIncompleteLabelGroups(
            workspace.Placements,
            _iconTextures.ContainsKey,
            workspace.IncompleteLabelGroups,
            out int pendingTextureGlyphCount);
        // Only rebuild the inter-layer grid on a cache miss. A cached pan moves
        // every layer together, so replay needs no per-label work.
        _higherLabels.Clear();
        if (_higherLabelVersion != 0 && workspace.Placements.Count != 0)
        {
            foreach (var pass in _symbolPasses)
            {
                if (pass.Frame.LabelBounds is not { Count: > 0 } bounds)
                    continue;
                double dx = pass.Pan.X * _viewportWidth / 2;
                double dy = -pass.Pan.Y * _viewportHeight / 2;
                foreach (var b in bounds)
                    _higherLabels.Add(new(b.Left + dx, b.Top + dy, b.Right + dx, b.Bottom + dy, -1));
            }
        }
        List<LabelCollisionRectangle>? blockers = index == 0 ? null :
            workspace.AvailableLabelBounds.TryPop(out var available) ? available : [];
        ResolveLabelCollisions(
            workspace.Placements,
            workspace.IncompleteLabelGroups,
            workspace, _higherLabels, blockers);
        renderResult.CandidateLabelCount = workspace.CollisionCandidates.Count;
        renderResult.SuppressedLabelCount =
            workspace.CollisionCandidates.Count -
            workspace.AcceptedCollisionGroups.Count;
        renderResult.SuppressedGlyphCount = workspace.SuppressedGlyphCount;
        renderResult.PendingTextureLabelCount =
            workspace.IncompleteLabelGroups.Count;
        renderResult.PendingTextureGlyphCount = pendingTextureGlyphCount;
        int fadingLabelCount = 0;
        int fadingGlyphCount = 0;
        foreach (VectorTileDrawData drawTile in workspace.DrawTiles)
        {
            Span<VectorSymbolPlacement> placements = CollectionsMarshal.AsSpan(
                workspace.Placements).Slice(
                    drawTile.StartIndex,
                    drawTile.Count);
            activeFade |= ApplyLabelTextureFade(
                placements,
                layer.FadeDuration,
                ref fadingLabelCount,
                ref fadingGlyphCount);
            foreach (VectorSymbolPlacement placement in placements)
            {
                if (placement.CollisionGroup < 0 ||
                    workspace.AcceptedCollisionGroups.Contains(
                        placement.CollisionGroup))
                {
                    double opacity = placement.Opacity * drawTile.Opacity;
                    var destination = workspace.IsStandalone(placement)
                        ? workspace.LabelPlacements : workspace.DrawablePlacements;
                    if (placement.Run.Glyphs is not { } glyphs)
                    {
                        destination.Add(placement with { Opacity = opacity });
                        continue;
                    }
                    renderResult.ExpandedPointGlyphs += glyphs.Length;
                    foreach (var glyph in glyphs)
                    {
                        var bounds = placement.Run.Project(glyph);
                        destination.Add(placement with
                        {
                            TextureId = glyph.TextureId,
                            Width = bounds.Width,
                            Height = bounds.Height,
                            Left = bounds.Left,
                            Top = bounds.Top,
                            Opacity = opacity,
                            Run = default,
                        });
                    }
                }
            }
        }
        // A prepared frame owns only draw instances, not the tile's glyph runs.
        workspace.Placements.Clear();
        MapControlEventSource.Log.VectorPointGlyphExpansion(
            renderResult.PointRunCount, renderResult.PointRunGlyphs, renderResult.ExpandedPointGlyphs);
        PreparedVectorSymbolBatch[] batches = PrepareVectorBatches(
            workspace.DrawablePlacements,
            ref renderResult);
        PreparedVectorSymbolBatch[] labels = PrepareVectorBatches(
            workspace.LabelPlacements, ref renderResult);
        renderResult.FadingLabelCount = fadingLabelCount;
        renderResult.FadingGlyphCount = fadingGlyphCount;
        LogVectorRenderResult(layer.Style, renderResult);
        PreparedVectorSymbolFrame frame = new(
            workspace, cacheKey, workspace.Projection.PanWindow,
            workspace.Projection.PanWindow.Enabled
                ? MapCamera.GetTileBounds(activeScene!, activeScene!.TileZoom, MapCamera.LabelCollisionMargin)
                : default,
            batches, labels, blockers,
            _vectorSymbolFrameBuildCount, renderResult);
        if (!activeFade)
            _vectorSymbolFrameCaches[layer.RuntimeId] = frame;
        QueueSymbolPass(index, frame, default, activeFade);
        return activeFade;
    }

    private void QueueSymbolPass(int index, PreparedVectorSymbolFrame frame, Vector2 pan, bool temporary)
    {
        _symbolPasses.Add((index, frame, pan, temporary));
        if (frame.LabelBounds is not { Count: > 0 })
            return;

        // Each frame key includes the preceding blocker version, so this also
        // invalidates lower frames when a higher layer's accepted labels change.
        _higherLabelVersion = frame.Version;
    }

    private void EndSymbolPasses()
    {
        foreach (var pass in _symbolPasses)
            if (pass.Temporary)
                pass.Frame.Dispose();
        _symbolPasses.Clear();
        _higherLabels.Clear();
        _higherLabelVersion = 0;
    }

    private bool CollectVectorScene(
        LayerRenderSnapshot layer,
        MapScene scene,
        VectorSymbolRenderWorkspace workspace,
        ref VectorRenderResult renderResult,
        ref long nextCollisionGroup)
    {
        bool activeFade = false;
        foreach (VisibleTile visibleTile in MapCamera.CreateLabelCollisionScene(scene).VisibleTiles)
        {
            if (_vectorTiles.TryGetValue(
                    new RasterTileKey(layer.RuntimeId, visibleTile.Id),
                    out VectorTileCacheEntry? tile))
            {
                activeFade |= CollectVectorTile(
                    layer,
                    visibleTile,
                    tile,
                    workspace,
                    ref renderResult,
                    ref nextCollisionGroup);
            }
        }
        return activeFade;
    }

    private bool CollectCachedVectorLevels(
        LayerRenderSnapshot layer,
        IReadOnlySet<int> tileZooms,
        MapScene? activeScene,
        VectorSymbolRenderWorkspace workspace,
        ref VectorRenderResult renderResult,
        ref long nextCollisionGroup)
    {
        bool activeFade = false;
        foreach ((RasterTileKey key, VectorTileCacheEntry tile) in _vectorTiles)
        {
            if (key.SourceId != layer.RuntimeId ||
                !tileZooms.Contains(key.Id.Zoom))
            {
                continue;
            }
            // Retire covered footprints independently: an unrelated missing tile
            // must not keep an obsolete zoom tier in the collision candidates.
            renderResult.FallbackTileCount++;
            if (GetVectorGeometryReplacementOpacity(
                    layer.RuntimeId,
                    key.Id,
                    activeScene,
                    layer.FadeDuration,
                    tileZooms) >= 1)
            {
                renderResult.CoveredFallbackTileCount++;
                continue;
            }
            foreach (VisibleTile instance in GetVisibleCachedTileInstances(
                key.Id,
                _displayLongitude,
                _displayLatitude,
                _displayZoom,
                _viewportWidth,
                _viewportHeight,
                _displayHeading,
                _displayPitch,
                MapCamera.LabelCollisionMargin))
            {
                activeFade |= CollectVectorTile(
                    layer,
                    instance,
                    tile,
                    workspace,
                    ref renderResult,
                    ref nextCollisionGroup);
            }
        }
        return activeFade;
    }

    private bool CollectVectorTile(
        LayerRenderSnapshot layer,
        VisibleTile visibleTile,
        VectorTileCacheEntry tile,
        VectorSymbolRenderWorkspace workspace,
        ref VectorRenderResult renderResult,
        ref long nextCollisionGroup)
    {
        tile.MarkUsed();
        VectorSymbolResolution resolution = tile.GetSymbols(
            _displayZoom,
            Volatile.Read(ref _textScaleFactor),
            layer.StyleState);
        VectorTileSymbol[] symbols = resolution.Symbols;
        renderResult.GlyphCandidateCount += resolution.ResolvedGlyphCount;
        renderResult.EvaluationFailureCount +=
            resolution.EvaluationFailureCount;
        renderResult.UnavailableSpriteCount +=
            resolution.UnavailableSpriteCount;
        renderResult.UnavailableGlyphCount +=
            resolution.UnavailableGlyphCount;
        foreach (VectorTileSymbol symbol in symbols)
        {
            int components = symbol.ComponentCount;
            renderResult.CandidateCount +=
                symbol.Kind != VectorSymbolKind.Text ? 1 : 0;
            renderResult.LineSymbolCandidateCount +=
                symbol.LinePoints is not null ? components : 0;
            renderResult.PatternLineCandidateCount +=
                symbol.ContinuousLinePlacement ? 1 : 0;
            renderResult.RotatedIconCount +=
                symbol.Kind == VectorSymbolKind.Icon &&
                Math.Abs(symbol.Rotation) > 1e-7 ? 1 : 0;
            renderResult.TintedIconCount +=
                symbol.Kind == VectorSymbolKind.Icon &&
                symbol.IconPaint.IsTinted ? 1 : 0;
            renderResult.FittedIconCount +=
                symbol.Kind == VectorSymbolKind.Icon &&
                symbol.TextFit != VectorIconTextFit.None ? 1 : 0;
            renderResult.SortedSymbolCount +=
                Math.Abs(symbol.SortKey) > 1e-7 ? components : 0;
            renderResult.CollisionOverrideSymbolCount +=
                symbol.AllowOverlap ||
                symbol.IgnorePlacement ||
                symbol.Optional ? components : 0;
        }
        double opacity = ComputeLayerTileOpacity(
            Stopwatch.GetElapsedTime(tile.ReadyTimestamp),
            layer.FadeDuration,
            layer.Opacity);
        int placementStart = workspace.Placements.Count;
        ProjectVectorSymbols(
            tile.GetSymbolProjection(symbols),
            visibleTile,
            _viewportWidth,
            _viewportHeight,
            _displayHeading,
            _displayPitch,
            workspace.Placements,
            workspace.Projection);
        int placementCount = workspace.Placements.Count - placementStart;
        foreach (ref readonly var placement in CollectionsMarshal.AsSpan(workspace.Placements)[placementStart..])
        {
            if (placement.IsLinePlacement)
                renderResult.LineSymbolProjectedCount++;
            if (placement.IsContinuousLinePlacement)
                renderResult.PatternInstanceCount++;
            if (placement.Run.Glyphs is { } glyphs)
            {
                renderResult.PointRunCount++;
                renderResult.PointRunGlyphs += glyphs.Length;
            }
        }
        if (placementCount == 0)
        {
            return opacity < layer.Opacity;
        }

        AssignSymbolCollisionGroups(
            CollectionsMarshal.AsSpan(workspace.Placements).Slice(
                placementStart,
                placementCount),
            ref nextCollisionGroup,
            workspace);
        workspace.DrawTiles.Add(
            new VectorTileDrawData(placementStart, placementCount, opacity));
        return opacity < layer.Opacity;
    }

    internal static void AssignSymbolCollisionGroups(
        VectorSymbolPlacement[] placements,
        ref long nextCollisionGroup)
    {
        VectorSymbolRenderWorkspace workspace = new();
        AssignSymbolCollisionGroups(
            placements.AsSpan(),
            ref nextCollisionGroup,
            workspace);
    }

    private static void AssignSymbolCollisionGroups(
        Span<VectorSymbolPlacement> placements,
        ref long nextCollisionGroup,
        VectorSymbolRenderWorkspace workspace)
    {
        HashSet<(long SymbolGroupId, int PlacementIndex)> splitGroups =
            workspace.SplitCollisionGroups;
        Dictionary<(long SymbolGroupId, int PlacementIndex, int Component),
            long> collisionGroups = workspace.CollisionGroups;
        Dictionary<(long SymbolGroupId, int PlacementIndex), long>
            collisionFamilies = workspace.CollisionFamilies;
        splitGroups.Clear();
        collisionGroups.Clear();
        collisionFamilies.Clear();
        foreach (VectorSymbolPlacement placement in placements)
        {
            if (placement.SymbolGroupId >= 0 && placement.Optional)
            {
                splitGroups.Add((
                    placement.SymbolGroupId,
                    placement.PlacementIndex));
            }
        }
        for (int index = 0; index < placements.Length; index++)
        {
            VectorSymbolPlacement placement = placements[index];
            if (placement.SymbolGroupId < 0 || placement.Kind == VectorSymbolKind.Circle)
            {
                continue;
            }
            (long SymbolGroupId, int PlacementIndex) symbolKey =
                (placement.SymbolGroupId, placement.PlacementIndex);
            int component = splitGroups.Contains(symbolKey)
                ? (placement.Kind != VectorSymbolKind.Text ? 1 : 2)
                : 0;
            (long SymbolGroupId, int PlacementIndex, int Component) key =
                (placement.SymbolGroupId, placement.PlacementIndex, component);
            if (!collisionGroups.TryGetValue(
                    key,
                    out long collisionGroup))
            {
                collisionGroup = nextCollisionGroup++;
                collisionGroups.Add(key, collisionGroup);
            }
            if (!collisionFamilies.TryGetValue(
                    symbolKey,
                    out long collisionFamily))
            {
                collisionFamily = collisionGroup;
                collisionFamilies.Add(symbolKey, collisionFamily);
            }
            placements[index] = placement with
            {
                CollisionGroup = collisionGroup,
                CollisionFamily = collisionFamily,
            };
        }
    }

    private PreparedVectorSymbolBatch[] PrepareVectorBatches(
        IReadOnlyList<VectorSymbolPlacement> placements,
        ref VectorRenderResult renderResult)
    {
        if (placements.Count == 0)
        {
            return [];
        }

        VectorSymbolRenderWorkspace workspace = _vectorSymbolWorkspace;
        workspace.ResetBatches();
        foreach (VectorSymbolPlacement placement in placements)
        {
            if (placement.CollisionGroup < 0 ||
                placement.AllowOverlap ||
                placement.IgnorePlacement)
            {
                workspace.OrderSensitiveLayers.Add(
                    placement.StyleLayerOrder);
            }
        }

        List<PreparedVectorSymbolBatch> prepared = [];
        foreach (VectorSymbolPlacement placement in placements)
        {
            if (workspace.OrderSensitiveLayers.Contains(
                    placement.StyleLayerOrder))
            {
                workspace.OrderSensitivePlacements.Add(placement);
                continue;
            }

            PreparedVectorBatchKey key = new(
                placement.StyleLayerOrder,
                new VectorBatchKey(
                    placement.TextureId,
                    placement.Kind,
                    placement.Paint,
                    placement.IconPaint,
                    placement.Opacity));
            if (!workspace.WorkingBatchIndexes.TryGetValue(
                    key,
                    out int batchIndex))
            {
                batchIndex = workspace.WorkingBatches.Count;
                workspace.WorkingBatchIndexes.Add(key, batchIndex);
                workspace.WorkingBatches.Add(
                    workspace.RentWorkingBatch(key));
            }
            workspace.WorkingBatches[batchIndex].Add(
                CreateIconInstance(
                    placement.Left,
                    placement.Top,
                    placement.Width,
                    placement.Height,
                    placement.Rotation),
                placement.IsLinePlacement);
        }

        workspace.WorkingBatches.Sort(WorkingVectorSymbolBatchComparer.Instance);
        foreach (WorkingVectorSymbolBatch batch in workspace.WorkingBatches)
        {
            prepared.Add(CreatePreparedVectorBatch(
                batch,
                prepared.Count,
                ref renderResult));
        }

        if (workspace.OrderSensitivePlacements.Count != 0)
        {
            foreach (VectorSymbolBatch batch in BatchVectorSymbolsByTexture(
                workspace.OrderSensitivePlacements))
            {
                prepared.Add(CreatePreparedVectorBatch(
                    batch.StyleLayerOrder,
                    batch.TextureId,
                    batch.Kind,
                    batch.Paint,
                    batch.IconPaint,
                    batch.Opacity,
                    batch.Placements,
                    prepared.Count,
                    ref renderResult));
            }
        }
        prepared.Sort(PreparedVectorSymbolBatchComparer.Instance);
        return prepared.ToArray();
    }

    private PreparedVectorSymbolBatch CreatePreparedVectorBatch(
        WorkingVectorSymbolBatch batch,
        int drawSequence,
        ref VectorRenderResult renderResult)
    {
        IconInstance[] instances =
            _vectorSymbolWorkspace.RentInstanceBuffer(batch.Instances.Count);
        CollectionsMarshal.AsSpan(batch.Instances).CopyTo(instances);
        UpdatePreparedVectorBatchCounts(
            batch.Key.Batch.Kind,
            batch.Key.Batch.Paint,
            batch.Instances.Count,
            batch.LinePlacementCount,
            ref renderResult);
        return new PreparedVectorSymbolBatch(
            batch.Key.StyleLayerOrder,
            batch.Key.Batch.TextureId,
            batch.Key.Batch.Kind,
            batch.Key.Batch.Paint,
            batch.Key.Batch.IconPaint,
            batch.Key.Batch.Opacity,
            instances,
            batch.Instances.Count,
            default,
            drawSequence);
    }

    private PreparedVectorSymbolBatch CreatePreparedVectorBatch(
        int styleLayerOrder,
        long textureId,
        VectorSymbolKind kind,
        VectorTextPaint paint,
        VectorIconPaint iconPaint,
        double opacity,
        IEnumerable<VectorSymbolPlacement> placements,
        int drawSequence,
        ref VectorRenderResult renderResult)
    {
        VectorSymbolPlacement[] placementArray = placements as VectorSymbolPlacement[] ??
            placements.ToArray();
        IconInstance[] instances =
            _vectorSymbolWorkspace.RentInstanceBuffer(placementArray.Length);
        int linePlacementCount = 0;
        for (int index = 0; index < placementArray.Length; index++)
        {
            VectorSymbolPlacement placement = placementArray[index];
            instances[index] = placement.Kind == VectorSymbolKind.Circle
                ? CreateCircleInstance(placement, Viewport.Width, Viewport.Height)
                : CreateIconInstance(
                placement.Left,
                placement.Top,
                placement.Width,
                placement.Height,
                placement.Rotation);
            if (placement.IsLinePlacement)
            {
                linePlacementCount++;
            }
        }
        UpdatePreparedVectorBatchCounts(
            kind,
            paint,
            placementArray.Length,
            linePlacementCount,
            ref renderResult);
        return new PreparedVectorSymbolBatch(
            styleLayerOrder,
            textureId,
            kind,
            paint,
            iconPaint,
            opacity,
            instances,
            placementArray.Length,
            GetTextDrawGroup(placementArray[0]),
            drawSequence);
    }

    private static void UpdatePreparedVectorBatchCounts(
        VectorSymbolKind kind,
        VectorTextPaint paint,
        int instanceCount,
        int linePlacementCount,
        ref VectorRenderResult renderResult)
    {
        renderResult.LineSymbolDrawnCount += linePlacementCount;
        if (kind == VectorSymbolKind.Text)
        {
            renderResult.DrawableGlyphCount += instanceCount;
            renderResult.GlyphTextureBatchCount++;
            renderResult.GlyphDrawCallCount +=
                ((instanceCount + IconInstanceCapacity - 1) /
                IconInstanceCapacity) * (paint.HaloColor.W > 0 ? 2 : 1);
        }
        else
        {
            renderResult.DrawableCount += instanceCount;
            renderResult.TextureBatchCount++;
            renderResult.DrawCallCount +=
                (instanceCount + IconInstanceCapacity - 1) /
                IconInstanceCapacity;
        }
    }

    private unsafe void DrawPreparedVectorBatches(
        IntPtr context,
        IReadOnlyList<PreparedVectorSymbolBatch> batches,
        Vector2 pan)
    {
        if (batches.Count == 0)
        {
            return;
        }

        SetBlendState(context, _premultipliedBlendStatePointer);
        SetInputLayout(context, _iconInputLayoutPointer);
        SetVertexBuffers(
            context,
            _vertexBufferPointer,
            (uint)Marshal.SizeOf<TileVertex>(),
            _iconInstanceBufferPointer,
            (uint)Marshal.SizeOf<IconInstance>());
        SetVertexShader(context, _iconVertexShaderPointer, _constantBufferPointer);
        Vector4 transform = new(1, 1, pan.X, pan.Y);

        for (int start = 0; start < batches.Count;)
        {
            PreparedVectorSymbolBatch first = batches[start];
            int end = start + 1;
            if (first.Kind == VectorSymbolKind.Text)
            {
                while (end < batches.Count &&
                    batches[end].Kind == VectorSymbolKind.Text &&
                    batches[end].StyleLayerOrder == first.StyleLayerOrder &&
                    batches[end].TextDrawGroup == first.TextDrawGroup)
                {
                    end++;
                }
                // Collision-safe labels share texture batches; overlapping labels remain separate.
                for (int index = start; index < end; index++)
                {
                    if (batches[index].Paint.HaloColor.W > 0)
                    {
                        DrawPreparedVectorBatch(context, batches[index], transform, haloPass: true);
                    }
                }
            }
            for (int index = start; index < end; index++)
            {
                DrawPreparedVectorBatch(context, batches[index], transform, haloPass: false);
            }
            start = end;
        }
    }

    private unsafe void DrawPreparedVectorBatch(
        IntPtr context,
        PreparedVectorSymbolBatch batch,
        Vector4 transform,
        bool haloPass)
    {
        if (!_iconTextures.TryGetValue(
                batch.TextureId,
                out TileTexture? texture))
        {
            return;
        }
        texture.MarkUsed();
        TileConstants layerConstants = batch.Kind == VectorSymbolKind.Text
            ? new TileConstants(
                transform,
                batch.Paint.Color,
                batch.Paint.HaloColor,
                new Vector4(
                    (float)batch.Opacity,
                    (float)batch.Paint.HaloOffset,
                    (float)batch.Paint.HaloBlur,
                    haloPass ? 1 : 0))
            : batch.IconPaint.Circle is { } circle
            ? new TileConstants(
                transform, circle.Color, circle.StrokeColor,
                new Vector4((float)batch.Opacity,
                    (float)(circle.Radius / circle.Diameter),
                    (float)((circle.Radius + circle.StrokeWidth) / circle.Diameter),
                    -1 - (float)(circle.Blur * circle.Radius / circle.Diameter)))
            : new TileConstants(
                transform,
                batch.IconPaint.Color,
                new Vector4(1, 0, 1, 0),
                new Vector4(
                    (float)batch.Opacity,
                    batch.IconPaint.IsTinted ? 1 : 0,
                    0,
                    0));
        UpdateSubresource(context, _constantBufferPointer, &layerConstants);
        SetPixelShader(
            context,
            batch.Kind is VectorSymbolKind.Text or VectorSymbolKind.Circle
                ? _glyphPixelShaderPointer
                : _iconPixelShaderPointer,
            texture.ViewPointer,
            _samplerPointer,
            _constantBufferPointer);
        ReadOnlySpan<IconInstance> remaining =
            batch.Instances.AsSpan(0, batch.InstanceCount);
        while (!remaining.IsEmpty)
        {
            ReadOnlySpan<IconInstance> chunk = remaining[..Math.Min(
                IconInstanceCapacity,
                remaining.Length)];
            uint startInstance;
            fixed (IconInstance* instancePointer = chunk)
            {
                startInstance = WriteIconInstances(context, instancePointer, chunk.Length);
            }
            DrawIndexedInstanced(context, (uint)chunk.Length, startInstance);
            remaining = remaining[chunk.Length..];
        }
    }

    internal static VectorSymbolPlacement[] ProjectVectorSymbols(
        IReadOnlyList<VectorTileSymbol> symbols,
        VisibleTile tile,
        double viewportWidth,
        double viewportHeight,
        double heading,
        double pitch)
    {
        List<VectorSymbolPlacement> projected = new(symbols.Count);
        ProjectVectorSymbols(
            new VectorSymbolProjectionData(symbols),
            tile,
            viewportWidth,
            viewportHeight,
            heading,
            pitch,
            projected,
            new VectorSymbolProjectionWorkspace());
        return projected.ToArray();
    }

    internal static void ProjectVectorSymbols(
        VectorSymbolProjectionData data,
        VisibleTile tile,
        double viewportWidth,
        double viewportHeight,
        double heading,
        double pitch,
        List<VectorSymbolPlacement> projected,
        VectorSymbolProjectionWorkspace workspace)
    {
        IReadOnlyList<VectorTileSymbol> symbols = data.Symbols;
        if (data.LineGroups.Length != 0)
            workspace.PanWindow = default;
        long projectedGroupId = long.MinValue;
        double projectedX = double.NaN;
        double projectedY = double.NaN;
        double anchorX = 0;
        double anchorY = 0;
        int pointStart = projected.Count;
        HashSet<(long GroupId, int StyleLayerOrder)> visiblePointGroups =
            workspace.VisiblePointGroups;
        visiblePointGroups.Clear();
        for (int symbolIndex = 0; symbolIndex < symbols.Count; symbolIndex++)
        {
            VectorTileSymbol symbol = symbols[symbolIndex];
            if (symbol.LinePoints is not { Length: >= 2 })
            {
                long groupId = symbol.SymbolGroupId >= 0
                    ? symbol.SymbolGroupId
                    : symbol.LabelId;
                if (symbol.Kind == VectorSymbolKind.Circle)
                {
                    var circle = PrepareProjectedCircle(symbol, tile, viewportWidth, viewportHeight,
                        heading, pitch, out double x, out double y, out var perspective);
                    if (AddProjectedPointSymbolAtAnchor(circle, viewportWidth, viewportHeight, x, y,
                        projected, ref workspace.PanWindow, perspective))
                        visiblePointGroups.Add((groupId, symbol.StyleLayerOrder));
                    continue;
                }
                if (groupId != projectedGroupId ||
                    symbol.X != projectedX ||
                    symbol.Y != projectedY)
                {
                    ProjectVectorSymbolAnchor(
                        symbol,
                        tile,
                        viewportWidth,
                        viewportHeight,
                        heading,
                        pitch,
                        out anchorX,
                        out anchorY);
                    projectedGroupId = groupId;
                    projectedX = symbol.X;
                    projectedY = symbol.Y;
                }
                if (AddProjectedPointSymbolAtAnchor(
                    symbol,
                    viewportWidth,
                    viewportHeight,
                    anchorX,
                    anchorY,
                    projected, ref workspace.PanWindow))
                {
                    visiblePointGroups.Add((groupId, symbol.StyleLayerOrder));
                }
            }
        }
        // Point glyphs must reach readiness, fade, and collision as complete groups,
        // just like line labels. Only the render target clips individual glyphs.
        int writeIndex = pointStart;
        for (int index = pointStart; index < projected.Count; index++)
        {
            VectorSymbolPlacement placement = projected[index];
            long groupId = placement.SymbolGroupId >= 0
                ? placement.SymbolGroupId : placement.LabelId;
            if (groupId < 0 ||
                visiblePointGroups.Contains((groupId, placement.StyleLayerOrder)))
            {
                projected[writeIndex++] = placement;
            }
        }
        projected.RemoveRange(writeIndex, projected.Count - writeIndex);
        foreach (int[] group in data.LineGroups)
        {
            AddProjectedLineSymbols(
                symbols,
                group,
                tile,
                viewportWidth,
                viewportHeight,
                heading,
                pitch,
                projected,
                workspace.Candidate);
        }
    }

    internal static HashSet<long> FindIncompleteLabelGroups(
        IEnumerable<VectorSymbolPlacement> placements,
        Predicate<long> isTextureAvailable,
        out int pendingGlyphCount)
    {
        HashSet<long> incompleteGroups = [];
        FindIncompleteLabelGroups(
            placements,
            isTextureAvailable,
            incompleteGroups,
            out pendingGlyphCount);
        return incompleteGroups;
    }

    private static void FindIncompleteLabelGroups(
        IEnumerable<VectorSymbolPlacement> placements,
        Predicate<long> isTextureAvailable,
        HashSet<long> incompleteGroups,
        out int pendingGlyphCount)
    {
        incompleteGroups.Clear();
        pendingGlyphCount = 0;
        foreach (VectorSymbolPlacement placement in placements)
        {
            if (placement.CollisionGroup < 0 || placement.Optional)
                continue;
            if (placement.Run.Glyphs is { } glyphs)
            {
                foreach (var glyph in glyphs)
                {
                    if (!isTextureAvailable(glyph.TextureId))
                    {
                        incompleteGroups.Add(placement.CollisionGroup);
                        break;
                    }
                }
            }
            else if (!isTextureAvailable(placement.TextureId))
                incompleteGroups.Add(placement.CollisionGroup);
        }
        if (incompleteGroups.Count == 0)
        {
            return;
        }

        foreach (var placement in placements)
            if (incompleteGroups.Contains(placement.CollisionGroup))
                pendingGlyphCount += placement.GlyphCount;
    }

    private bool ApplyLabelTextureFade(
        Span<VectorSymbolPlacement> placements,
        TimeSpan fadeDuration,
        ref int fadingLabelCount,
        ref int fadingGlyphCount)
    {
        if (fadeDuration <= TimeSpan.Zero)
        {
            return false;
        }

        var readyTimestamps = _vectorSymbolWorkspace.ReadyTimestamps;
        readyTimestamps.Clear();
        foreach (VectorSymbolPlacement placement in placements)
        {
            if (placement.Kind != VectorSymbolKind.Text || placement.CollisionGroup < 0)
                continue;
            long ready = readyTimestamps.GetValueOrDefault(placement.CollisionGroup);
            if (placement.Run.Glyphs is { } glyphs)
            {
                foreach (var glyph in glyphs)
                    if (_iconTextures.TryGetValue(glyph.TextureId, out var texture))
                        ready = Math.Max(ready, texture.ReadyTimestamp);
            }
            else if (_iconTextures.TryGetValue(placement.TextureId, out var texture))
                ready = Math.Max(ready, texture.ReadyTimestamp);
            if (ready != 0)
                readyTimestamps[placement.CollisionGroup] = ready;
        }

        bool activeFade = false;
        var fadingGroups = _vectorSymbolWorkspace.FadingGroups;
        fadingGroups.Clear();
        for (int index = 0; index < placements.Length; index++)
        {
            VectorSymbolPlacement placement = placements[index];
            if (placement.CollisionGroup < 0 ||
                !readyTimestamps.TryGetValue(
                    placement.CollisionGroup,
                    out long readyTimestamp))
            {
                continue;
            }

            double opacity = Math.Clamp(
                Stopwatch.GetElapsedTime(readyTimestamp).TotalMilliseconds /
                    fadeDuration.TotalMilliseconds,
                0,
                1);
            if (opacity < 1)
            {
                activeFade = true;
                fadingGroups.Add(placement.CollisionGroup);
                fadingGlyphCount += placement.GlyphCount;
            }
            placements[index] = placement with
            {
                Opacity = Math.Round(opacity * 16) / 16,
            };
        }
        fadingLabelCount += fadingGroups.Count;
        return activeFade;
    }

    private static void ProjectVectorSymbolAnchor(
        VectorTileSymbol symbol,
        VisibleTile tile,
        double viewportWidth,
        double viewportHeight,
        double heading,
        double pitch,
        out double x,
        out double y)
    {
        x = tile.Left + (symbol.X * tile.Size) - (viewportWidth / 2);
        y = tile.Top + (symbol.Y * tile.Size) - (viewportHeight / 2);
        MapCamera.TransformViewportOffset(
            x,
            y,
            heading,
            pitch,
            viewportHeight,
            out x,
            out y);
        x += viewportWidth / 2;
        y += viewportHeight / 2;
    }

    private static bool AddProjectedPointSymbolAtAnchor(
        VectorTileSymbol symbol,
        double viewportWidth,
        double viewportHeight,
        double x,
        double y,
        List<VectorSymbolPlacement> projected,
        ref SymbolPanWindow window,
        Vector3 circlePerspective = default)
    {
        double left = x - (symbol.Width / 2) + symbol.OffsetX;
        double top = y - (symbol.Height / 2) + symbol.OffsetY;
        VectorSymbolPlacement placement = new(
            symbol.StyleLayerOrder,
            symbol.TextureId,
            left,
            top,
            symbol.Width,
            symbol.Height,
            symbol.Kind,
            symbol.Paint,
            symbol.LabelId,
            Rotation: symbol.Rotation,
            Opacity: symbol.Opacity,
            IconPaint: symbol.IconPaint,
            SymbolGroupId: symbol.SymbolGroupId,
            SortKey: symbol.SortKey,
            AllowOverlap: symbol.AllowOverlap,
            IgnorePlacement: symbol.IgnorePlacement,
            Optional: symbol.Optional,
            CollisionPadding: symbol.CollisionPadding,
            AvoidEdges: symbol.AvoidEdges,
            Run: symbol.Glyphs is null ? default : new(symbol.Glyphs, symbol.GlyphScale, x, y),
            CirclePerspective: circlePerspective);
        GetVectorSymbolBounds(placement, out double minX, out double minY, out double maxX, out double maxY);
        bool visible = window.Intersects(minX, minY, maxX, maxY, viewportWidth, viewportHeight);
        if (visible && symbol.Glyphs is { } glyphs)
        {
            // A multiline label can straddle a viewport corner without any ink inside.
            visible = false;
            foreach (var glyph in glyphs)
            {
                var bounds = placement.Run.Project(glyph);
                if (window.Intersects(bounds.Left, bounds.Top, bounds.Left + bounds.Width,
                    bounds.Top + bounds.Height, viewportWidth, viewportHeight))
                {
                    visible = true;
                    break;
                }
            }
        }
        if (visible || symbol.SymbolGroupId >= 0 || symbol.LabelId >= 0)
            projected.Add(placement);
        return visible;
    }

    // Flat pans translate all collision rectangles equally. Bound reuse by the nearest
    // overscan crossing, including rejected points that could enter and displace a label.
    internal struct SymbolPanWindow(double limit)
    {
        private double _x = limit, _y = limit;
        internal readonly bool Enabled => _x > 0 || _y > 0;
        internal readonly bool Allows(double x, double y) =>
            (x == 0 || Math.Abs(x) < _x) && (y == 0 || Math.Abs(y) < _y);

        internal bool Intersects(double left, double top, double right, double bottom, double width, double height)
        {
            const double margin = MapCamera.LabelCollisionMargin;
            double dx = Math.Min(right + margin, width + margin - left);
            double dy = Math.Min(bottom + margin, height + margin - top);
            if (Enabled)
            {
                _x = Math.Min(_x, Math.Abs(dx));
                _y = Math.Min(_y, Math.Abs(dy));
            }
            return dx > 0 && dy > 0;
        }
    }

    private static void AddProjectedLineSymbols(
        IReadOnlyList<VectorTileSymbol> symbols,
        ReadOnlySpan<int> group,
        VisibleTile tile,
        double viewportWidth,
        double viewportHeight,
        double heading,
        double pitch,
        List<VectorSymbolPlacement> projected,
        List<VectorSymbolPlacement> candidate)
    {
        VectorTilePoint[] linePoints = symbols[group[0]].LinePoints!;
        int pointCount = linePoints.Length +
            (symbols[group[0]].IsClosedLine && linePoints[0] != linePoints[^1] ? 1 : 0);
        const int stackPointLimit = 32;
        MapScreenPoint[]? rentedPath = null;
        double[]? rentedDistances = null;
        Span<MapScreenPoint> path = pointCount <= stackPointLimit
            ? stackalloc MapScreenPoint[pointCount]
            : (rentedPath = MapScreenPointPool.Rent(pointCount)).AsSpan(0, pointCount);
        try
        {
            Span<double> distances = pointCount <= stackPointLimit
                ? stackalloc double[pointCount * 2]
                : (rentedDistances = ArrayPool<double>.Shared.Rent(checked(pointCount * 2)));
            ProjectVectorLine(linePoints, tile, viewportWidth, viewportHeight,
                heading, pitch, path);
            AddProjectedLineSymbols(
                symbols, group, linePoints, path,
                distances[..pointCount],
                distances.Slice(pointCount, pointCount),
                tile, viewportWidth, viewportHeight, heading, pitch, projected, candidate);
        }
        finally
        {
            if (rentedPath is not null)
                MapScreenPointPool.Return(rentedPath);
            if (rentedDistances is not null)
                ArrayPool<double>.Shared.Return(rentedDistances);
            candidate.Clear();
        }
    }

    private static void AddProjectedLineSymbols(
        IReadOnlyList<VectorTileSymbol> symbols,
        ReadOnlySpan<int> group,
        VectorTilePoint[] linePoints,
        ReadOnlySpan<MapScreenPoint> path,
        Span<double> distances,
        Span<double> anchorDistances,
        VisibleTile tile,
        double viewportWidth,
        double viewportHeight,
        double heading,
        double pitch,
        List<VectorSymbolPlacement> projected,
        List<VectorSymbolPlacement> candidate)
    {
        distances[0] = 0;
        anchorDistances[0] = 0;
        for (int index = 1; index < path.Length; index++)
        {
            double deltaX = path[index].X - path[index - 1].X;
            double deltaY = path[index].Y - path[index - 1].Y;
            double segmentLength = Math.Sqrt(
                (deltaX * deltaX) + (deltaY * deltaY));
            if (!double.IsFinite(segmentLength))
            {
                return;
            }
            distances[index] = distances[index - 1] + segmentLength;
            VectorTilePoint sourceEnd = linePoints[index == linePoints.Length ? 0 : index];
            double anchorX = sourceEnd.X - linePoints[index - 1].X;
            double anchorY = sourceEnd.Y - linePoints[index - 1].Y;
            anchorDistances[index] = anchorDistances[index - 1] +
                Math.Sqrt(anchorX * anchorX + anchorY * anchorY) * MapCamera.TileSize;
        }
        double pathLength = distances[^1];
        double minimumOffset = double.PositiveInfinity;
        double maximumOffset = double.NegativeInfinity;
        double reach = 0;
        VectorTileSymbol? textSymbol = null;
        foreach (int index in group)
        {
            VectorTileSymbol symbol = symbols[index];
            minimumOffset = Math.Min(minimumOffset, symbol.OffsetX - symbol.Width / 2);
            maximumOffset = Math.Max(maximumOffset, symbol.OffsetX + symbol.Width / 2);
            // Arc distance bounds displacement on a bend. Include the full run's
            // vertical offset and rotated glyph extents before rejecting any glyphs.
            for (int i = 0; i < symbol.ComponentCount; i++)
            {
                var glyph = symbol.GetComponent(i);
                reach = Math.Max(reach, Math.Abs(glyph.OffsetX) + Math.Abs(glyph.OffsetY) +
                    (glyph.Width + glyph.Height) / 2);
            }
            if (textSymbol is null && symbol.Kind == VectorSymbolKind.Text)
                textSymbol = symbol;
        }
        double symbolLength = maximumOffset - minimumOffset;
        VectorTileSymbol firstSymbol = symbols[group[0]];
        bool continuousPlacement = firstSymbol.ContinuousLinePlacement;
        double endpointPadding = continuousPlacement ? 0 : 4;
        if (pathLength < symbolLength + (endpointPadding * 2))
        {
            return;
        }

        double spacing = continuousPlacement
            ? Math.Max(firstSymbol.LineSpacing, symbolLength)
            : Math.Max(firstSymbol.LineSpacing, 16);
        // Repeats belong to tile geometry, not the changing screen-space path.
        // Re-centering after every projected repeat-count change moves every label
        // by half a spacing interval during a fractional zoom.
        double placementPathLength = continuousPlacement ? pathLength : anchorDistances[^1];
        const int maximumPlacementCount = 4096;
        int placementCount = (int)Math.Clamp(
            continuousPlacement
                ? Math.Floor((pathLength - symbolLength) / spacing) + 1
                : Math.Floor(placementPathLength / spacing),
            1,
            maximumPlacementCount);
        double firstCenter = continuousPlacement
            ? symbolLength / 2
            : Math.Min(spacing, placementPathLength) / 2;
        reach += continuousPlacement ? 0 : MapCamera.LabelCollisionMargin;
        int segment = 1;
        for (int placementIndex = 0;
            placementIndex < placementCount;
            placementIndex++)
        {
            double centerDistance = firstCenter + (placementIndex * spacing);
            if (!continuousPlacement)
            {
                while (segment < anchorDistances.Length - 1 &&
                    anchorDistances[segment] < centerDistance)
                    segment++;
                double segmentLength = anchorDistances[segment] - anchorDistances[segment - 1];
                double fraction = segmentLength > 0
                    ? (centerDistance - anchorDistances[segment - 1]) / segmentLength
                    : 0;
                VectorTilePoint start = linePoints[segment - 1];
                VectorTilePoint end = linePoints[segment == linePoints.Length ? 0 : segment];
                MapScreenPoint anchor = ProjectVectorPoint(
                    new VectorTilePoint(
                        start.X + fraction * (end.X - start.X),
                        start.Y + fraction * (end.Y - start.Y)),
                    tile, viewportWidth, viewportHeight, heading, pitch);
                double anchorX = anchor.X - path[segment - 1].X;
                double anchorY = anchor.Y - path[segment - 1].Y;
                centerDistance = distances[segment - 1] +
                    Math.Sqrt(anchorX * anchorX + anchorY * anchorY);
                if (centerDistance + minimumOffset < endpointPadding ||
                    centerDistance + maximumOffset > pathLength - endpointPadding)
                    continue;
            }
            if (!TryGetPathPosition(
                    path,
                    distances,
                    centerDistance,
                    out MapScreenPoint centerPosition,
                    out MapScreenPoint centerTangent))
            {
                continue;
            }
            if (centerPosition.X < -reach || centerPosition.X > viewportWidth + reach ||
                centerPosition.Y < -reach || centerPosition.Y > viewportHeight + reach)
                continue;
            if (firstSymbol.IsClosedLine)
            {
                MapCamera.UntransformViewportOffset(
                    centerPosition.X - viewportWidth / 2, centerPosition.Y - viewportHeight / 2,
                    heading, pitch, viewportHeight, out double mapX, out double mapY);
                double tileX = (mapX + viewportWidth / 2 - tile.Left) / tile.Size;
                double tileY = (mapY + viewportHeight / 2 - tile.Top) / tile.Size;
                if (tileX < 0 || tileX > 1 || tileY < 0 || tileY > 1)
                    continue;
            }
            bool reverse = !continuousPlacement &&
                (textSymbol?.KeepUpright ?? true) &&
                centerTangent.X < 0;
            double maximumAngle =
                textSymbol?.MaximumAngle ?? Math.PI / 4;
            double centerRotation = Math.Atan2(
                centerTangent.Y,
                centerTangent.X);
            if (reverse)
            {
                centerRotation = NormalizeRadians(centerRotation + Math.PI);
            }
            candidate.Clear();
            double? previousRotation = null;
            double? previousOffset = null;
            MapScreenPoint previousCenter = default;
            double minimumRelativeRotation = double.PositiveInfinity;
            double maximumRelativeRotation = double.NegativeInfinity;
            bool valid = true;
            bool intersectsViewport = false;
            int groupIndex = 0, component = 0;
            while (groupIndex < group.Length)
            {
                var run = symbols[group[groupIndex]];
                VectorTileSymbol symbol = run.GetComponent(component++);
                if (component == run.ComponentCount)
                {
                    groupIndex++;
                    component = 0;
                }
                MapScreenPoint position;
                MapScreenPoint tangent;
                if (symbol.ViewportAligned)
                {
                    position = centerPosition;
                    tangent = centerTangent;
                }
                else
                {
                    double symbolDistance = centerDistance +
                        (reverse ? -symbol.OffsetX : symbol.OffsetX);
                    if (!TryGetSmoothedPathPosition(
                            path,
                            distances,
                            symbolDistance,
                            Math.Clamp(symbol.Height / 4, 2, 6),
                            out position,
                            out tangent))
                    {
                        valid = false;
                        break;
                    }
                }
                double pathRotation = Math.Atan2(tangent.Y, tangent.X);
                if (reverse)
                {
                    pathRotation = NormalizeRadians(pathRotation + Math.PI);
                }
                double relativeRotation = NormalizeRadians(
                    pathRotation - centerRotation);
                minimumRelativeRotation = Math.Min(
                    minimumRelativeRotation,
                    relativeRotation);
                maximumRelativeRotation = Math.Max(
                    maximumRelativeRotation,
                    relativeRotation);
                if (previousRotation is double previous &&
                    Math.Abs(NormalizeRadians(pathRotation - previous)) >
                        maximumAngle ||
                    maximumRelativeRotation - minimumRelativeRotation >
                        maximumAngle)
                {
                    valid = false;
                    break;
                }
                previousRotation = pathRotation;
                double centerX;
                double centerY;
                if (symbol.ViewportAligned)
                {
                    centerX = position.X + symbol.OffsetX;
                    centerY = position.Y + symbol.OffsetY;
                }
                else
                {
                    double normalX = -Math.Sin(pathRotation);
                    double normalY = Math.Cos(pathRotation);
                    centerX = position.X + (normalX * symbol.OffsetY);
                    centerY = position.Y + (normalY * symbol.OffsetY);
                }
                if (!symbol.ViewportAligned &&
                    previousOffset is double offset)
                {
                    double expectedSpacing = Math.Abs(symbol.OffsetX - offset);
                    double deltaX = centerX - previousCenter.X;
                    double deltaY = centerY - previousCenter.Y;
                    double actualSpacing = Math.Sqrt(
                        (deltaX * deltaX) + (deltaY * deltaY));
                    if (expectedSpacing > 1 &&
                        (actualSpacing < expectedSpacing * 0.75 ||
                         actualSpacing > expectedSpacing * 1.25))
                    {
                        valid = false;
                        break;
                    }
                }
                previousOffset = symbol.ViewportAligned
                    ? null
                    : symbol.OffsetX;
                previousCenter = new MapScreenPoint(centerX, centerY);
                double left = centerX - (symbol.Width / 2);
                double top = centerY - (symbol.Height / 2);
                VectorSymbolPlacement placement = new(
                    symbol.StyleLayerOrder,
                    symbol.TextureId,
                    left,
                    top,
                    symbol.Width,
                    symbol.Height,
                    symbol.Kind,
                    symbol.Paint,
                    symbol.LabelId,
                    Rotation: symbol.ViewportAligned
                        ? symbol.Rotation
                        : NormalizeRadians(
                            pathRotation + symbol.Rotation),
                    PlacementIndex: placementIndex,
                    IsLinePlacement: true,
                    Opacity: symbol.Opacity,
                    IconPaint: symbol.IconPaint,
                    SymbolGroupId: symbol.SymbolGroupId,
                    SortKey: symbol.SortKey,
                    AllowOverlap: symbol.AllowOverlap,
                    IgnorePlacement: symbol.IgnorePlacement,
                    Optional: symbol.Optional,
                    CollisionPadding: symbol.CollisionPadding,
                    AvoidEdges: symbol.AvoidEdges,
                    IsContinuousLinePlacement:
                        symbol.ContinuousLinePlacement);
                GetVectorSymbolBounds(
                    placement,
                    out double boundsLeft,
                    out double boundsTop,
                    out double boundsRight,
                    out double boundsBottom);
                double margin = continuousPlacement ? 0 : MapCamera.LabelCollisionMargin;
                intersectsViewport |= boundsRight > -margin &&
                    boundsBottom > -margin &&
                    boundsLeft < viewportWidth + margin &&
                    boundsTop < viewportHeight + margin;
                candidate.Add(placement);
            }
            // Keep the complete label group for collision and texture readiness;
            // the render target clips glyphs outside the viewport.
            if (valid && intersectsViewport)
            {
                projected.AddRange(candidate);
            }
        }
    }

    private static bool TryGetSmoothedPathPosition(
        ReadOnlySpan<MapScreenPoint> path,
        ReadOnlySpan<double> distances,
        double distance,
        double radius,
        out MapScreenPoint position,
        out MapScreenPoint tangent)
    {
        if (!TryGetPathPosition(
                path,
                distances,
                distance,
                out position,
                out tangent))
        {
            return false;
        }

        double startDistance = Math.Max(0, distance - radius);
        double endDistance = Math.Min(distances[^1], distance + radius);
        if (endDistance - startDistance <= 1e-7 ||
            !TryGetPathPosition(
                path,
                distances,
                startDistance,
                out MapScreenPoint start,
                out _) ||
            !TryGetPathPosition(
                path,
                distances,
                endDistance,
                out MapScreenPoint end,
                out _))
        {
            return true;
        }

        double deltaX = end.X - start.X;
        double deltaY = end.Y - start.Y;
        double length = Math.Sqrt((deltaX * deltaX) + (deltaY * deltaY));
        if (length > 1e-7)
        {
            tangent = new MapScreenPoint(deltaX / length, deltaY / length);
        }
        return true;
    }

    private static bool TryGetPathPosition(
        ReadOnlySpan<MapScreenPoint> path,
        ReadOnlySpan<double> distances,
        double distance,
        out MapScreenPoint position,
        out MapScreenPoint tangent)
    {
        if (distance < 0 || distance > distances[^1])
        {
            position = default;
            tangent = default;
            return false;
        }
        // Lower bound keeps the preceding tangent at an exact vertex, including duplicates.
        int segment = 1, endIndex = distances.Length - 1;
        while (segment < endIndex)
        {
            int middle = (segment + endIndex) / 2;
            if (distances[middle] < distance)
                segment = middle + 1;
            else
                endIndex = middle;
        }
        MapScreenPoint start = path[segment - 1];
        MapScreenPoint end = path[segment];
        double length = distances[segment] - distances[segment - 1];
        if (length <= 1e-7)
        {
            position = default;
            tangent = default;
            return false;
        }
        double progress = (distance - distances[segment - 1]) / length;
        position = new MapScreenPoint(
            start.X + ((end.X - start.X) * progress),
            start.Y + ((end.Y - start.Y) * progress));
        tangent = new MapScreenPoint(
            (end.X - start.X) / length,
            (end.Y - start.Y) / length);
        return true;
    }

    private static double NormalizeRadians(double value)
    {
        value %= Math.Tau;
        if (value > Math.PI)
        {
            value -= Math.Tau;
        }
        else if (value < -Math.PI)
        {
            value += Math.Tau;
        }
        return value;
    }

    private static void GetVectorSymbolBounds(
        VectorSymbolPlacement placement,
        out double left,
        out double top,
        out double right,
        out double bottom)
    {
        double halfWidth = placement.Width / 2;
        double halfHeight = placement.Height / 2;
        double cosine = placement.Rotation == 0 ? 1 : Math.Abs(Math.Cos(placement.Rotation));
        double sine = placement.Rotation == 0 ? 0 : Math.Abs(Math.Sin(placement.Rotation));
        double boundsHalfWidth =
            (halfWidth * cosine) + (halfHeight * sine);
        double boundsHalfHeight =
            (halfWidth * sine) + (halfHeight * cosine);
        double centerX = placement.Left + halfWidth;
        double centerY = placement.Top + halfHeight;
        var p = placement.CirclePerspective;
        if (p.Z > 0)
        {
            // A quad spanning the camera plane is clipped by the GPU, not by its projected corners.
            double denominator = Math.Max(1e-7, 1 - p.Z / 2);
            boundsHalfWidth = (halfWidth + Math.Abs(p.X) / 2) / denominator;
            boundsHalfHeight = Math.Abs(halfHeight + p.Y / 2) / denominator;
        }
        left = centerX - boundsHalfWidth;
        top = centerY - boundsHalfHeight;
        right = centerX + boundsHalfWidth;
        bottom = centerY + boundsHalfHeight;
    }

    internal static LabelCollisionResult ResolveLabelCollisions(
        IEnumerable<VectorSymbolPlacement> placements)
    {
        VectorSymbolRenderWorkspace workspace = new();
        ResolveLabelCollisions(
            placements,
            incompleteGroups: null,
            workspace);
        return new LabelCollisionResult(
            [.. workspace.AcceptedCollisionGroups],
            workspace.CollisionCandidates.Count,
            workspace.CollisionCandidates.Count -
                workspace.AcceptedCollisionGroups.Count,
            workspace.SuppressedGlyphCount);
    }

    private static void ResolveLabelCollisions(
        IEnumerable<VectorSymbolPlacement> placements,
        IReadOnlySet<long>? incompleteGroups,
        VectorSymbolRenderWorkspace workspace,
        List<LabelCollisionRectangle>? higherLabels = null,
        List<LabelCollisionRectangle>? blockers = null)
    {
        const double gridCellSize = 64;
        List<LabelCollisionCandidate> candidates =
            workspace.CollisionCandidates;
        Dictionary<long, int> candidateIndexes =
            workspace.CollisionCandidateIndexes;
        HashSet<long> acceptedGroups =
            workspace.AcceptedCollisionGroups;
        Dictionary<long, List<LabelCollisionRectangle>> occupiedCells =
            workspace.OccupiedCollisionCells;
        candidates.Clear();
        candidateIndexes.Clear();
        acceptedGroups.Clear();
        workspace.ClearOccupiedCollisionCells();
        workspace.IconFamilies.Clear();
        workspace.SuppressedGlyphCount = 0;
        int sequence = 0;
        foreach (VectorSymbolPlacement placement in placements)
        {
            if (placement.Kind == VectorSymbolKind.Icon && placement.CollisionFamily >= 0)
                workspace.IconFamilies.Add(placement.CollisionFamily);
            if (placement.CollisionGroup < 0 ||
                (incompleteGroups?.Contains(placement.CollisionGroup) ?? false))
            {
                continue;
            }
            if (!candidateIndexes.TryGetValue(
                    placement.CollisionGroup,
                    out int candidateIndex))
            {
                GetVectorSymbolBounds(
                    placement,
                    out double left,
                    out double top,
                    out double right,
                    out double bottom);
                candidateIndex = candidates.Count;
                candidates.Add(new LabelCollisionCandidate(
                    placement.CollisionGroup,
                    placement.StyleLayerOrder,
                    placement.SortKey,
                    placement.CollisionFamily >= 0
                        ? placement.CollisionFamily
                        : placement.CollisionGroup,
                    sequence++,
                    left,
                    top,
                    right,
                    bottom));
                candidateIndexes.Add(
                    placement.CollisionGroup,
                    candidateIndex);
            }
            else
            {
                GetVectorSymbolBounds(
                    placement,
                    out double left,
                    out double top,
                    out double right,
                    out double bottom);
                LabelCollisionCandidate existing = candidates[candidateIndex];
                existing.Left = Math.Min(existing.Left, left);
                existing.Top = Math.Min(existing.Top, top);
                existing.Right = Math.Max(existing.Right, right);
                existing.Bottom = Math.Max(existing.Bottom, bottom);
                candidates[candidateIndex] = existing;
            }
            LabelCollisionCandidate candidate = candidates[candidateIndex];
            candidate.SortKey = Math.Min(candidate.SortKey, placement.SortKey);
            candidate.CollisionPadding = Math.Max(
                candidate.CollisionPadding,
                placement.CollisionPadding);
            candidate.AllowOverlap &= placement.AllowOverlap;
            candidate.IgnorePlacement &= placement.IgnorePlacement;
            candidate.GlyphCount += placement.GlyphCount;
            candidates[candidateIndex] = candidate;
        }

        if (higherLabels is { Count: > 0 } && candidates.Count != 0)
            foreach (var higher in higherLabels)
                Occupy(higher);
        candidates.Sort(LabelCollisionCandidateComparer.Instance);
        foreach (LabelCollisionCandidate candidate in candidates)
        {
            bool standalone = candidate.GlyphCount > 0 && !workspace.IconFamilies.Contains(candidate.CollisionFamily);
            LabelCollisionRectangle bounds = new(
                candidate.Left - candidate.CollisionPadding,
                candidate.Top - candidate.CollisionPadding,
                candidate.Right + candidate.CollisionPadding,
                candidate.Bottom + candidate.CollisionPadding,
                candidate.CollisionFamily);
            int firstCellX = (int)Math.Floor(bounds.Left / gridCellSize);
            int lastCellX = (int)Math.Floor(bounds.Right / gridCellSize);
            int firstCellY = (int)Math.Floor(bounds.Top / gridCellSize);
            int lastCellY = (int)Math.Floor(bounds.Bottom / gridCellSize);
            bool overlaps = false;
            for (int y = firstCellY; y <= lastCellY && !overlaps; y++)
            {
                for (int x = firstCellX; x <= lastCellX && !overlaps; x++)
                {
                    long cell = ((long)x << 32) | (uint)y;
                    if (occupiedCells.TryGetValue(
                            cell,
                            out List<LabelCollisionRectangle>? occupied))
                    {
                        foreach (LabelCollisionRectangle existing in occupied)
                        {
                            if ((existing.CollisionFamily >= 0 || standalone) &&
                                existing.CollisionFamily != candidate.CollisionFamily &&
                                bounds.Left < existing.Right &&
                                bounds.Right > existing.Left &&
                                bounds.Top < existing.Bottom &&
                                bounds.Bottom > existing.Top)
                            {
                                overlaps = true;
                                break;
                            }
                        }
                    }
                }
            }
            if (overlaps && !candidate.AllowOverlap)
            {
                workspace.SuppressedGlyphCount += candidate.GlyphCount;
                continue;
            }

            acceptedGroups.Add(candidate.CollisionGroup);
            if (candidate.IgnorePlacement)
            {
                continue;
            }
            if (standalone)
                blockers?.Add(bounds with { CollisionFamily = -1 });
            Occupy(bounds);
        }

        void Occupy(LabelCollisionRectangle bounds)
        {
            int firstCellX = (int)Math.Floor(bounds.Left / gridCellSize);
            int lastCellX = (int)Math.Floor(bounds.Right / gridCellSize);
            int firstCellY = (int)Math.Floor(bounds.Top / gridCellSize);
            int lastCellY = (int)Math.Floor(bounds.Bottom / gridCellSize);
            for (int y = firstCellY; y <= lastCellY; y++)
            {
                for (int x = firstCellX; x <= lastCellX; x++)
                {
                    long cell = ((long)x << 32) | (uint)y;
                    if (!occupiedCells.TryGetValue(
                            cell,
                            out List<LabelCollisionRectangle>? occupied))
                    {
                        occupied = workspace.RentCollisionCell();
                        occupiedCells.Add(cell, occupied);
                    }
                    occupied.Add(bounds);
                }
            }
        }
    }

    internal static VectorSymbolBatch[] BatchVectorSymbolsByTexture(
        IReadOnlyList<VectorSymbolPlacement> placements)
    {
        List<VectorSymbolBatch> batches = [];
        VectorBatchKey? currentKey = null;
        int currentOrder = -1;
        (long CollisionGroup, int LabelId, int PlacementIndex) currentTextGroup = default;
        List<VectorSymbolPlacement> currentPlacements = [];
        foreach (VectorSymbolPlacement placement in placements
            .OrderBy(placement => placement.StyleLayerOrder)
            .ThenBy(placement => placement.SortKey))
        {
            VectorBatchKey key = new(
                placement.TextureId,
                placement.Kind,
                placement.Paint,
                placement.IconPaint,
                placement.Opacity);
            if (currentKey is VectorBatchKey previous &&
                (previous != key ||
                 currentOrder != placement.StyleLayerOrder ||
                 (placement.Kind == VectorSymbolKind.Text &&
                  currentTextGroup != GetTextDrawGroup(placement))))
            {
                batches.Add(new VectorSymbolBatch(
                    currentOrder,
                    previous.TextureId,
                    previous.Kind,
                    previous.Paint,
                    previous.IconPaint,
                    previous.Opacity,
                    currentPlacements.ToArray()));
                currentPlacements.Clear();
            }
            currentKey = key;
            currentOrder = placement.StyleLayerOrder;
            currentTextGroup = GetTextDrawGroup(placement);
            currentPlacements.Add(placement);
        }
        if (currentKey is VectorBatchKey final)
        {
            batches.Add(new VectorSymbolBatch(
                currentOrder,
                final.TextureId,
                final.Kind,
                final.Paint,
                final.IconPaint,
                final.Opacity,
                currentPlacements.ToArray()));
        }
        return batches.ToArray();
    }

    private static (long CollisionGroup, int LabelId, int PlacementIndex)
        GetTextDrawGroup(VectorSymbolPlacement placement) =>
        (placement.CollisionGroup, placement.LabelId, placement.PlacementIndex);

    internal bool HasCompleteVectorCoverage(
        long sourceId,
        MapScene scene,
        Func<TileId, bool> includesTile,
        TimeSpan fadeDuration)
    {
        bool hasEligibleTile = false;
        foreach (TileId id in scene.RequiredTiles)
        {
            if (!includesTile(id))
            {
                continue;
            }
            hasEligibleTile = true;
            if (!_vectorTiles.TryGetValue(
                    new RasterTileKey(sourceId, id),
                    out VectorTileCacheEntry? tile) ||
                Stopwatch.GetElapsedTime(tile.ReadyTimestamp) < fadeDuration)
            {
                return false;
            }
        }
        return hasEligibleTile;
    }

    private void CollectVectorAccessibilityFeatures(
        LayerRenderSnapshot layer,
        List<MapAccessibilityFeature> features,
        ref long sceneVersion)
    {
        if (!_rasterLayers.TryGetValue(
                layer.RuntimeId,
                out RasterLayerState? state) ||
            state.Scene is not MapScene scene)
        {
            return;
        }

        sceneVersion = Math.Max(sceneVersion, state.SceneVersion);
        HashSet<int> tileZooms = [scene.TileZoom];
        tileZooms.UnionWith(state.FallbackTileZooms);
        foreach ((RasterTileKey key, VectorTileCacheEntry tile) in _vectorTiles)
        {
            if (key.SourceId != layer.RuntimeId ||
                !tileZooms.Contains(key.Id.Zoom))
            {
                continue;
            }

            VectorTileAccessibilityFeature[] tileFeatures =
                tile.GetAccessibilityFeatures(_displayZoom);
            foreach (VisibleTile instance in GetVisibleCachedTileInstances(
                key.Id,
                _displayLongitude,
                _displayLatitude,
                _displayZoom,
                _viewportWidth,
                _viewportHeight,
                _displayHeading,
                _displayPitch))
            {
                double tileCount = Math.Pow(2, key.Id.Zoom);
                foreach (VectorTileAccessibilityFeature feature in tileFeatures)
                {
                    double x =
                        instance.Left + (feature.X * instance.Size) -
                        (_viewportWidth / 2);
                    double y =
                        instance.Top + (feature.Y * instance.Size) -
                        (_viewportHeight / 2);
                    MapCamera.TransformViewportOffset(
                        x,
                        y,
                        _displayHeading,
                        _displayPitch,
                        _viewportHeight,
                        out x,
                        out y);
                    x += _viewportWidth / 2;
                    y += _viewportHeight / 2;
                    if (x < 0 ||
                        y < 0 ||
                        x > _viewportWidth ||
                        y > _viewportHeight)
                    {
                        continue;
                    }

                    features.Add(new MapAccessibilityFeature(
                        feature.Name,
                        feature.Kind,
                        MapCamera.WorldXToLongitude(
                            (instance.WorldX + feature.X) / tileCount),
                        MapCamera.WorldYToLatitude(
                            (key.Id.Y + feature.Y) / tileCount),
                        feature.StyleLayerOrder,
                        feature.Prominence));
                }
            }
        }
    }

    private void PublishAccessibilitySnapshot(
        MapScene scene,
        List<MapAccessibilityFeature> candidates,
        int style,
        long sceneVersion)
    {
        const int maximumPublishedFeatureCount = 8;
        Dictionary<string, MapAccessibilityFeature> unique =
            _uniqueVectorAccessibilityFeatures;
        unique.Clear();
        foreach (MapAccessibilityFeature candidate in candidates)
        {
            if (!unique.TryGetValue(
                    candidate.Name,
                    out MapAccessibilityFeature? existing) ||
                existing is null ||
                candidate.StyleLayerOrder > existing.StyleLayerOrder ||
                (candidate.StyleLayerOrder == existing.StyleLayerOrder &&
                 candidate.Prominence > existing.Prominence))
            {
                unique[candidate.Name] = candidate;
            }
        }

        List<MapAccessibilityFeature> ordered =
            _orderedVectorAccessibilityFeatures;
        ordered.Clear();
        ordered.AddRange(unique.Values);
        _accessibilityFeatureComparer.Longitude = scene.Longitude;
        _accessibilityFeatureComparer.Latitude = scene.Latitude;
        ordered.Sort(_accessibilityFeatureComparer);
        int featureCount = Math.Min(
            maximumPublishedFeatureCount,
            ordered.Count);
        bool changed = featureCount != _lastAccessibilityFeatureCount;
        for (int index = 0; index < featureCount && !changed; index++)
        {
            changed = !string.Equals(
                ordered[index].Name,
                _lastAccessibilityFeatureNames[index],
                StringComparison.Ordinal);
        }
        if (!changed)
        {
            return;
        }

        MapAccessibilityFeature[] features =
            new MapAccessibilityFeature[featureCount];
        for (int index = 0; index < featureCount; index++)
        {
            MapAccessibilityFeature feature = ordered[index];
            features[index] = feature;
            _lastAccessibilityFeatureNames[index] = feature.Name;
        }
        for (int index = featureCount;
            index < _lastAccessibilityFeatureCount;
            index++)
        {
            _lastAccessibilityFeatureNames[index] = null;
        }
        _lastAccessibilityFeatureCount = featureCount;
        MapControlEventSource.Log.AccessibilitySnapshotPublished(
            style,
            candidates.Count,
            candidates.Count - unique.Count,
            features.Length,
            sceneVersion);
        AccessibilitySnapshotChanged?.Invoke(new MapAccessibilitySnapshot(
            sceneVersion,
            scene.Longitude,
            scene.Latitude,
            scene.Zoom,
            scene.Heading,
            scene.Pitch,
            features));
    }

    private bool ContainsTile(LayerRenderKind renderKind, RasterTileKey key) =>
        renderKind switch
        {
            LayerRenderKind.VectorPoints => _vectorTiles.ContainsKey(key),
            LayerRenderKind.HybridTiles =>
                _vectorTiles.ContainsKey(key) && _rasterTiles.ContainsKey(key),
            _ => _rasterTiles.ContainsKey(key),
        };

    private static bool IsVectorRenderKind(LayerRenderKind renderKind) =>
        renderKind is LayerRenderKind.VectorPoints or LayerRenderKind.HybridTiles;

    private void RemoveVectorTilesLocked(
        long sourceId,
        bool releaseGeometryCaches = false)
    {
        bool removed = false;
        foreach (RasterTileKey key in _vectorTiles.Keys
            .Where(key => key.SourceId == sourceId)
            .ToArray())
        {
            _vectorTiles.Remove(key);
            removed = true;
        }
        if (removed || releaseGeometryCaches)
        {
            OnVectorTilesChanged(disposeGeometryCaches: true, sourceId);
        }
    }

    private void ReleaseVectorTiles()
    {
        bool hadTiles = _vectorTiles.Count != 0;
        _vectorTiles.Clear();
        foreach (RasterLayerState state in _rasterLayers.Values)
        {
            state.VectorStyleAssets = null;
        }
        if (hadTiles)
        {
            OnVectorTilesChanged();
        }
        DisposeVectorGeometryCaches();
        while (_completedVectorTiles.TryDequeue(out _))
        {
            _pendingRasterUploadCapacity.Release();
        }
    }

    private void TrimVectorTileCache(MapScene displayScene)
    {
        long cacheBytes = _vectorTiles.Values.Sum(tile => tile.ByteSize);
        if (cacheBytes <= MaximumVectorCacheBytes)
        {
            return;
        }

        HashSet<RasterTileKey> protectedKeys = [];
        Span<MapCamera.TileBounds> fallbackBounds = stackalloc MapCamera.TileBounds[MapCamera.MaximumTileZoom + 1];
        int distantSources = 0;
        foreach ((long sourceId, RasterLayerState state) in _rasterLayers)
        {
            if (state.RenderKind is not
                    (LayerRenderKind.VectorPoints or LayerRenderKind.HybridTiles) ||
                state.Scene is null)
            {
                continue;
            }
            int zoom = state.Scene.TileZoom;
            if (!CanEnumerateRasterScene(displayScene.Zoom, zoom))
                distantSources++;
            var target = MapCamera.GetTileBounds(state.Scene, zoom, MapCamera.LabelCollisionMargin);
            var current = MapCamera.GetTileBounds(displayScene, zoom, MapCamera.LabelCollisionMargin,
                state.VectorStyleAssets?.HasExtrusions == true);
            foreach (int level in state.FallbackTileZooms)
                fallbackBounds[level] = MapCamera.GetTileBounds(displayScene, level, MapCamera.LabelCollisionMargin);

            foreach (var key in _vectorTiles.Keys)
            {
                if (key.SourceId != sourceId)
                    continue;
                TileId id = key.Id;
                if (id.Zoom == zoom
                    ? (target.Contains(id) || current.Contains(id)) && state.IncludesTile(id)
                    : state.FallbackTileZooms.Contains(id.Zoom) && fallbackBounds[id.Zoom].Contains(id))
                    protectedKeys.Add(key);
            }
        }

        MapControlEventSource.Log.VectorCacheProtection(_vectorTiles.Count, protectedKeys.Count, distantSources);
        if (protectedKeys.Count == _vectorTiles.Count)
            return;

        bool removed = false;
        foreach ((RasterTileKey key, VectorTileCacheEntry tile) in _vectorTiles
            .Where(pair => !protectedKeys.Contains(pair.Key))
            .OrderBy(pair => pair.Value.LastUsedTimestamp)
            .ToArray())
        {
            _vectorTiles.Remove(key);
            removed = true;
            if (_rasterLayers.TryGetValue(
                    key.SourceId,
                    out RasterLayerState? state) &&
                state.RenderKind == LayerRenderKind.HybridTiles &&
                _rasterTiles.Remove(key, out TileTexture? texture))
            {
                QueueTextureDisposal(texture);
            }
            cacheBytes -= tile.ByteSize;
            if (cacheBytes <= MaximumVectorCacheBytes)
            {
                break;
            }
        }
        if (removed)
        {
            OnVectorTilesChanged();
        }
    }

    internal sealed class VectorTileCacheEntry(
        VectorTileFeatureCollection features,
        VectorStyleAssets styleAssets,
        int style)
    {
        // Mesh identity must survive a worker handoff without rooting evicted tile data.
        private object? _extrusionIdentity;
        internal object ExtrusionIdentity => _extrusionIdentity ??= new();
        internal VectorStyleAssets StyleAssets => styleAssets;

        internal VectorExtrusionResolution ResolveExtrusions(double zoom) =>
            styleAssets.ResolveExtrusions(features, zoom);

        // Entry, resolution records, membership dictionary, and cache lookup overhead.
        private const long RetainedOwnerOverheadBytes = 512;
        private double _resolvedZoom = double.NaN;
        private long _symbolRevision;
        private double _resolvedTextScaleFactor = double.NaN;
        private VectorSymbolResolution _resolved =
            new([], 0, 0);
        private VectorSymbolProjectionData? _symbolProjection;
        private VectorStyleAssets.TextResolutionCache? _textResolutionCache;
        private double _resolvedLineZoom = double.NaN;
        private double _lastDrawableLineZoom = double.NaN;
        private VectorLineResolution _resolvedLines = new([], 0);
        private double _resolvedPolygonZoom = double.NaN;
        private double _lastDrawablePolygonZoom = double.NaN;
        private VectorPolygonResolution _resolvedPolygons = new([], 0);
        private bool _hasPatternPolygons;
        private readonly VectorGeometryMembership _geometryMembership = new();
        private double _resolvedAccessibilityZoom = double.NaN;
        private VectorTileAccessibilityFeature[] _resolvedAccessibility = [];
        private long _lineBytes;
        private long _polygonBytes;
        private long _symbolBytes;
        private long _accessibilityBytes;

        internal int Style { get; } = style;
        internal VectorLineResolution IdentifyLines => _resolvedLines;
        internal VectorPolygonResolution IdentifyPolygons => _resolvedPolygons;
        internal VectorSymbolResolution IdentifySymbols => _resolved;
        internal VectorTileFeatureCollection IdentifyFeatures => features;
        private IncidentSpatialIndex? _incidentIndex;

        internal IncidentSpatialIndex GetIncidentIndex() =>
            _incidentIndex ??= new IncidentSpatialIndex(features);

        internal long ContentTimestamp { get; init; } = Stopwatch.GetTimestamp();
        internal long ReadyTimestamp { get; set; } = Stopwatch.GetTimestamp();

        internal long LastUsedTimestamp { get; private set; } =
            Stopwatch.GetTimestamp();

        internal long DecodedByteSize => features.ByteSize + (_incidentIndex?.ByteSize ?? 0);

        internal long DerivedByteSize => RetainedOwnerOverheadBytes + _lineBytes + _polygonBytes +
            _symbolBytes + _accessibilityBytes + _geometryMembership.ByteSize +
            (_symbolProjection?.RetainedByteSize ?? 0) + (_textResolutionCache?.ByteSize ?? 0);

        internal long ByteSize => features.RetainedByteSize +
            (_incidentIndex?.ByteSize ?? 0) + DerivedByteSize;

        internal long SymbolPayloadBytes =>
            (long)_resolved.Symbols.Length * Unsafe.SizeOf<VectorTileSymbol>();

        internal long ProjectionIndexBytes => _symbolProjection?.IndexBytes ?? 0;

        internal VectorSymbolProjectionData GetSymbolProjection(VectorTileSymbol[] symbols) =>
            _symbolProjection ??= new(symbols);

        internal VectorSymbolResolution GetSymbols(
            double zoom,
            double textScaleFactor,
            VectorStyleState? paint = null)
        {
            // Missing atlas assets may become available before the next zoom.
            long revision = paint?.SymbolRevision ?? 0;
            if (_symbolRevision != revision || (_resolvedZoom != zoom &&
                    (_resolved.UnavailableGlyphCount != 0 ||
                     _resolved.UnavailableSpriteCount != 0 ||
                     !styleAssets.CanReuseSymbols(_resolvedZoom, zoom, paint))) ||
                _resolvedTextScaleFactor != textScaleFactor ||
                (_resolved.UnavailableGlyphCount != 0 &&
                    _textResolutionCache?.GlyphVersion != styleAssets.GlyphAtlas.Version))
            {
                _resolved = styleAssets.ResolveSymbols(
                    features,
                    zoom,
                    textScaleFactor,
                    styleAssets.HasTextLayers ? _textResolutionCache ??= new() : null,
                    paint, _geometryMembership);
                _symbolRevision = revision;
                // Text layouts are shared with and charged to the per-layer cache.
                _symbolBytes = _resolved.Symbols.Length == 0 ? 0 :
                    24 + SymbolPayloadBytes + (long)_resolved.IconCount * VectorSymbolLayout.EstimatedBytes;
                _symbolBytes += (long)_resolved.CirclePaintCount * VectorCirclePaint.EstimatedBytes;
                _symbolProjection = null;
                _resolvedZoom = zoom;
                _resolvedTextScaleFactor = textScaleFactor;
            }
            return _resolved;
        }

        internal VectorLineResolution GetLines(
            double zoom, bool isFallback = false, double displayZoom = double.PositiveInfinity)
        {
            if (isFallback && double.IsFinite(_lastDrawableLineZoom))
            {
                zoom = Math.Min(_lastDrawableLineZoom, displayZoom);
            }
            if (_resolvedLineZoom != zoom &&
                !styleAssets.CanReuseLines(_resolvedLineZoom, zoom))
            {
                _resolvedLines = styleAssets.ResolveLines(
                    features, zoom, _geometryMembership, _resolvedLines.Lines.Length);
                _lineBytes = EstimateLineBytes(_resolvedLines);
                _resolvedLineZoom = zoom;
            }
            if (!isFallback && _resolvedLines.Lines.Length != 0)
            {
                _lastDrawableLineZoom = zoom;
            }
            return _resolvedLines;
        }

        internal VectorPolygonResolution GetPolygons(
            double zoom, bool isFallback = false, double displayZoom = double.PositiveInfinity)
        {
            if (isFallback && double.IsFinite(_lastDrawablePolygonZoom))
            {
                // Retain coarse coverage above its former style tier while zooming in,
                // but never resurrect detail below its minzoom while zooming out.
                zoom = Math.Min(_lastDrawablePolygonZoom, displayZoom);
            }
            if (_resolvedPolygonZoom != zoom &&
                !styleAssets.CanReusePolygons(_resolvedPolygonZoom, zoom))
            {
                _resolvedPolygons = styleAssets.ResolvePolygons(features, zoom, _geometryMembership);
                _hasPatternPolygons = _resolvedPolygons.Polygons.Any(polygon => polygon.Style.HasPattern);
                _polygonBytes = _resolvedPolygons.Polygons.Length == 0 ? 0 :
                    24 + (long)_resolvedPolygons.Polygons.Length * Unsafe.SizeOf<VectorTileStyledPolygon>();
                _resolvedPolygonZoom = zoom;
            }
            if (!isFallback && _resolvedPolygons.Polygons.Length != 0)
            {
                _lastDrawablePolygonZoom = zoom;
            }
            return _resolvedPolygons;
        }

        internal bool HasPolygonPatterns(double zoom)
        {
            GetPolygons(zoom);
            return _hasPatternPolygons;
        }

        internal VectorTileAccessibilityFeature[] GetAccessibilityFeatures(
            double zoom)
        {
            if (_resolvedAccessibilityZoom != zoom)
            {
                _resolvedAccessibility =
                    styleAssets.ResolveAccessibilityFeatures(features, zoom);
                _resolvedAccessibilityZoom = zoom;
                if (_resolvedAccessibility.Length == 0)
                {
                    _accessibilityBytes = 0;
                    return _resolvedAccessibility;
                }
                VectorRetainedSize size = new();
                foreach (var feature in features.Features)
                {
                    size.Exclude(feature.SourceLayer);
                    foreach (var property in feature.Properties)
                    {
                        size.Exclude(property.Name);
                        size.Exclude(property.Value.StringValue);
                    }
                }
                size.AddArray(_resolvedAccessibility);
                foreach (var feature in _resolvedAccessibility)
                {
                    size.AddObject(feature, 64);
                    size.AddString(feature.Name);
                }
                _accessibilityBytes = size.Bytes;
            }
            return _resolvedAccessibility;
        }

        internal void MarkUsed() => LastUsedTimestamp = Stopwatch.GetTimestamp();

        private static long EstimateLineBytes(VectorLineResolution resolution)
        {
            long bytes = resolution.Lines.Length == 0 ? 0 :
                24 + (long)resolution.Lines.Length * Unsafe.SizeOf<VectorTileStyledLine>();
            VectorRetainedSize? arrays = null;
            VectorLinePaint? previous = null;
            foreach (var line in resolution.Lines)
            {
                if (ReferenceEquals(previous, line.Paint))
                    continue;
                previous = line.Paint;
                bytes += 24 + Unsafe.SizeOf<VectorLineStyle>();
                if (!line.Style.DashArray.IsDefaultOrEmpty)
                    (arrays ??= new()).AddArray(
                        System.Runtime.InteropServices.ImmutableCollectionsMarshal.AsArray(line.Style.DashArray)!);
                if (!line.Style.Gradient.IsDefaultOrEmpty)
                    (arrays ??= new()).AddArray(
                        System.Runtime.InteropServices.ImmutableCollectionsMarshal.AsArray(line.Style.Gradient)!);
            }
            return bytes + (arrays?.Bytes ?? 0);
        }
    }

    private static int GetFallbackZoomSignature(IReadOnlySet<int> zooms)
    {
        int hash = 17;
        foreach (int zoom in zooms)
        {
            hash ^= HashCode.Combine(zoom);
        }
        return hash;
    }

    private VectorAccessibilityCacheKey CreateVectorAccessibilityCacheKey(
        MapScene scene)
    {
        long sourceStateSignature = 17;
        foreach (LayerRenderSnapshot layer in _layerRenderPlan)
        {
            if (layer.Kind is not (
                    LayerRenderKind.VectorPoints or
                    LayerRenderKind.HybridTiles) ||
                !_rasterLayers.TryGetValue(
                    layer.RuntimeId,
                    out RasterLayerState? state))
            {
                continue;
            }
            sourceStateSignature = HashCode.Combine(
                sourceStateSignature,
                layer.RuntimeId,
                state.SceneVersion,
                GetFallbackZoomSignature(state.FallbackTileZooms));
        }
        return new(
            _vectorTileVersion,
            _layerRenderPlanVersion,
            sourceStateSignature,
            scene.TileZoom,
            _displayLongitude,
            _displayLatitude,
            _displayZoom,
            _displayHeading,
            _displayPitch,
            _viewportWidth,
            _viewportHeight);
    }

    private static void LogVectorRenderResult(
        int style,
        VectorRenderResult renderResult)
    {
        MapControlEventSource.Log.VectorSymbolRenderBatch(
            style,
            renderResult.CandidateCount,
            renderResult.DrawableCount,
            renderResult.EvaluationFailureCount,
            renderResult.UnavailableSpriteCount,
            renderResult.TextureBatchCount,
            renderResult.DrawCallCount);
        MapControlEventSource.Log.VectorLabelRenderBatch(
            style,
            renderResult.GlyphCandidateCount,
            renderResult.DrawableGlyphCount,
            renderResult.EvaluationFailureCount,
            renderResult.UnavailableGlyphCount,
            renderResult.GlyphTextureBatchCount,
            renderResult.GlyphDrawCallCount);
        MapControlEventSource.Log.VectorLabelCollisionSummary(
            style,
            renderResult.CandidateLabelCount,
            renderResult.CandidateLabelCount -
                renderResult.SuppressedLabelCount,
            renderResult.SuppressedLabelCount,
            renderResult.SuppressedGlyphCount);
        MapControlEventSource.Log.VectorLabelTextureReadinessSummary(
            style,
            renderResult.PendingTextureLabelCount,
            renderResult.PendingTextureGlyphCount);
        MapControlEventSource.Log.VectorLabelFadeSummary(
            style,
            renderResult.FadingLabelCount,
            renderResult.FadingGlyphCount);
        MapControlEventSource.Log.VectorLineSymbolPlacementSummary(
            style,
            renderResult.LineSymbolCandidateCount,
            renderResult.LineSymbolProjectedCount,
            renderResult.LineSymbolDrawnCount);
        MapControlEventSource.Log.VectorSymbolFallbackSummary(
            style,
            renderResult.FallbackTileCount,
            renderResult.CoveredFallbackTileCount);
        MapControlEventSource.Log.VectorLineDecorationSummary(
            style,
            2,
            renderResult.PatternLineCandidateCount,
            renderResult.PatternInstanceCount);
        MapControlEventSource.Log.VectorAdvancedSymbolStyleSummary(
            style,
            renderResult.RotatedIconCount,
            renderResult.TintedIconCount,
            renderResult.FittedIconCount,
            renderResult.SortedSymbolCount,
            renderResult.CollisionOverrideSymbolCount);
    }

    private void ClearVectorSymbolFrameCaches()
    {
        foreach (PreparedVectorSymbolFrame frame in
            _vectorSymbolFrameCaches.Values)
        {
            frame.Dispose();
        }
        _vectorSymbolFrameCaches.Clear();
    }

    private void ReleaseVectorSymbolWorkingMemory()
    {
        ClearVectorSymbolFrameCaches();
        _symbolPasses.TrimExcess();
        _higherLabels.Clear();
        _higherLabels.TrimExcess();
        VectorSymbolWorkingMemoryStats retained =
            _vectorSymbolWorkspace.GetRetainedMemoryStats();
        int accessibilityCapacity =
            _vectorAccessibilityFeatures.Capacity +
            _orderedVectorAccessibilityFeatures.Capacity +
            _uniqueVectorAccessibilityFeatures.Count;
        if (retained.InstanceBufferCount != 0 ||
            retained.PlacementCapacity != 0 ||
            retained.CollisionCapacity != 0 ||
            accessibilityCapacity != 0)
        {
            MapControlEventSource.Log.VectorSymbolWorkingMemoryReleased(
                retained.InstanceBufferCount,
                retained.InstanceCapacity,
                retained.PlacementCapacity,
                retained.CollisionCapacity,
                accessibilityCapacity);
        }
        _vectorSymbolWorkspace.ReleaseRetainedMemory();
        _vectorAccessibilityFeatures.Clear();
        _vectorAccessibilityFeatures.TrimExcess();
        _uniqueVectorAccessibilityFeatures.Clear();
        _uniqueVectorAccessibilityFeatures.TrimExcess();
        _orderedVectorAccessibilityFeatures.Clear();
        _orderedVectorAccessibilityFeatures.TrimExcess();
        _lastVectorAccessibilityCacheKey = null;
        _lastAccessibilityFeatureCount = 0;
        Array.Clear(_lastAccessibilityFeatureNames);
    }

    private struct VectorRenderResult
    {
        internal int FallbackTileCount;
        internal int CoveredFallbackTileCount;
        internal int CandidateCount;
        internal int DrawableCount;
        internal int EvaluationFailureCount;
        internal int UnavailableSpriteCount;
        internal int TextureBatchCount;
        internal int DrawCallCount;
        internal int GlyphCandidateCount;
        internal int PointRunCount;
        internal int PointRunGlyphs;
        internal int ExpandedPointGlyphs;
        internal int DrawableGlyphCount;
        internal int UnavailableGlyphCount;
        internal int GlyphTextureBatchCount;
        internal int GlyphDrawCallCount;
        internal int CandidateLabelCount;
        internal int SuppressedLabelCount;
        internal int SuppressedGlyphCount;
        internal int PendingTextureLabelCount;
        internal int PendingTextureGlyphCount;
        internal int LineSymbolCandidateCount;
        internal int LineSymbolProjectedCount;
        internal int LineSymbolDrawnCount;
        internal int PatternLineCandidateCount;
        internal int PatternInstanceCount;
        internal int RotatedIconCount;
        internal int TintedIconCount;
        internal int FittedIconCount;
        internal int SortedSymbolCount;
        internal int CollisionOverrideSymbolCount;
        internal int FadingLabelCount;
        internal int FadingGlyphCount;
    }

    internal readonly record struct LabelCollisionResult(
        HashSet<long> AcceptedGroups,
        int CandidateLabelCount,
        int SuppressedLabelCount,
        int SuppressedGlyphCount);

    private struct LabelCollisionCandidate(
        long collisionGroup,
        int styleLayerOrder,
        double sortKey,
        long collisionFamily,
        int sequence,
        double left,
        double top,
        double right,
        double bottom)
    {
        internal long CollisionGroup { get; } = collisionGroup;
        internal int StyleLayerOrder { get; } = styleLayerOrder;
        internal double SortKey { get; set; } = sortKey;
        internal long CollisionFamily { get; } = collisionFamily;
        internal int Sequence { get; } = sequence;
        internal double Left { get; set; } = left;
        internal double Top { get; set; } = top;
        internal double Right { get; set; } = right;
        internal double Bottom { get; set; } = bottom;
        internal double CollisionPadding { get; set; }
        internal int GlyphCount { get; set; }
        internal bool AllowOverlap { get; set; } = true;
        internal bool IgnorePlacement { get; set; } = true;
    }

    private sealed class LabelCollisionCandidateComparer :
        IComparer<LabelCollisionCandidate>
    {
        internal static LabelCollisionCandidateComparer Instance { get; } = new();

        public int Compare(
            LabelCollisionCandidate x,
            LabelCollisionCandidate y)
        {
            int order = y.StyleLayerOrder.CompareTo(x.StyleLayerOrder);
            if (order != 0)
            {
                return order;
            }
            order = x.SortKey.CompareTo(y.SortKey);
            return order != 0
                ? order
                : x.Sequence.CompareTo(y.Sequence);
        }
    }

    private readonly record struct LabelCollisionRectangle(
        double Left,
        double Top,
        double Right,
        double Bottom,
        long CollisionFamily);

    private readonly record struct VectorTileDrawData(
        int StartIndex,
        int Count,
        double Opacity);

    private readonly record struct VectorBatchKey(
        long TextureId,
        VectorSymbolKind Kind,
        VectorTextPaint Paint,
        VectorIconPaint IconPaint,
        double Opacity);

    private readonly record struct PreparedVectorBatchKey(
        int StyleLayerOrder,
        VectorBatchKey Batch);

    private sealed record PreparedVectorSymbolBatch(
        int StyleLayerOrder,
        long TextureId,
        VectorSymbolKind Kind,
        VectorTextPaint Paint,
        VectorIconPaint IconPaint,
        double Opacity,
        IconInstance[] Instances,
        int InstanceCount,
        (long CollisionGroup, int LabelId, int PlacementIndex) TextDrawGroup,
        int DrawSequence);

    private sealed class PreparedVectorSymbolBatchComparer :
        IComparer<PreparedVectorSymbolBatch>
    {
        internal static PreparedVectorSymbolBatchComparer Instance { get; } =
            new();

        public int Compare(
            PreparedVectorSymbolBatch? x,
            PreparedVectorSymbolBatch? y)
        {
            if (ReferenceEquals(x, y))
            {
                return 0;
            }
            if (x is null)
            {
                return -1;
            }
            if (y is null)
            {
                return 1;
            }
            int styleOrder = x.StyleLayerOrder.CompareTo(y.StyleLayerOrder);
            return styleOrder != 0
                ? styleOrder
                : x.DrawSequence.CompareTo(y.DrawSequence);
        }
    }

    private sealed class PreparedVectorSymbolFrame(
        VectorSymbolRenderWorkspace workspace,
        VectorSymbolRenderCacheKey key,
        SymbolPanWindow panWindow,
        MapCamera.TileBounds bounds,
        PreparedVectorSymbolBatch[] batches,
        PreparedVectorSymbolBatch[] labels,
        List<LabelCollisionRectangle>? labelBounds,
        long version,
        VectorRenderResult renderResult) : IDisposable
    {
        internal VectorSymbolRenderCacheKey Key { get; } = key;
        internal SymbolPanWindow PanWindow { get; } = panWindow;
        internal PreparedVectorSymbolBatch[] Batches { get; } = batches;
        internal PreparedVectorSymbolBatch[] Labels { get; } = labels;
        internal List<LabelCollisionRectangle>? LabelBounds { get; } = labelBounds;
        internal long Version { get; } = version;
        internal VectorRenderResult RenderResult = renderResult;

        internal bool TryProject(VectorSymbolRenderCacheKey current, MapScene scene, out Vector2 pan)
        {
            pan = default;
            if (Key != (current with { Longitude = Key.Longitude, Latitude = Key.Latitude }) ||
                Math.Abs(current.Longitude - Key.Longitude) > 180 ||
                bounds != MapCamera.GetTileBounds(scene, scene.TileZoom, MapCamera.LabelCollisionMargin) ||
                !TryGetVectorPanOffset(Key.Longitude, Key.Latitude, current.Longitude, current.Latitude,
                    current.Zoom, current.Heading, current.ViewportWidth, current.ViewportHeight,
                    out double x, out double y) || !PanWindow.Allows(x, y))
                return false;
            pan = new((float)(2 * x / current.ViewportWidth), (float)(-2 * y / current.ViewportHeight));
            return true;
        }

        public void Dispose()
        {
            workspace.ReturnPreparedVectorBatches(Batches);
            workspace.ReturnPreparedVectorBatches(Labels);
            if (LabelBounds is not null)
            {
                LabelBounds.Clear();
                workspace.AvailableLabelBounds.Push(LabelBounds);
            }
        }
    }

    private sealed class WorkingVectorSymbolBatch
    {
        internal PreparedVectorBatchKey Key { get; private set; }
        internal List<IconInstance> Instances { get; } = [];
        internal int LinePlacementCount { get; private set; }

        internal void Add(IconInstance instance, bool isLinePlacement)
        {
            Instances.Add(instance);
            LinePlacementCount += isLinePlacement ? 1 : 0;
        }

        internal void Reset(PreparedVectorBatchKey key)
        {
            Key = key;
            Instances.Clear();
            LinePlacementCount = 0;
        }
    }

    private sealed class WorkingVectorSymbolBatchComparer :
        IComparer<WorkingVectorSymbolBatch>
    {
        internal static WorkingVectorSymbolBatchComparer Instance { get; } =
            new();

        public int Compare(
            WorkingVectorSymbolBatch? x,
            WorkingVectorSymbolBatch? y)
        {
            if (ReferenceEquals(x, y))
            {
                return 0;
            }
            if (x is null)
            {
                return -1;
            }
            if (y is null)
            {
                return 1;
            }
            int order = x.Key.StyleLayerOrder.CompareTo(
                y.Key.StyleLayerOrder);
            return order != 0
                ? order
                : ((int)x.Key.Batch.Kind).CompareTo((int)y.Key.Batch.Kind);
        }
    }

    private sealed class AccessibilityFeatureComparer :
        IComparer<MapAccessibilityFeature>
    {
        internal double Longitude { get; set; }
        internal double Latitude { get; set; }

        public int Compare(
            MapAccessibilityFeature? x,
            MapAccessibilityFeature? y)
        {
            if (ReferenceEquals(x, y))
            {
                return 0;
            }
            if (x is null)
            {
                return -1;
            }
            if (y is null)
            {
                return 1;
            }
            int order = y.StyleLayerOrder.CompareTo(x.StyleLayerOrder);
            if (order != 0)
            {
                return order;
            }
            order = y.Prominence.CompareTo(x.Prominence);
            if (order != 0)
            {
                return order;
            }
            double xDistance =
                Math.Abs(x.Longitude - Longitude) +
                Math.Abs(x.Latitude - Latitude);
            double yDistance =
                Math.Abs(y.Longitude - Longitude) +
                Math.Abs(y.Latitude - Latitude);
            return xDistance.CompareTo(yDistance);
        }
    }

    private readonly record struct VectorSymbolRenderCacheKey(
        LayerRenderSnapshot Layer,
        long SymbolRevision,
        long VectorTileVersion,
        long IconTextureVersion,
        int DeviceEpoch,
        long SceneVersion,
        int FallbackZoomSignature,
        double Longitude,
        double Latitude,
        double Zoom,
        double Heading,
        double Pitch,
        double ViewportWidth,
        double ViewportHeight,
        double TextScaleFactor,
        long HigherLabelVersion);

    private readonly record struct VectorAccessibilityCacheKey(
        long VectorTileVersion,
        long LayerRenderPlanVersion,
        long SourceStateSignature,
        int TileZoom,
        double Longitude,
        double Latitude,
        double Zoom,
        double Heading,
        double Pitch,
        double ViewportWidth,
        double ViewportHeight);

    private readonly record struct VectorSymbolWorkingMemoryStats(
        int InstanceBufferCount,
        int InstanceCapacity,
        int PlacementCapacity,
        int CollisionCapacity);

    internal sealed class VectorSymbolProjectionData
    {
        internal VectorSymbolProjectionData(IReadOnlyList<VectorTileSymbol> symbols)
        {
            Symbols = symbols;
            Dictionary<(long GroupId, int Order, VectorTilePoint[] Path, bool Closed), List<int>> groups = [];
            for (int index = 0; index < symbols.Count; index++)
            {
                VectorTileSymbol symbol = symbols[index];
                if (symbol.LinePoints is not { Length: >= 2 } path)
                    continue;
                var key = (symbol.SymbolGroupId >= 0 ? symbol.SymbolGroupId : symbol.LabelId,
                    symbol.StyleLayerOrder, path, symbol.IsClosedLine);
                if (!groups.TryGetValue(key, out List<int>? group))
                    groups.Add(key, group = []);
                group.Add(index);
            }
            LineGroups = new int[groups.Count][];
            int groupIndex = 0;
            foreach (List<int> group in groups.Values)
            {
                LineGroups[groupIndex++] = group.ToArray();
            }
            IndexBytes = LineGroups.Sum(group => (long)group.Length * sizeof(int));
            RetainedByteSize = 48 + (LineGroups.Length == 0 ? 0 :
                24 + (long)LineGroups.Length * IntPtr.Size + LineGroups.Length * 24L + IndexBytes);
        }

        internal IReadOnlyList<VectorTileSymbol> Symbols { get; }
        internal int[][] LineGroups { get; }
        internal long IndexBytes { get; }
        internal long RetainedByteSize { get; }
    }

    internal sealed class VectorSymbolProjectionWorkspace
    {
        internal SymbolPanWindow PanWindow;
        internal HashSet<(long GroupId, int StyleLayerOrder)> VisiblePointGroups { get; } = [];
        internal List<VectorSymbolPlacement> Candidate { get; } = [];

        internal void ReleaseRetainedMemory()
        {
            VisiblePointGroups.Clear();
            VisiblePointGroups.TrimExcess();
            Candidate.Clear();
            Candidate.TrimExcess();
        }
    }

    private sealed class VectorSymbolRenderWorkspace
    {
        private readonly Stack<List<LabelCollisionRectangle>>
            _availableCollisionCells = [];
        private readonly Stack<WorkingVectorSymbolBatch>
            _availableWorkingBatches = [];
        private readonly Dictionary<int, Stack<IconInstance[]>>
            _availableInstanceBuffers = [];

        internal List<VectorTileDrawData> DrawTiles { get; } = [];
        internal VectorSymbolProjectionWorkspace Projection { get; } = new();
        internal List<VectorSymbolPlacement> Placements { get; } = [];
        internal List<VectorSymbolPlacement> DrawablePlacements { get; } = [];
        internal List<VectorSymbolPlacement> LabelPlacements { get; } = [];
        internal HashSet<long> IconFamilies { get; } = [];
        internal Stack<List<LabelCollisionRectangle>> AvailableLabelBounds { get; } = [];
        internal bool IsStandalone(in VectorSymbolPlacement placement) =>
            placement.Kind == VectorSymbolKind.Text && !IconFamilies.Contains(placement.CollisionFamily);
        internal HashSet<long> IncompleteLabelGroups { get; } = [];
        internal Dictionary<long, long> ReadyTimestamps { get; } = [];
        internal HashSet<long> FadingGroups { get; } = [];
        internal HashSet<(long SymbolGroupId, int PlacementIndex)>
            SplitCollisionGroups { get; } = [];
        internal Dictionary<
            (long SymbolGroupId, int PlacementIndex, int Component),
            long> CollisionGroups { get; } = [];
        internal Dictionary<(long SymbolGroupId, int PlacementIndex), long>
            CollisionFamilies { get; } = [];
        internal List<LabelCollisionCandidate> CollisionCandidates { get; } = [];
        internal Dictionary<long, int> CollisionCandidateIndexes { get; } = [];
        internal HashSet<long> AcceptedCollisionGroups { get; } = [];
        internal Dictionary<long, List<LabelCollisionRectangle>>
            OccupiedCollisionCells { get; } = [];
        internal Dictionary<PreparedVectorBatchKey, int>
            WorkingBatchIndexes { get; } = [];
        internal List<WorkingVectorSymbolBatch> WorkingBatches { get; } = [];
        internal HashSet<int> OrderSensitiveLayers { get; } = [];
        internal List<VectorSymbolPlacement> OrderSensitivePlacements { get; } =
            [];
        internal int SuppressedGlyphCount { get; set; }

        internal void ResetFrame()
        {
            DrawTiles.Clear();
            Placements.Clear();
            DrawablePlacements.Clear();
            LabelPlacements.Clear();
            IncompleteLabelGroups.Clear();
        }

        internal void ResetBatches()
        {
            WorkingBatchIndexes.Clear();
            foreach (WorkingVectorSymbolBatch batch in WorkingBatches)
            {
                _availableWorkingBatches.Push(batch);
            }
            WorkingBatches.Clear();
            OrderSensitiveLayers.Clear();
            OrderSensitivePlacements.Clear();
        }

        internal WorkingVectorSymbolBatch RentWorkingBatch(
            PreparedVectorBatchKey key)
        {
            WorkingVectorSymbolBatch batch =
                _availableWorkingBatches.TryPop(
                    out WorkingVectorSymbolBatch? available)
                    ? available
                    : new WorkingVectorSymbolBatch();
            batch.Reset(key);
            return batch;
        }

        internal void ClearOccupiedCollisionCells()
        {
            foreach (List<LabelCollisionRectangle> cell in
                OccupiedCollisionCells.Values)
            {
                cell.Clear();
                _availableCollisionCells.Push(cell);
            }
            OccupiedCollisionCells.Clear();
        }

        internal List<LabelCollisionRectangle> RentCollisionCell() =>
            _availableCollisionCells.TryPop(out List<LabelCollisionRectangle>? cell)
                ? cell
                : [];

        internal IconInstance[] RentInstanceBuffer(int minimumLength)
        {
            int length = (int)BitOperations.RoundUpToPowerOf2(
                checked((uint)Math.Max(minimumLength, 16)));
            if (_availableInstanceBuffers.TryGetValue(
                    length,
                    out Stack<IconInstance[]>? buffers) &&
                buffers.TryPop(out IconInstance[]? buffer))
            {
                return buffer;
            }
            return new IconInstance[length];
        }

        internal void ReturnPreparedVectorBatches(
            PreparedVectorSymbolBatch[] batches)
        {
            foreach (PreparedVectorSymbolBatch batch in batches)
            {
                int length = batch.Instances.Length;
                if (!_availableInstanceBuffers.TryGetValue(
                        length,
                        out Stack<IconInstance[]>? buffers))
                {
                    buffers = [];
                    _availableInstanceBuffers.Add(length, buffers);
                }
                buffers.Push(batch.Instances);
            }
        }

        internal VectorSymbolWorkingMemoryStats GetRetainedMemoryStats()
        {
            int instanceBufferCount = 0;
            int instanceCapacity = 0;
            foreach (Stack<IconInstance[]> buffers in
                _availableInstanceBuffers.Values)
            {
                instanceBufferCount += buffers.Count;
                foreach (IconInstance[] buffer in buffers)
                {
                    instanceCapacity += buffer.Length;
                }
            }
            foreach (WorkingVectorSymbolBatch batch in WorkingBatches)
            {
                instanceCapacity += batch.Instances.Capacity;
            }
            foreach (WorkingVectorSymbolBatch batch in _availableWorkingBatches)
            {
                instanceCapacity += batch.Instances.Capacity;
            }
            return new VectorSymbolWorkingMemoryStats(
                instanceBufferCount,
                instanceCapacity,
                Placements.Capacity +
                    DrawablePlacements.Capacity +
                    LabelPlacements.Capacity +
                    OrderSensitivePlacements.Capacity +
                    Projection.Candidate.Capacity,
                CollisionCandidates.Capacity +
                    CollisionCandidateIndexes.Count +
                    AcceptedCollisionGroups.Count +
                    OccupiedCollisionCells.Count +
                    Projection.VisiblePointGroups.Count);
        }

        internal void ReleaseRetainedMemory()
        {
            Projection.ReleaseRetainedMemory();
            foreach (WorkingVectorSymbolBatch batch in WorkingBatches)
            {
                batch.Instances.Clear();
                batch.Instances.TrimExcess();
            }
            foreach (WorkingVectorSymbolBatch batch in _availableWorkingBatches)
            {
                batch.Instances.Clear();
                batch.Instances.TrimExcess();
            }
            foreach (List<LabelCollisionRectangle> cell in
                OccupiedCollisionCells.Values)
            {
                cell.Clear();
                cell.TrimExcess();
            }
            foreach (List<LabelCollisionRectangle> cell in
                _availableCollisionCells)
            {
                cell.Clear();
                cell.TrimExcess();
            }

            DrawTiles.Clear();
            DrawTiles.TrimExcess();
            Placements.Clear();
            Placements.TrimExcess();
            DrawablePlacements.Clear();
            DrawablePlacements.TrimExcess();
            LabelPlacements.Clear();
            LabelPlacements.TrimExcess();
            IconFamilies.Clear();
            IconFamilies.TrimExcess();
            AvailableLabelBounds.Clear();
            AvailableLabelBounds.TrimExcess();
            CollisionCandidates.Clear();
            CollisionCandidates.TrimExcess();
            OrderSensitivePlacements.Clear();
            OrderSensitivePlacements.TrimExcess();
            WorkingBatches.Clear();
            WorkingBatches.TrimExcess();
            _availableWorkingBatches.Clear();
            _availableWorkingBatches.TrimExcess();
            _availableCollisionCells.Clear();
            _availableCollisionCells.TrimExcess();
            _availableInstanceBuffers.Clear();
            _availableInstanceBuffers.TrimExcess();
            IncompleteLabelGroups.Clear();
            IncompleteLabelGroups.TrimExcess();
            ReadyTimestamps.Clear();
            ReadyTimestamps.TrimExcess();
            FadingGroups.Clear();
            FadingGroups.TrimExcess();
            SplitCollisionGroups.Clear();
            SplitCollisionGroups.TrimExcess();
            CollisionGroups.Clear();
            CollisionGroups.TrimExcess();
            CollisionFamilies.Clear();
            CollisionFamilies.TrimExcess();
            CollisionCandidateIndexes.Clear();
            CollisionCandidateIndexes.TrimExcess();
            AcceptedCollisionGroups.Clear();
            AcceptedCollisionGroups.TrimExcess();
            OccupiedCollisionCells.Clear();
            OccupiedCollisionCells.TrimExcess();
            WorkingBatchIndexes.Clear();
            WorkingBatchIndexes.TrimExcess();
            OrderSensitiveLayers.Clear();
            OrderSensitiveLayers.TrimExcess();
        }
    }

    private readonly record struct QueuedVectorTile(
        VectorTileData Tile,
        long Reservation);
}
