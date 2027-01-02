using System.Diagnostics.Tracing;
using System.Diagnostics.CodeAnalysis;

namespace WinUIEx.Maps.Rendering.Diagnostics;

/// <summary>
/// Defines the stable ETW schema for map-control lifecycle, rendering, cache, and pipeline
/// diagnostics.
/// </summary>
/// <remarks>
/// <para>
/// UI, manager-worker, upload, render, and thread-pool paths all write through the single
/// process-wide <see cref="Log"/> instance. Event methods preserve fixed identifiers,
/// levels, keywords, tasks, and start/stop opcodes so a trace can correlate snapshot
/// publication, generations, cancellation, queue pressure, device epochs, cache activity,
/// drawing, and disposal without changing synchronization or ownership.
/// </para>
/// <para>
/// High-frequency and expensive events are level/keyword guarded at the call site or inside
/// the event method. Per-item diagnostics are reserved for failures; normal operation uses
/// durations and aggregate counts so tracing does not become part of the render critical
/// path.
/// </para>
/// Event payloads are intentionally limited to identifiers, dimensions, coordinates,
/// categories, durations, and aggregate counts. Callers must never pass credentials, request
/// URLs, response bodies, or pixel data through string fields.
/// </remarks>
[EventSource(Name = ProviderName)]
internal sealed class MapControlEventSource : EventSource
{
    internal const string ProviderName = "WinUIEx-Maps-Rendering";
    internal static readonly MapControlEventSource Log = new();

    /// <summary>
    /// Defines stable ETW keyword bits used to select lifecycle, device, camera, tile, cache,
    /// icon, error, and custom-source diagnostics.
    /// </summary>
    public static class Keywords
    {
        public const EventKeywords Lifecycle = (EventKeywords)0x1;
        public const EventKeywords Device = (EventKeywords)0x2;
        public const EventKeywords Camera = (EventKeywords)0x4;
        public const EventKeywords Tiles = (EventKeywords)0x8;
        public const EventKeywords Cache = (EventKeywords)0x10;
        public const EventKeywords Icons = (EventKeywords)0x20;
        public const EventKeywords Errors = (EventKeywords)0x40;
        public const EventKeywords CustomTiles = (EventKeywords)0x80;
        public const EventKeywords VectorTiles = (EventKeywords)0x100;
        public const EventKeywords Accessibility = (EventKeywords)0x200;
        public const EventKeywords Frames = (EventKeywords)0x400;
    }

    /// <summary>
    /// Defines stable ETW task identifiers that group events by control, device, camera,
    /// request, upload, cache, icon, and custom-tile workflow.
    /// </summary>
    public static class Tasks
    {
        public const EventTask Control = (EventTask)1;
        public const EventTask Device = (EventTask)2;
        public const EventTask Camera = (EventTask)3;
        public const EventTask TileWave = (EventTask)4;
        public const EventTask TileRequest = (EventTask)5;
        public const EventTask TileUpload = (EventTask)6;
        public const EventTask Cache = (EventTask)7;
        public const EventTask Icons = (EventTask)8;
        public const EventTask CustomTiles = (EventTask)9;
        public const EventTask VectorTiles = (EventTask)10;
        public const EventTask Accessibility = (EventTask)11;
        public const EventTask Frame = (EventTask)12;
    }

    /// <summary>
    /// Initializes the process-wide event provider while preventing additional instances.
    /// </summary>
    private MapControlEventSource()
    {
    }

    /// <summary>Reports a cadence-driven overlay refresh without source identities or service data.</summary>
    [Event(87, Level = EventLevel.Informational, Keywords = Keywords.Tiles, Task = Tasks.TileRequest)]
    public void AzureOverlayRefresh(int trafficLayers, int radarLayers, int infraredLayers)
    {
        if (IsEnabled(EventLevel.Informational, Keywords.Tiles))
            WriteEvent(87, trafficLayers, radarLayers, infraredLayers);
    }

    [Event(88, Level = EventLevel.Verbose, Keywords = Keywords.Tiles | Keywords.VectorTiles)]
    public void VectorLineComposite(int sourceCount, int width, int height, int samples, double opacity, long retainedBytes)
    {
        if (IsEnabled(EventLevel.Verbose, Keywords.Tiles | Keywords.VectorTiles))
            WriteEvent(88, sourceCount, width, height, samples, opacity, retainedBytes);
    }

    /// <summary>Reports aggregate decoded glyph-range cache trimming without font content.</summary>
    [Event(89, Level = EventLevel.Informational, Keywords = Keywords.Tiles | Keywords.VectorTiles, Task = Tasks.VectorTiles)]
    public void VectorGlyphRangeCacheTrimmed(
        int evictedCount,
        long evictedBytes,
        int remainingCount,
        long remainingBytes)
    {
        if (IsEnabled(EventLevel.Informational, Keywords.Tiles | Keywords.VectorTiles))
            WriteEvent(89, evictedCount, evictedBytes, remainingCount, remainingBytes);
    }

    /// <summary>Reports process-wide native geometry scratch allocation and release totals.</summary>
    [Event(90, Level = EventLevel.Verbose, Keywords = Keywords.Frames)]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "The fixed event payload contains only Int64 primitives.")]
    public unsafe void GeometryScratchMemory(
        long rendererId, long frameId, long allocatedBytes, long releasedBytes)
    {
        if (!IsEnabled(EventLevel.Verbose, Keywords.Frames))
            return;
        EventData* data = stackalloc EventData[4];
        data[0] = new() { DataPointer = (IntPtr)(&rendererId), Size = sizeof(long) };
        data[1] = new() { DataPointer = (IntPtr)(&frameId), Size = sizeof(long) };
        data[2] = new() { DataPointer = (IntPtr)(&allocatedBytes), Size = sizeof(long) };
        data[3] = new() { DataPointer = (IntPtr)(&releasedBytes), Size = sizeof(long) };
        WriteEventCore(90, 4, data);
    }

    /// <summary>
    /// Reports bounded pending geometry reuse without tile or source identity.
    /// </summary>
    [Event(91, Level = EventLevel.Verbose, Keywords = Keywords.VectorTiles)]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "The fixed event payload contains only Int32 and Int64 primitives.")]
    public unsafe void VectorPendingGeometry(int geometryKind, int reused, int retained, long retainedBytes)
    {
        if (!IsEnabled(EventLevel.Verbose, Keywords.VectorTiles))
            return;
        EventData* data = stackalloc EventData[4];
        data[0] = new() { DataPointer = (IntPtr)(&geometryKind), Size = sizeof(int) };
        data[1] = new() { DataPointer = (IntPtr)(&reused), Size = sizeof(int) };
        data[2] = new() { DataPointer = (IntPtr)(&retained), Size = sizeof(int) };
        data[3] = new() { DataPointer = (IntPtr)(&retainedBytes), Size = sizeof(long) };
        WriteEventCore(91, 4, data);
    }

    /// <summary>
    /// Reports the CPU budget estimate separately from pending immutable GPU buffers.
    /// </summary>
    [Event(92, Level = EventLevel.Verbose, Keywords = Keywords.Frames)]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "The fixed event payload contains only Int32 and Int64 primitives.")]
    public unsafe void VectorCacheOwnership(long rendererId, long frameId,
        long featureBytes, long derivedBytes, long pendingGeometryBytes, int tileCount)
    {
        if (!IsEnabled(EventLevel.Verbose, Keywords.Frames))
            return;
        EventData* data = stackalloc EventData[6];
        data[0] = new() { DataPointer = (IntPtr)(&rendererId), Size = sizeof(long) };
        data[1] = new() { DataPointer = (IntPtr)(&frameId), Size = sizeof(long) };
        data[2] = new() { DataPointer = (IntPtr)(&featureBytes), Size = sizeof(long) };
        data[3] = new() { DataPointer = (IntPtr)(&derivedBytes), Size = sizeof(long) };
        data[4] = new() { DataPointer = (IntPtr)(&pendingGeometryBytes), Size = sizeof(long) };
        data[5] = new() { DataPointer = (IntPtr)(&tileCount), Size = sizeof(int) };
        WriteEventCore(92, 6, data);
    }

    /// <summary>
    /// Reports cumulative offscreen dash spans skipped without changing visible phase.
    /// </summary>
    [Event(93, Level = EventLevel.Verbose, Keywords = Keywords.Frames)]
    public void VectorDashWork(long rendererId, long frameId, long skippedSpans)
    {
        if (IsEnabled(EventLevel.Verbose, Keywords.Frames))
            WriteEvent(93, rendererId, frameId, skippedSpans);
    }

    [Event(94, Level = EventLevel.Verbose, Keywords = Keywords.VectorTiles | Keywords.Device)]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "The fixed event payload contains only Int32 and Int64 primitives.")]
    public unsafe void VectorExtrusionRenderBatch(int triangles, int draws, int evaluationFailures, long meshBytes, long targetBytes)
    {
        if (!IsEnabled(EventLevel.Verbose, Keywords.VectorTiles | Keywords.Device))
            return;
        EventData* data = stackalloc EventData[5];
        data[0] = new() { DataPointer = (IntPtr)(&triangles), Size = sizeof(int) };
        data[1] = new() { DataPointer = (IntPtr)(&draws), Size = sizeof(int) };
        data[2] = new() { DataPointer = (IntPtr)(&evaluationFailures), Size = sizeof(int) };
        data[3] = new() { DataPointer = (IntPtr)(&meshBytes), Size = sizeof(long) };
        data[4] = new() { DataPointer = (IntPtr)(&targetBytes), Size = sizeof(long) };
        WriteEventCore(94, 5, data);
    }

    [Event(95, Level = EventLevel.Error, Keywords = Keywords.VectorTiles | Keywords.Errors)]
    public void VectorExtrusionPreparationFailed(string exceptionType)
    {
        if (IsEnabled(EventLevel.Error, Keywords.VectorTiles | Keywords.Errors))
            WriteEvent(95, exceptionType);
    }

    /// <summary>
    /// Records creation of a map control instance.
    /// </summary>
    [Event(1, Level = EventLevel.Informational, Keywords = Keywords.Lifecycle, Task = Tasks.Control)]
    public void ControlCreated() => WriteEvent(1);

    /// <summary>
    /// Records that a map control entered the loaded visual tree.
    /// </summary>
    [Event(2, Level = EventLevel.Informational, Keywords = Keywords.Lifecycle, Task = Tasks.Control)]
    public void ControlLoaded() => WriteEvent(2);

    /// <summary>
    /// Records that a map control left the loaded visual tree.
    /// </summary>
    [Event(3, Level = EventLevel.Informational, Keywords = Keywords.Lifecycle, Task = Tasks.Control)]
    public void ControlUnloaded() => WriteEvent(3);

    /// <summary>
    /// Retains the former control-disposal event ID for schema compatibility.
    /// </summary>
    /// <remarks>MapControl no longer has a terminal disposed state, so this event is not emitted.</remarks>
    [Event(4, Level = EventLevel.Informational, Keywords = Keywords.Lifecycle, Task = Tasks.Control)]
    public void ControlDisposed() => WriteEvent(4);

    /// <summary>
    /// Starts a paired event for device-resource creation at a renderer surface size.
    /// </summary>
    [Event(
        5,
        Level = EventLevel.Informational,
        Keywords = Keywords.Device,
        Task = Tasks.Device,
        Opcode = EventOpcode.Start)]
    public void DeviceResourcesCreateStart(string rendererType, int width, int height)
    {
        if (IsEnabled(EventLevel.Informational, Keywords.Device))
        {
            WriteEvent(5, rendererType ?? string.Empty, width, height);
        }
    }

    /// <summary>
    /// Stops the device-resource creation event with elapsed time and success state.
    /// </summary>
    [Event(
        6,
        Level = EventLevel.Informational,
        Keywords = Keywords.Device,
        Task = Tasks.Device,
        Opcode = EventOpcode.Stop)]
    public void DeviceResourcesCreateStop(
        string rendererType,
        double durationMilliseconds,
        bool succeeded)
    {
        if (IsEnabled(EventLevel.Informational, Keywords.Device))
        {
            WriteEvent(6, rendererType ?? string.Empty, durationMilliseconds, succeeded);
        }
    }

    /// <summary>
    /// Records release of renderer device resources and the texture counts they owned.
    /// </summary>
    [Event(7, Level = EventLevel.Informational, Keywords = Keywords.Device, Task = Tasks.Device)]
    public void DeviceResourcesReleased(string rendererType, int tileTextures, int iconTextures)
    {
        if (IsEnabled(EventLevel.Informational, Keywords.Device))
        {
            WriteEvent(7, rendererType ?? string.Empty, tileTextures, iconTextures);
        }
    }

    /// <summary>
    /// Records sanitized renderer operation, exception type, and HRESULT metadata.
    /// </summary>
    [Event(
        8,
        Level = EventLevel.Error,
        Keywords = Keywords.Device | Keywords.Errors,
        Task = Tasks.Device)]
    public void RendererFailure(string operation, string exceptionType, int hresult)
    {
        if (IsEnabled(EventLevel.Error, Keywords.Device | Keywords.Errors))
        {
            WriteEvent(8, operation ?? string.Empty, exceptionType ?? string.Empty, hresult);
        }
    }

    /// <summary>
    /// Records a rate-limited camera target and whether zoom anchoring is active.
    /// </summary>
    [Event(9, Level = EventLevel.Informational, Keywords = Keywords.Camera, Task = Tasks.Camera)]
    public void CameraTargetChanged(
        double longitude,
        double latitude,
        double zoom,
        double viewportWidth,
        double viewportHeight,
        bool hasZoomAnchor)
    {
        if (IsEnabled(EventLevel.Informational, Keywords.Camera))
        {
            WriteEvent(
                9,
                longitude,
                latitude,
                zoom,
                viewportWidth,
                viewportHeight,
                hasZoomAnchor);
        }
    }

    /// <summary>
    /// Records verbose camera-scene state and its aggregate required-tile count.
    /// </summary>
    [Event(10, Level = EventLevel.Verbose, Keywords = Keywords.Camera, Task = Tasks.Camera)]
    public void SceneChanged(
        int tileZoom,
        int requiredTileCount,
        double longitude,
        double latitude,
        double zoom)
    {
        if (IsEnabled(EventLevel.Verbose, Keywords.Camera))
        {
            WriteEvent(10, tileZoom, requiredTileCount, longitude, latitude, zoom);
        }
    }

    /// <summary>
    /// Starts a paired Azure tile wave with generation, scene, cache, and batch metadata.
    /// </summary>
    [Event(
        11,
        Level = EventLevel.Informational,
        Keywords = Keywords.Tiles,
        Task = Tasks.TileWave,
        Opcode = EventOpcode.Start)]
    public void TileWaveStart(
        long generation,
        long sceneVersion,
        int style,
        int tileZoom,
        int requiredCount,
        int cacheHitCount,
        int pendingCount,
        int batchCount)
    {
        if (IsEnabled(EventLevel.Informational, Keywords.Tiles))
        {
            WriteEvent(
                11,
                generation,
                sceneVersion,
                style,
                tileZoom,
                requiredCount,
                cacheHitCount,
                pendingCount,
                batchCount);
        }
    }

    /// <summary>
    /// Stops an Azure tile wave with duration and aggregate outcome counts.
    /// </summary>
    [Event(
        12,
        Level = EventLevel.Informational,
        Keywords = Keywords.Tiles,
        Task = Tasks.TileWave,
        Opcode = EventOpcode.Stop)]
    public void TileWaveStop(
        long generation,
        long sceneVersion,
        double durationMilliseconds,
        int completedCount,
        int failedCount,
        int canceledCount,
        int remainingCount)
    {
        if (IsEnabled(EventLevel.Informational, Keywords.Tiles))
        {
            WriteEvent(
                12,
                generation,
                sceneVersion,
                durationMilliseconds,
                completedCount,
                failedCount,
                canceledCount,
                remainingCount);
        }
    }

    /// <summary>
    /// Records a failed Azure tile request using coordinates and sanitized failure
    /// categories, without request URLs or credentials.
    /// </summary>
    [Event(
        13,
        Level = EventLevel.Error,
        Keywords = Keywords.Tiles | Keywords.Errors,
        Task = Tasks.TileRequest)]
    public void TileRequestFailed(
        int zoom,
        int x,
        int y,
        int style,
        long generation,
        int statusCode,
        string failureKind,
        string exceptionType)
    {
        if (IsEnabled(EventLevel.Error, Keywords.Tiles | Keywords.Errors))
        {
            WriteEvent(
                13,
                zoom,
                x,
                y,
                style,
                generation,
                statusCode,
                failureKind ?? string.Empty,
                exceptionType ?? string.Empty);
        }
    }

    /// <summary>
    /// Records a failed attribution request using style, zoom, status, and sanitized failure
    /// categories.
    /// </summary>
    [Event(
        14,
        Level = EventLevel.Error,
        Keywords = Keywords.Tiles | Keywords.Errors,
        Task = Tasks.TileRequest)]
    public void AttributionRequestFailed(
        int style,
        int zoom,
        int statusCode,
        string failureKind,
        string exceptionType)
    {
        if (IsEnabled(EventLevel.Error, Keywords.Tiles | Keywords.Errors))
        {
            WriteEvent(
                14,
                style,
                zoom,
                statusCode,
                failureKind ?? string.Empty,
                exceptionType ?? string.Empty);
        }
    }

    /// <summary>
    /// Records cancellation of a tile generation with a fixed lifecycle reason.
    /// </summary>
    [Event(
        15,
        Level = EventLevel.Informational,
        Keywords = Keywords.Tiles,
        Task = Tasks.TileRequest)]
    public void TileRequestsCanceled(long generation, string reason)
    {
        if (IsEnabled(EventLevel.Informational, Keywords.Tiles))
        {
            WriteEvent(15, generation, reason ?? string.Empty);
        }
    }

    /// <summary>
    /// Records a GPU upload failure for a tile using operation and exception metadata only.
    /// </summary>
    [Event(
        16,
        Level = EventLevel.Error,
        Keywords = Keywords.Tiles | Keywords.Device | Keywords.Errors,
        Task = Tasks.TileUpload)]
    public void TileUploadFailed(
        int zoom,
        int x,
        int y,
        long generation,
        string operation,
        string exceptionType,
        int hresult)
    {
        if (IsEnabled(
            EventLevel.Error,
            Keywords.Tiles | Keywords.Device | Keywords.Errors))
        {
            WriteEvent(
                16,
                zoom,
                x,
                y,
                generation,
                operation ?? string.Empty,
                exceptionType ?? string.Empty,
                hresult);
        }
    }

    /// <summary>
    /// Records aggregate raster upload outcomes and processing duration.
    /// </summary>
    [Event(
        17,
        Level = EventLevel.Informational,
        Keywords = Keywords.Tiles | Keywords.Device,
        Task = Tasks.TileUpload)]
    public void TileUploadSummary(
        int uploadedCount,
        int droppedCount,
        int failedCount,
        double durationMilliseconds)
    {
        if (IsEnabled(EventLevel.Informational, Keywords.Tiles | Keywords.Device))
        {
            WriteEvent(17, uploadedCount, droppedCount, failedCount, durationMilliseconds);
        }
    }

    /// <summary>
    /// Records aggregate required, hit, pending-deduplicated, and missing tile counts.
    /// </summary>
    [Event(18, Level = EventLevel.Informational, Keywords = Keywords.Cache, Task = Tasks.Cache)]
    public void TileCacheLookupSummary(
        int requiredCount,
        int hitCount,
        int pendingDedupCount,
        int missCount)
    {
        if (IsEnabled(EventLevel.Informational, Keywords.Cache))
        {
            WriteEvent(18, requiredCount, hitCount, pendingDedupCount, missCount);
        }
    }

    /// <summary>
    /// Records raster cache size when it exceeds its byte budget.
    /// </summary>
    [Event(19, Level = EventLevel.Warning, Keywords = Keywords.Cache, Task = Tasks.Cache)]
    public void TileCachePressure(long cacheBytes, long budgetBytes, int entryCount)
    {
        if (IsEnabled(EventLevel.Warning, Keywords.Cache))
        {
            WriteEvent(19, cacheBytes, budgetBytes, entryCount);
        }
    }

    /// <summary>
    /// Records aggregate raster cache eviction count and byte totals.
    /// </summary>
    [Event(20, Level = EventLevel.Informational, Keywords = Keywords.Cache, Task = Tasks.Cache)]
    public void TileCacheEvicted(int entryCount, long bytesEvicted, long remainingBytes)
    {
        if (IsEnabled(EventLevel.Informational, Keywords.Cache))
        {
            WriteEvent(20, entryCount, bytesEvicted, remainingBytes);
        }
    }

    /// <summary>
    /// Records aggregate icon instances and textures in a published snapshot.
    /// </summary>
    [Event(21, Level = EventLevel.Informational, Keywords = Keywords.Icons, Task = Tasks.Icons)]
    public void IconSnapshotPublished(int instanceCount, int textureCount)
    {
        if (IsEnabled(EventLevel.Informational, Keywords.Icons))
        {
            WriteEvent(21, instanceCount, textureCount);
        }
    }

    /// <summary>
    /// Records aggregate element and instance counts for an incremental icon publication.
    /// </summary>
    [Event(22, Level = EventLevel.Informational, Keywords = Keywords.Icons, Task = Tasks.Icons)]
    public void IconUpdatesPublished(int changedElementCount, int instanceUpdateCount)
    {
        if (IsEnabled(EventLevel.Informational, Keywords.Icons))
        {
            WriteEvent(22, changedElementCount, instanceUpdateCount);
        }
    }

    /// <summary>
    /// Records icon rasterization failure metadata without capturing visual or pixel content.
    /// </summary>
    [Event(
        23,
        Level = EventLevel.Error,
        Keywords = Keywords.Icons | Keywords.Errors,
        Task = Tasks.Icons)]
    public void IconRasterizationFailed(long textureId, string exceptionType, int hresult)
    {
        if (IsEnabled(EventLevel.Error, Keywords.Icons | Keywords.Errors))
        {
            WriteEvent(
                23,
                textureId,
                exceptionType ?? string.Empty,
                hresult);
        }
    }

    /// <summary>
    /// Records icon texture upload failure metadata and dimensions without pixel data.
    /// </summary>
    [Event(
        24,
        Level = EventLevel.Error,
        Keywords = Keywords.Icons | Keywords.Device | Keywords.Errors,
        Task = Tasks.Icons)]
    public void IconTextureUploadFailed(
        long textureId,
        int width,
        int height,
        string exceptionType,
        int hresult)
    {
        if (IsEnabled(
            EventLevel.Error,
            Keywords.Icons | Keywords.Device | Keywords.Errors))
        {
            WriteEvent(
                24,
                textureId,
                width,
                height,
                exceptionType ?? string.Empty,
                hresult);
        }
    }

    /// <summary>
    /// Records aggregate icon texture uploads, replacements, and removals.
    /// </summary>
    [Event(25, Level = EventLevel.Informational, Keywords = Keywords.Icons, Task = Tasks.Icons)]
    public void IconTextureUploadSummary(
        int uploadedCount,
        int replacedCount,
        int removedCount)
    {
        if (IsEnabled(EventLevel.Informational, Keywords.Icons))
        {
            WriteEvent(25, uploadedCount, replacedCount, removedCount);
        }
    }

    /// <summary>
    /// Records verbose aggregate culling, texture batching, and draw-call counts for icons.
    /// </summary>
    [Event(26, Level = EventLevel.Verbose, Keywords = Keywords.Icons, Task = Tasks.Icons)]
    public void IconRenderBatch(
        int visibleInstanceCount,
        int drawableInstanceCount,
        int textureBatchCount,
        int drawCallCount)
    {
        if (IsEnabled(EventLevel.Verbose, Keywords.Icons))
        {
            WriteEvent(
                26,
                visibleInstanceCount,
                drawableInstanceCount,
                textureBatchCount,
                drawCallCount);
        }
    }

    /// <summary>
    /// Records rendering suspension with a fixed control-lifecycle reason.
    /// </summary>
    [Event(27, Level = EventLevel.Informational, Keywords = Keywords.Lifecycle, Task = Tasks.Control)]
    public void RenderingSuspended(string reason)
    {
        if (IsEnabled(EventLevel.Informational, Keywords.Lifecycle))
        {
            WriteEvent(27, reason ?? string.Empty);
        }
    }

    /// <summary>
    /// Records rendering resumption with a fixed control-lifecycle reason.
    /// </summary>
    [Event(28, Level = EventLevel.Informational, Keywords = Keywords.Lifecycle, Task = Tasks.Control)]
    public void RenderingResumed(string reason)
    {
        if (IsEnabled(EventLevel.Informational, Keywords.Lifecycle))
        {
            WriteEvent(28, reason ?? string.Empty);
        }
    }

    /// <summary>
    /// Records sanitized control-operation failure metadata.
    /// </summary>
    [Event(
        29,
        Level = EventLevel.Error,
        Keywords = Keywords.Lifecycle | Keywords.Errors,
        Task = Tasks.Control)]
    public void ControlFailure(string operation, string exceptionType, int hresult)
    {
        if (IsEnabled(EventLevel.Error, Keywords.Lifecycle | Keywords.Errors))
        {
            WriteEvent(
                29,
                operation ?? string.Empty,
                exceptionType ?? string.Empty,
                hresult);
        }
    }

    /// <summary>
    /// Records activation of a raster generation, including source zoom and cache-retention
    /// state.
    /// </summary>
    [Event(30, Level = EventLevel.Informational, Keywords = Keywords.Tiles, Task = Tasks.TileRequest)]
    public void TileSetActivated(
        long generation,
        int tileZoom,
        bool clearedExistingTiles,
        int retainedTileCount)
    {
        if (IsEnabled(EventLevel.Informational, Keywords.Tiles))
        {
            WriteEvent(30, generation, tileZoom, clearedExistingTiles, retainedTileCount);
        }
    }

    /// <summary>
    /// Records aggregate accepted, stale, and duplicate render-thread upload commits.
    /// </summary>
    [Event(
        31,
        Level = EventLevel.Informational,
        Keywords = Keywords.Tiles | Keywords.Device,
        Task = Tasks.TileUpload)]
    public void TileUploadCommitSummary(
        int acceptedCount,
        int staleDroppedCount,
        int duplicateDroppedCount)
    {
        if (IsEnabled(EventLevel.Informational, Keywords.Tiles | Keywords.Device))
        {
            WriteEvent(31, acceptedCount, staleDroppedCount, duplicateDroppedCount);
        }
    }

    /// <summary>
    /// Records a fixed layer operation and aggregate layer and element counts.
    /// </summary>
    [Event(32, Level = EventLevel.Informational, Keywords = Keywords.Icons, Task = Tasks.Icons)]
    public void LayersChanged(
        string operation,
        int layerCount,
        int mapElementsLayerCount,
        int elementCount)
    {
        if (IsEnabled(EventLevel.Informational, Keywords.Icons))
        {
            WriteEvent(
                32,
                operation ?? string.Empty,
                layerCount,
                mapElementsLayerCount,
                elementCount);
        }
    }

    /// <summary>
    /// Records non-sensitive custom tile configuration shape without template URLs or
    /// subdomains.
    /// </summary>
    [Event(33, Level = EventLevel.Informational, Keywords = Keywords.CustomTiles, Task = Tasks.CustomTiles)]
    public void CustomTileLayerConfigured(
        bool added,
        int tileSize,
        int minimumSourceZoom,
        int maximumSourceZoom,
        bool isTms)
    {
        if (IsEnabled(EventLevel.Informational, Keywords.CustomTiles))
        {
            WriteEvent(33, added, tileSize, minimumSourceZoom, maximumSourceZoom, isTms);
        }
    }

    /// <summary>
    /// Records removal of a custom tile layer without source configuration.
    /// </summary>
    [Event(34, Level = EventLevel.Informational, Keywords = Keywords.CustomTiles, Task = Tasks.CustomTiles)]
    public void CustomTileLayerRemoved()
    {
        if (IsEnabled(EventLevel.Informational, Keywords.CustomTiles))
        {
            WriteEvent(34);
        }
    }

    /// <summary>
    /// Starts a paired custom tile wave with generation, cache, and batch counts.
    /// </summary>
    [Event(
        35,
        Level = EventLevel.Informational,
        Keywords = Keywords.CustomTiles,
        Task = Tasks.CustomTiles,
        Opcode = EventOpcode.Start)]
    public void CustomTileWaveStart(
        long generation,
        int sourceZoom,
        int requiredCount,
        int cacheHitCount,
        int pendingCount,
        int batchCount)
    {
        if (IsEnabled(EventLevel.Informational, Keywords.CustomTiles))
        {
            WriteEvent(
                35,
                generation,
                sourceZoom,
                requiredCount,
                cacheHitCount,
                pendingCount,
                batchCount);
        }
    }

    /// <summary>
    /// Stops a custom tile wave with duration and aggregate outcome counts.
    /// </summary>
    [Event(
        36,
        Level = EventLevel.Informational,
        Keywords = Keywords.CustomTiles,
        Task = Tasks.CustomTiles,
        Opcode = EventOpcode.Stop)]
    public void CustomTileWaveStop(
        long generation,
        double durationMilliseconds,
        int completedCount,
        int failedCount,
        int canceledCount,
        int remainingCount)
    {
        if (IsEnabled(EventLevel.Informational, Keywords.CustomTiles))
        {
            WriteEvent(
                36,
                generation,
                durationMilliseconds,
                completedCount,
                failedCount,
                canceledCount,
                remainingCount);
        }
    }

    /// <summary>
    /// Records a failed custom tile request using coordinates and sanitized categories,
    /// without the expanded URL.
    /// </summary>
    [Event(
        37,
        Level = EventLevel.Error,
        Keywords = Keywords.CustomTiles | Keywords.Errors,
        Task = Tasks.CustomTiles)]
    public void CustomTileRequestFailed(
        int zoom,
        int x,
        int y,
        long generation,
        int statusCode,
        string failureKind,
        string exceptionType)
    {
        if (IsEnabled(EventLevel.Error, Keywords.CustomTiles | Keywords.Errors))
        {
            WriteEvent(
                37,
                zoom,
                x,
                y,
                generation,
                statusCode,
                failureKind ?? string.Empty,
                exceptionType ?? string.Empty);
        }
    }

    /// <summary>
    /// Records a custom tile upload failure without URL or pixel content.
    /// </summary>
    [Event(
        38,
        Level = EventLevel.Error,
        Keywords = Keywords.CustomTiles | Keywords.Device | Keywords.Errors,
        Task = Tasks.CustomTiles)]
    public void CustomTileUploadFailed(
        int zoom,
        int x,
        int y,
        long generation,
        string exceptionType,
        int hresult)
    {
        if (IsEnabled(
            EventLevel.Error,
            Keywords.CustomTiles | Keywords.Device | Keywords.Errors))
        {
            WriteEvent(
                38,
                zoom,
                x,
                y,
                generation,
                exceptionType ?? string.Empty,
                hresult);
        }
    }

    /// <summary>
    /// Records aggregate accepted and stale custom uploads and their cache entry count.
    /// </summary>
    [Event(
        39,
        Level = EventLevel.Informational,
        Keywords = Keywords.CustomTiles | Keywords.Device,
        Task = Tasks.CustomTiles)]
    public void CustomTileUploadSummary(int acceptedCount, int staleCount, int cacheEntryCount)
    {
        if (IsEnabled(EventLevel.Informational, Keywords.CustomTiles | Keywords.Device))
        {
            WriteEvent(39, acceptedCount, staleCount, cacheEntryCount);
        }
    }

    /// <summary>
    /// Records aggregate custom tile cache entries, evictions, and retained bytes.
    /// </summary>
    [Event(
        40,
        Level = EventLevel.Informational,
        Keywords = Keywords.CustomTiles | Keywords.Cache,
        Task = Tasks.CustomTiles)]
    public void CustomTileCacheSummary(int entryCount, int evictedCount, long cacheBytes)
    {
        if (IsEnabled(EventLevel.Informational, Keywords.CustomTiles | Keywords.Cache))
        {
            WriteEvent(40, entryCount, evictedCount, cacheBytes);
        }
    }

    /// <summary>
    /// Records aggregate texture disposal count, bytes, and remaining queue depth.
    /// </summary>
    [Event(
        41,
        Level = EventLevel.Informational,
        Keywords = Keywords.Device | Keywords.Cache,
        Task = Tasks.Cache)]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "The fixed event payload contains only Int32 and Int64 primitives.")]
    public unsafe void TextureDisposalSummary(
        int disposedCount,
        long disposedBytes,
        int remainingCount)
    {
        if (IsEnabled(EventLevel.Informational, Keywords.Device | Keywords.Cache))
        {
            EventData* data = stackalloc EventData[3];
            data[0] = new() { DataPointer = (IntPtr)(&disposedCount), Size = sizeof(int) };
            data[1] = new() { DataPointer = (IntPtr)(&disposedBytes), Size = sizeof(long) };
            data[2] = new() { DataPointer = (IntPtr)(&remainingCount), Size = sizeof(int) };
            WriteEventCore(41, 3, data);
        }
    }

    /// <summary>
    /// Records raster upload-pipeline queue depths and occupied capacity for one generation.
    /// </summary>
    [Event(
        42,
        Level = EventLevel.Informational,
        Keywords = Keywords.Tiles | Keywords.Device | Keywords.Cache,
        Task = Tasks.TileUpload)]
    public void TilePipelineBacklog(
        long generation,
        int decodedQueueCount,
        int completedQueueCount,
        int disposalQueueCount,
        int occupiedUploadSlots)
    {
        if (IsEnabled(
            EventLevel.Informational,
            Keywords.Tiles | Keywords.Device | Keywords.Cache))
        {
            WriteEvent(
                42,
                generation,
                decodedQueueCount,
                completedQueueCount,
                disposalQueueCount,
                occupiedUploadSlots);
        }
    }

    /// <summary>
    /// Records successful request, decode, and upload-queue timing without source addresses
    /// or response content.
    /// </summary>
    [Event(
        43,
        Level = EventLevel.Verbose,
        Keywords = Keywords.Tiles,
        Task = Tasks.TileRequest)]
    public void TileRequestTiming(
        int sourceKind,
        long generation,
        double downloadMilliseconds,
        double decodeMilliseconds,
        double uploadWaitMilliseconds,
        double totalMilliseconds,
        int activeRequests,
        int peakRequests)
    {
        if (IsEnabled(EventLevel.Verbose, Keywords.Tiles))
        {
            WriteEvent(
                43,
                sourceKind,
                generation,
                downloadMilliseconds,
                decodeMilliseconds,
                uploadWaitMilliseconds,
                totalMilliseconds,
                activeRequests,
                peakRequests);
        }
    }

    /// <summary>
    /// Records aggregate GPU texture creation, render-lock wait, and wake behavior for one
    /// bounded upload pass.
    /// </summary>
    [Event(
        44,
        Level = EventLevel.Informational,
        Keywords = Keywords.Tiles | Keywords.Device,
        Task = Tasks.TileUpload)]
    public void TileUploadTiming(
        int uploadedCount,
        int queueStartCount,
        int queueRemainingCount,
        double textureCreateMilliseconds,
        double renderLockWaitMilliseconds,
        double totalMilliseconds,
        int renderWakeCount)
    {
        if (IsEnabled(EventLevel.Informational, Keywords.Tiles | Keywords.Device))
        {
            WriteEvent(
                44,
                uploadedCount,
                queueStartCount,
                queueRemainingCount,
                textureCreateMilliseconds,
                renderLockWaitMilliseconds,
                totalMilliseconds,
                renderWakeCount);
        }
    }

    /// <summary>
    /// Records first, complete, and opaque viewport coverage milestones with aggregate
    /// counts and cache size only.
    /// </summary>
    [Event(
        45,
        Level = EventLevel.Informational,
        Keywords = Keywords.Tiles | Keywords.Device | Keywords.Cache,
        Task = Tasks.TileUpload)]
    public void RasterCoverageMilestone(
        int sourceKind,
        long generation,
        long sceneVersion,
        string milestone,
        int requiredCount,
        int coveredCount,
        int opaqueCount,
        double elapsedMilliseconds,
        long cacheBytes,
        int cacheEntryCount)
    {
        if (IsEnabled(
            EventLevel.Informational,
            Keywords.Tiles | Keywords.Device | Keywords.Cache))
        {
            WriteEvent(
                45,
                sourceKind,
                generation,
                sceneVersion,
                milestone ?? string.Empty,
                requiredCount,
                coveredCount,
                opaqueCount,
                elapsedMilliseconds,
                cacheBytes,
                cacheEntryCount);
        }
    }

    /// <summary>
    /// Records one continuously fed scheduler run and whether a newer scene interrupted
    /// further starts.
    /// </summary>
    [Event(
        46,
        Level = EventLevel.Informational,
        Keywords = Keywords.Tiles,
        Task = Tasks.TileWave)]
    public void TileSchedulerSummary(
        int sourceKind,
        long generation,
        long sceneVersion,
        int candidateCount,
        int startedCount,
        int completedCount,
        int maximumConcurrency,
        int deferredCount,
        double durationMilliseconds)
    {
        if (IsEnabled(EventLevel.Informational, Keywords.Tiles))
        {
            WriteEvent(
                46,
                sourceKind,
                generation,
                sceneVersion,
                candidateCount,
                startedCount,
                completedCount,
                maximumConcurrency,
                deferredCount,
                durationMilliseconds);
        }
    }

    /// <summary>
    /// Records a normalized heading target and whether it bypasses interpolation.
    /// </summary>
    [Event(
        47,
        Level = EventLevel.Informational,
        Keywords = Keywords.Camera,
        Task = Tasks.Camera)]
    public void CameraHeadingTargetChanged(double heading, bool isImmediate)
    {
        if (IsEnabled(EventLevel.Informational, Keywords.Camera))
        {
            WriteEvent(47, heading, isImmediate);
        }
    }

    /// <summary>
    /// Records a normalized pitch target and whether it bypasses interpolation.
    /// </summary>
    [Event(
        48,
        Level = EventLevel.Informational,
        Keywords = Keywords.Camera,
        Task = Tasks.Camera)]
    public void CameraPitchTargetChanged(double pitch, bool isImmediate)
    {
        if (IsEnabled(EventLevel.Informational, Keywords.Camera))
        {
            WriteEvent(48, pitch, isImmediate);
        }
    }

    /// <summary>
    /// Records generation-checked vector tile commits and decoded point counts.
    /// </summary>
    [Event(
        49,
        Level = EventLevel.Informational,
        Keywords = Keywords.Tiles | Keywords.VectorTiles,
        Task = Tasks.VectorTiles)]
    public void VectorTileCommitSummary(
        int style,
        int acceptedCount,
        int staleDroppedCount,
        int acceptedPointCount,
        int preparedSpriteCount,
        int cacheEntryCount,
        long cacheBytes)
    {
        if (IsEnabled(
            EventLevel.Informational,
            Keywords.Tiles | Keywords.VectorTiles))
        {
            WriteEvent(
                49,
                style,
                acceptedCount,
                staleDroppedCount,
                acceptedPointCount,
                preparedSpriteCount,
                cacheEntryCount,
                cacheBytes);
        }
    }

    /// <summary>
    /// Records one successful per-style Style Spec and sprite-atlas acquisition.
    /// </summary>
    [Event(
        50,
        Level = EventLevel.Informational,
        Keywords = Keywords.Tiles | Keywords.VectorTiles,
        Task = Tasks.VectorTiles)]
    public void VectorStyleAssetsLoaded(
        int style,
        int symbolLayerCount,
        int unsupportedLayerCount,
        int spriteEntryCount,
        int atlasWidth,
        int atlasHeight,
        double durationMilliseconds)
    {
        if (IsEnabled(
            EventLevel.Informational,
            Keywords.Tiles | Keywords.VectorTiles))
        {
            WriteEvent(
                50,
                style,
                symbolLayerCount,
                unsupportedLayerCount,
                spriteEntryCount,
                atlasWidth,
                atlasHeight,
                durationMilliseconds);
        }
    }

    /// <summary>
    /// Records aggregate vector-symbol draw batching for a rendered layer.
    /// </summary>
    [Event(
        51,
        Level = EventLevel.Verbose,
        Keywords = Keywords.Icons | Keywords.VectorTiles,
        Task = Tasks.VectorTiles)]
    public void VectorSymbolRenderBatch(
        int style,
        int candidateCount,
        int drawableCount,
        int evaluationFailureCount,
        int unavailableSpriteCount,
        int textureBatchCount,
        int drawCallCount)
    {
        if (IsEnabled(
            EventLevel.Verbose,
            Keywords.Icons | Keywords.VectorTiles))
        {
            WriteEvent(
                51,
                style,
                candidateCount,
                drawableCount,
                evaluationFailureCount,
                unavailableSpriteCount,
                textureBatchCount,
                drawCallCount);
        }
    }

    /// <summary>
    /// Records one successful bounded vector glyph-range acquisition and decode.
    /// </summary>
    [Event(
        52,
        Level = EventLevel.Informational,
        Keywords = Keywords.Tiles | Keywords.VectorTiles,
        Task = Tasks.VectorTiles)]
    public void VectorGlyphRangeLoaded(
        int style,
        int glyphCount,
        int encodedByteCount,
        double durationMilliseconds)
    {
        if (IsEnabled(
            EventLevel.Informational,
            Keywords.Tiles | Keywords.VectorTiles))
        {
            WriteEvent(
                52,
                style,
                glyphCount,
                encodedByteCount,
                durationMilliseconds);
        }
    }

    /// <summary>
    /// Records aggregate point-label glyph batching without label or font content.
    /// </summary>
    [Event(
        53,
        Level = EventLevel.Verbose,
        Keywords = Keywords.Icons | Keywords.VectorTiles,
        Task = Tasks.VectorTiles)]
    public void VectorLabelRenderBatch(
        int style,
        int candidateGlyphCount,
        int drawableGlyphCount,
        int evaluationFailureCount,
        int unavailableGlyphCount,
        int textureBatchCount,
        int drawCallCount)
    {
        if (IsEnabled(
            EventLevel.Verbose,
            Keywords.Icons | Keywords.VectorTiles))
        {
            WriteEvent(
                53,
                style,
                candidateGlyphCount,
                drawableGlyphCount,
                evaluationFailureCount,
                unavailableGlyphCount,
                textureBatchCount,
                drawCallCount);
        }
    }

    /// <summary>
    /// Records a definitive unavailable vector glyph range without font or label content.
    /// </summary>
    [Event(
        54,
        Level = EventLevel.Warning,
        Keywords = Keywords.Tiles | Keywords.VectorTiles | Keywords.Errors,
        Task = Tasks.VectorTiles)]
    public void VectorGlyphRangeUnavailable(
        int style,
        int rangeStart,
        int statusCode,
        string exceptionType,
        double durationMilliseconds)
    {
        if (IsEnabled(
            EventLevel.Warning,
            Keywords.Tiles | Keywords.VectorTiles | Keywords.Errors))
        {
            WriteEvent(
                54,
                style,
                rangeStart,
                statusCode,
                exceptionType,
                durationMilliseconds);
        }
    }

    /// <summary>
    /// Records aggregate screen-space label collision decisions without label content.
    /// </summary>
    [Event(
        55,
        Level = EventLevel.Verbose,
        Keywords = Keywords.Icons | Keywords.VectorTiles,
        Task = Tasks.VectorTiles)]
    public void VectorLabelCollisionSummary(
        int style,
        int candidateLabelCount,
        int acceptedLabelCount,
        int suppressedLabelCount,
        int suppressedGlyphCount)
    {
        if (IsEnabled(
            EventLevel.Verbose,
            Keywords.Icons | Keywords.VectorTiles))
        {
            WriteEvent(
                55,
                style,
                candidateLabelCount,
                acceptedLabelCount,
                suppressedLabelCount,
                suppressedGlyphCount);
        }
    }

    /// <summary>
    /// Records aggregate vector-line evaluation and triangle batching.
    /// </summary>
    [Event(
        56,
        Level = EventLevel.Verbose,
        Keywords = Keywords.Tiles | Keywords.VectorTiles,
        Task = Tasks.VectorTiles)]
    public void VectorLineRenderBatch(
        int style,
        int candidateLineCount,
        int drawableLineCount,
        int triangleCount,
        int evaluationFailureCount,
        int drawCallCount)
    {
        if (IsEnabled(
            EventLevel.Verbose,
            Keywords.Tiles | Keywords.VectorTiles))
        {
            WriteEvent(
                56,
                style,
                candidateLineCount,
                drawableLineCount,
                triangleCount,
                evaluationFailureCount,
                drawCallCount);
        }
    }

    /// <summary>
    /// Records retained vector-line fallback instances and suppression of replaced coverage
    /// or distant finer levels. Coarser coverage is not suppressed by zoom distance.
    /// </summary>
    [Event(
        57,
        Level = EventLevel.Verbose,
        Keywords = Keywords.Tiles | Keywords.VectorTiles,
        Task = Tasks.VectorTiles)]
    public void VectorLineFallbackSummary(
        int style,
        int candidateInstanceCount,
        int drawnInstanceCount,
        int suppressedDistantInstanceCount,
        double maximumZoomDifference)
    {
        if (IsEnabled(
            EventLevel.Verbose,
            Keywords.Tiles | Keywords.VectorTiles))
        {
            WriteEvent(
                57,
                style,
                candidateInstanceCount,
                drawnInstanceCount,
                suppressedDistantInstanceCount,
                maximumZoomDifference);
        }
    }

    /// <summary>
    /// Records aggregate vector-polygon evaluation, tessellation, and drawing.
    /// </summary>
    [Event(
        58,
        Level = EventLevel.Verbose,
        Keywords = Keywords.Tiles | Keywords.VectorTiles,
        Task = Tasks.VectorTiles)]
    public void VectorPolygonRenderBatch(
        int style,
        int candidatePolygonCount,
        int drawablePolygonCount,
        int triangleCount,
        int evaluationFailureCount,
        int suppressedFallbackInstanceCount,
        int drawCallCount)
    {
        if (IsEnabled(
            EventLevel.Verbose,
            Keywords.Tiles | Keywords.VectorTiles))
        {
            WriteEvent(
                58,
                style,
                candidatePolygonCount,
                drawablePolygonCount,
                triangleCount,
                evaluationFailureCount,
                suppressedFallbackInstanceCount,
                drawCallCount);
        }
    }

    /// <summary>
    /// Records retained vector geometry opacity during active-tile replacement. Polygon
    /// fallbacks retain coverage until eligible replacements are opaque; lines crossfade.
    /// Coarser fallback coverage survives skipped zoom levels.
    /// </summary>
    [Event(
        59,
        Level = EventLevel.Verbose,
        Keywords = Keywords.Tiles | Keywords.VectorTiles,
        Task = Tasks.VectorTiles)]
    public void VectorGeometryFallbackOpacitySummary(
        int style,
        int geometryKind,
        int fallbackInstanceCount,
        int fadedInstanceCount,
        int suppressedInstanceCount,
        double minimumOpacity,
        double maximumOpacity)
    {
        if (IsEnabled(
            EventLevel.Verbose,
            Keywords.Tiles | Keywords.VectorTiles))
        {
            WriteEvent(
                59,
                style,
                geometryKind,
                fallbackInstanceCount,
                fadedInstanceCount,
                suppressedInstanceCount,
                minimumOpacity,
                maximumOpacity);
        }
    }

    /// <summary>
    /// Records line-following icon and glyph components through projection and drawing.
    /// </summary>
    [Event(
        60,
        Level = EventLevel.Verbose,
        Keywords = Keywords.Icons | Keywords.VectorTiles,
        Task = Tasks.VectorTiles)]
    public void VectorLineSymbolPlacementSummary(
        int style,
        int candidateComponentCount,
        int projectedComponentCount,
        int drawnComponentCount)
    {
        if (IsEnabled(
            EventLevel.Verbose,
            Keywords.Icons | Keywords.VectorTiles))
        {
            WriteEvent(
                60,
                style,
                candidateComponentCount,
                projectedComponentCount,
                drawnComponentCount);
        }
    }

    /// <summary>
    /// Records whether retained GPU line or polygon geometry was reused for a transformed
    /// pan frame, including its vertex count and native buffer bytes.
    /// </summary>
    [Event(
        61,
        Level = EventLevel.Verbose,
        Keywords = Keywords.Tiles | Keywords.VectorTiles,
        Task = Tasks.VectorTiles)]
    public void VectorGeometryFrameCacheSummary(
        int style,
        int geometryKind,
        int reused,
        int vertexCount,
        long retainedBytes)
    {
        if (IsEnabled(
            EventLevel.Verbose,
            Keywords.Tiles | Keywords.VectorTiles))
        {
            WriteEvent(
                61,
                style,
                geometryKind,
                reused,
                vertexCount,
                retainedBytes);
        }
    }

    /// <summary>
    /// Records a whole-frame geometry rebuild deferred during active panning while newly
    /// available tiles are rendered incrementally.
    /// </summary>
    [Event(
        62,
        Level = EventLevel.Verbose,
        Keywords = Keywords.Tiles | Keywords.VectorTiles,
        Task = Tasks.VectorTiles)]
    public void VectorGeometryDeferredRebuildSummary(
        int style,
        int geometryKind,
        int pendingTileCount,
        double offsetX,
        double offsetY)
    {
        if (IsEnabled(
            EventLevel.Verbose,
            Keywords.Tiles | Keywords.VectorTiles))
        {
            WriteEvent(
                62,
                style,
                geometryKind,
                pendingTileCount,
                offsetX,
                offsetY);
        }
    }

    /// <summary>
    /// Records background vector geometry preparation and immutable GPU-buffer creation
    /// before the prepared frame is published.
    /// </summary>
    [Event(
        63,
        Level = EventLevel.Informational,
        Keywords = Keywords.Tiles | Keywords.VectorTiles,
        Task = Tasks.VectorTiles)]
    public void VectorGeometryPreparationSummary(
        int style,
        int accepted,
        int lineVertexCount,
        int polygonVertexCount,
        double preparationMilliseconds,
        double uploadMilliseconds)
    {
        if (IsEnabled(
            EventLevel.Informational,
            Keywords.Tiles | Keywords.VectorTiles))
        {
            WriteEvent(
                63,
                style,
                accepted,
                lineVertexCount,
                polygonVertexCount,
                preparationMilliseconds,
                uploadMilliseconds);
        }
    }

    /// <summary>
    /// Records whole labels withheld until every required glyph texture is available.
    /// </summary>
    [Event(
        64,
        Level = EventLevel.Verbose,
        Keywords = Keywords.Icons | Keywords.VectorTiles,
        Task = Tasks.VectorTiles)]
    public void VectorLabelTextureReadinessSummary(
        int style,
        int pendingLabelCount,
        int pendingGlyphCount)
    {
        if (IsEnabled(
            EventLevel.Verbose,
            Keywords.Icons | Keywords.VectorTiles))
        {
            WriteEvent(
                64,
                style,
                pendingLabelCount,
                pendingGlyphCount);
        }
    }

    /// <summary>
    /// Records complete labels fading from their newest required glyph texture.
    /// </summary>
    [Event(
        65,
        Level = EventLevel.Verbose,
        Keywords = Keywords.Icons | Keywords.VectorTiles,
        Task = Tasks.VectorTiles)]
    public void VectorLabelFadeSummary(
        int style,
        int fadingLabelCount,
        int fadingGlyphCount)
    {
        if (IsEnabled(
            EventLevel.Verbose,
            Keywords.Icons | Keywords.VectorTiles))
        {
            WriteEvent(
                65,
                style,
                fadingLabelCount,
                fadingGlyphCount);
        }
    }

    /// <summary>
    /// Records dashed or sprite-patterned line rendering without sprite or layer names.
    /// </summary>
    [Event(
        66,
        Level = EventLevel.Verbose,
        Keywords = Keywords.Tiles | Keywords.VectorTiles,
        Task = Tasks.VectorTiles)]
    public void VectorLineDecorationSummary(
        int style,
        int decorationKind,
        int candidateLineCount,
        int drawablePrimitiveCount)
    {
        if (IsEnabled(
            EventLevel.Verbose,
            Keywords.Tiles | Keywords.VectorTiles))
        {
            WriteEvent(
                66,
                style,
                decorationKind,
                candidateLineCount,
                drawablePrimitiveCount);
        }
    }

    /// <summary>
    /// Records patterned polygon and explicit outline geometry without sprite or layer names.
    /// </summary>
    [Event(
        67,
        Level = EventLevel.Verbose,
        Keywords = Keywords.Tiles | Keywords.VectorTiles,
        Task = Tasks.VectorTiles)]
    public void VectorPolygonDecorationSummary(
        int style,
        int patternedPolygonCount,
        int patternTriangleCount,
        int outlineTriangleCount)
    {
        if (IsEnabled(
            EventLevel.Verbose,
            Keywords.Tiles | Keywords.VectorTiles))
        {
            WriteEvent(
                67,
                style,
                patternedPolygonCount,
                patternTriangleCount,
                outlineTriangleCount);
        }
    }

    /// <summary>
    /// Records advanced line-style usage without source-layer or feature properties.
    /// </summary>
    [Event(
        68,
        Level = EventLevel.Verbose,
        Keywords = Keywords.Tiles | Keywords.VectorTiles,
        Task = Tasks.VectorTiles)]
    public void VectorAdvancedLineStyleSummary(
        int style,
        int offsetLineCount,
        int gapLineCount,
        int gradientLineCount,
        int blurredLineCount,
        int miterLineCount)
    {
        if (IsEnabled(
            EventLevel.Verbose,
            Keywords.Tiles | Keywords.VectorTiles))
        {
            WriteEvent(
                68,
                style,
                offsetLineCount,
                gapLineCount,
                gradientLineCount,
                blurredLineCount,
                miterLineCount);
        }
    }

    /// <summary>
    /// Records advanced symbol-style usage without symbol names or feature properties.
    /// </summary>
    [Event(
        69,
        Level = EventLevel.Verbose,
        Keywords = Keywords.Icons | Keywords.VectorTiles,
        Task = Tasks.VectorTiles)]
    public void VectorAdvancedSymbolStyleSummary(
        int style,
        int rotatedIconCount,
        int tintedIconCount,
        int fittedIconCount,
        int sortedSymbolCount,
        int collisionOverrideSymbolCount)
    {
        if (IsEnabled(
            EventLevel.Verbose,
            Keywords.Icons | Keywords.VectorTiles))
        {
            WriteEvent(
                69,
                style,
                rotatedIconCount,
                tintedIconCount,
                fittedIconCount,
                sortedSymbolCount,
                collisionOverrideSymbolCount);
        }
    }

    /// <summary>
    /// Records a programmatic camera view request and its animation kind.
    /// </summary>
    [Event(
        70,
        Level = EventLevel.Informational,
        Keywords = Keywords.Camera,
        Task = Tasks.Camera)]
    public void CameraViewChangeRequested(
        int animationKind,
        bool hasZoomLevel,
        bool hasHeading,
        bool hasPitch)
    {
        WriteEvent(
            70,
            animationKind,
            hasZoomLevel,
            hasHeading,
            hasPitch);
    }

    /// <summary>
    /// Records the effective system text scale applied to vector labels.
    /// </summary>
    [Event(
        71,
        Level = EventLevel.Informational,
        Keywords = Keywords.Icons | Keywords.VectorTiles,
        Task = Tasks.VectorTiles)]
    public void TextScaleFactorChanged(
        double textScaleFactor,
        bool isEnabled)
    {
        WriteEvent(71, textScaleFactor, isEnabled);
    }

    /// <summary>
    /// Records bounded semantic extraction from the currently displayed vector scene.
    /// </summary>
    [Event(
        72,
        Level = EventLevel.Informational,
        Keywords = Keywords.VectorTiles | Keywords.Accessibility,
        Task = Tasks.Accessibility)]
    public void AccessibilitySnapshotPublished(
        int style,
        int candidateCount,
        int deduplicatedCount,
        int publishedCount,
        long sceneVersion)
    {
        WriteEvent(
            72,
            style,
            candidateCount,
            deduplicatedCount,
            publishedCount,
            sceneVersion);
    }

    /// <summary>
    /// Records whether a semantic map-state update produced a live-region announcement.
    /// </summary>
    [Event(
        73,
        Level = EventLevel.Informational,
        Keywords = Keywords.Accessibility,
        Task = Tasks.Accessibility)]
    public void AccessibilityAnnouncementDecision(
        int featureCount,
        int reason,
        bool raised)
    {
        WriteEvent(73, featureCount, reason, raised);
    }

    /// <summary>
    /// Records a change to the effective system animation preference.
    /// </summary>
    [Event(
        74,
        Level = EventLevel.Informational,
        Keywords = Keywords.Camera | Keywords.Accessibility,
        Task = Tasks.Accessibility)]
    public void AnimationsEnabledChanged(bool animationsEnabled)
    {
        WriteEvent(74, animationsEnabled);
    }

    /// <summary>
    /// Records aggregate unsupported or intentionally ignored Style Spec constructs without
    /// layer or source names.
    /// </summary>
    [Event(
        75,
        Level = EventLevel.Informational,
        Keywords = Keywords.Tiles | Keywords.VectorTiles,
        Task = Tasks.VectorTiles)]
    public void VectorStyleCompatibilityIssue(
        int style,
        int issueKind,
        string construct,
        int count)
    {
        if (IsEnabled(
            EventLevel.Informational,
            Keywords.Tiles | Keywords.VectorTiles))
        {
            WriteEvent(
                75,
                style,
                issueKind,
                construct ?? string.Empty,
                count);
        }
    }

    /// <summary>
    /// Records renderer-owned managed symbol working buffers released with dormant resources.
    /// </summary>
    [Event(
        76,
        Level = EventLevel.Informational,
        Keywords = Keywords.Icons | Keywords.VectorTiles,
        Task = Tasks.VectorTiles)]
    public void VectorSymbolWorkingMemoryReleased(
        int instanceBufferCount,
        int instanceCapacity,
        int placementCapacity,
        int collisionCapacity,
        int accessibilityCapacity)
    {
        if (IsEnabled(
            EventLevel.Informational,
            Keywords.Icons | Keywords.VectorTiles))
        {
            WriteEvent(
                76,
                instanceBufferCount,
                instanceCapacity,
                placementCapacity,
                collisionCapacity,
                accessibilityCapacity);
        }
    }

    [Event(81, Level = EventLevel.Informational, Keywords = Keywords.Device)]
    public void RenderSurfaceChanged(
        long rendererId, double logicalWidth, double logicalHeight,
        double scaleX, double scaleY, int pixelWidth, int pixelHeight, long bufferBytes, int sampleCount)
    {
        if (IsEnabled(EventLevel.Informational, Keywords.Device))
        {
            WriteEvent(81, rendererId, logicalWidth, logicalHeight,
                scaleX, scaleY, pixelWidth, pixelHeight, bufferBytes, sampleCount);
        }
    }

    /// <summary>
    /// Separates frame execution from render-lock, readback, presentation, and producer waits.
    /// </summary>
    [Event(77, Level = EventLevel.Verbose, Keywords = Keywords.Frames, Task = Tasks.Frame)]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "The fixed event payload contains only Int64 and Double primitives.")]
    public unsafe void RenderFrameTiming(
        long rendererId,
        long frameId,
        double renderLockMilliseconds,
        double renderMilliseconds,
        double captureMilliseconds,
        double presentMilliseconds,
        double handoffMilliseconds,
        double totalMilliseconds)
    {
        if (IsEnabled(EventLevel.Verbose, Keywords.Frames))
        {
            EventData* data = stackalloc EventData[8];
            data[0] = new() { DataPointer = (IntPtr)(&rendererId), Size = sizeof(long) };
            data[1] = new() { DataPointer = (IntPtr)(&frameId), Size = sizeof(long) };
            data[2] = new() { DataPointer = (IntPtr)(&renderLockMilliseconds), Size = sizeof(double) };
            data[3] = new() { DataPointer = (IntPtr)(&renderMilliseconds), Size = sizeof(double) };
            data[4] = new() { DataPointer = (IntPtr)(&captureMilliseconds), Size = sizeof(double) };
            data[5] = new() { DataPointer = (IntPtr)(&presentMilliseconds), Size = sizeof(double) };
            data[6] = new() { DataPointer = (IntPtr)(&handoffMilliseconds), Size = sizeof(double) };
            data[7] = new() { DataPointer = (IntPtr)(&totalMilliseconds), Size = sizeof(double) };
            WriteEventCore(77, 8, data);
        }
    }

    /// <summary>
    /// Reports CPU-side map work for a frame, excluding presentation and readback.
    /// </summary>
    [Event(78, Level = EventLevel.Verbose, Keywords = Keywords.Frames, Task = Tasks.Frame)]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "The fixed event payload contains only Int64 and Double primitives.")]
    public unsafe void MapFrameStageTiming(
        long rendererId,
        long frameId,
        double cameraMilliseconds,
        double commitMilliseconds,
        double rasterMilliseconds,
        double polygonMilliseconds,
        double lineMilliseconds,
        double symbolMilliseconds,
        double otherMilliseconds)
    {
        if (IsEnabled(EventLevel.Verbose, Keywords.Frames))
        {
            EventData* data = stackalloc EventData[9];
            data[0] = new() { DataPointer = (IntPtr)(&rendererId), Size = sizeof(long) };
            data[1] = new() { DataPointer = (IntPtr)(&frameId), Size = sizeof(long) };
            data[2] = new() { DataPointer = (IntPtr)(&cameraMilliseconds), Size = sizeof(double) };
            data[3] = new() { DataPointer = (IntPtr)(&commitMilliseconds), Size = sizeof(double) };
            data[4] = new() { DataPointer = (IntPtr)(&rasterMilliseconds), Size = sizeof(double) };
            data[5] = new() { DataPointer = (IntPtr)(&polygonMilliseconds), Size = sizeof(double) };
            data[6] = new() { DataPointer = (IntPtr)(&lineMilliseconds), Size = sizeof(double) };
            data[7] = new() { DataPointer = (IntPtr)(&symbolMilliseconds), Size = sizeof(double) };
            data[8] = new() { DataPointer = (IntPtr)(&otherMilliseconds), Size = sizeof(double) };
            WriteEventCore(78, 9, data);
        }
    }

    /// <summary>
    /// Localizes unexpected pipeline failures without recording service content or stack text.
    /// </summary>
    [Event(79, Level = EventLevel.Error, Keywords = Keywords.Tiles | Keywords.Errors, Task = Tasks.TileRequest)]
    public void TilePipelineStageFailed(
        int sourceKind, int zoom, int x, int y, long generation,
        int stage, string exceptionType, int hresult)
    {
        if (IsEnabled(EventLevel.Error, Keywords.Tiles | Keywords.Errors))
        {
            WriteEvent(79, sourceKind, zoom, x, y, generation, stage, exceptionType, hresult);
        }
    }

    /// <summary>
    /// Aggregates dynamic geometry vertex-buffer map/copy/unmap work within one frame.
    /// </summary>
    [Event(80, Level = EventLevel.Verbose, Keywords = Keywords.Frames, Task = Tasks.Frame)]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "The fixed event payload contains only Int32, Int64 and Double primitives.")]
    public unsafe void GeometryStreamUploadTiming(
        long rendererId,
        long frameId,
        int uploadCount,
        int discardCount,
        int noOverwriteCount,
        long byteCount,
        double uploadMilliseconds)
    {
        if (IsEnabled(EventLevel.Verbose, Keywords.Frames))
        {
            EventData* data = stackalloc EventData[7];
            data[0] = new() { DataPointer = (IntPtr)(&rendererId), Size = sizeof(long) };
            data[1] = new() { DataPointer = (IntPtr)(&frameId), Size = sizeof(long) };
            data[2] = new() { DataPointer = (IntPtr)(&uploadCount), Size = sizeof(int) };
            data[3] = new() { DataPointer = (IntPtr)(&discardCount), Size = sizeof(int) };
            data[4] = new() { DataPointer = (IntPtr)(&noOverwriteCount), Size = sizeof(int) };
            data[5] = new() { DataPointer = (IntPtr)(&byteCount), Size = sizeof(long) };
            data[6] = new() { DataPointer = (IntPtr)(&uploadMilliseconds), Size = sizeof(double) };
            WriteEventCore(80, 7, data);
        }
    }

    /// <summary>
    /// Reports cached symbol tiers retired by opaque coverage of their own footprint.
    /// </summary>
    [Event(82, Level = EventLevel.Verbose, Keywords = Keywords.Icons | Keywords.VectorTiles, Task = Tasks.VectorTiles)]
    public void VectorSymbolFallbackSummary(int style, int candidateTileCount, int coveredTileCount)
    {
        if (IsEnabled(EventLevel.Verbose, Keywords.Icons | Keywords.VectorTiles))
        {
            WriteEvent(82, style, candidateTileCount, coveredTileCount);
        }
    }

    /// <summary>
    /// Separates cache-owned vector payloads from retained geometry and preparation work.
    /// </summary>
    [Event(83, Level = EventLevel.Verbose, Keywords = Keywords.Frames, Task = Tasks.Frame)]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "The fixed event payload contains only Int32 and Int64 primitives.")]
    public unsafe void VectorRetainedMemory(
        long rendererId, long frameId, long decodedBytes, long symbolPayloadBytes,
        long projectionIndexBytes, long geometryBufferBytes,
        int runningPreparations, int completedPreparations)
    {
        if (IsEnabled(EventLevel.Verbose, Keywords.Frames))
        {
            EventData* data = stackalloc EventData[8];
            data[0] = new() { DataPointer = (IntPtr)(&rendererId), Size = sizeof(long) };
            data[1] = new() { DataPointer = (IntPtr)(&frameId), Size = sizeof(long) };
            data[2] = new() { DataPointer = (IntPtr)(&decodedBytes), Size = sizeof(long) };
            data[3] = new() { DataPointer = (IntPtr)(&symbolPayloadBytes), Size = sizeof(long) };
            data[4] = new() { DataPointer = (IntPtr)(&projectionIndexBytes), Size = sizeof(long) };
            data[5] = new() { DataPointer = (IntPtr)(&geometryBufferBytes), Size = sizeof(long) };
            data[6] = new() { DataPointer = (IntPtr)(&runningPreparations), Size = sizeof(int) };
            data[7] = new() { DataPointer = (IntPtr)(&completedPreparations), Size = sizeof(int) };
            WriteEventCore(83, 8, data);
        }
    }

    /// <summary>
    /// Reports instance-buffer uploads and full-buffer discards without exposing symbols.
    /// </summary>
    [Event(84, Level = EventLevel.Verbose, Keywords = Keywords.Frames, Task = Tasks.Frame)]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "The fixed event payload contains only Int32, Int64 and Double primitives.")]
    public unsafe void SymbolInstanceUploadTiming(
        long rendererId, long frameId, int uploadCount, int discardCount,
        int noOverwriteCount, long byteCount, long bufferBytes, double uploadMilliseconds)
    {
        if (IsEnabled(EventLevel.Verbose, Keywords.Frames))
        {
            EventData* data = stackalloc EventData[8];
            data[0] = new() { DataPointer = (IntPtr)(&rendererId), Size = sizeof(long) };
            data[1] = new() { DataPointer = (IntPtr)(&frameId), Size = sizeof(long) };
            data[2] = new() { DataPointer = (IntPtr)(&uploadCount), Size = sizeof(int) };
            data[3] = new() { DataPointer = (IntPtr)(&discardCount), Size = sizeof(int) };
            data[4] = new() { DataPointer = (IntPtr)(&noOverwriteCount), Size = sizeof(int) };
            data[5] = new() { DataPointer = (IntPtr)(&byteCount), Size = sizeof(long) };
            data[6] = new() { DataPointer = (IntPtr)(&bufferBytes), Size = sizeof(long) };
            data[7] = new() { DataPointer = (IntPtr)(&uploadMilliseconds), Size = sizeof(double) };
            WriteEventCore(84, 8, data);
        }
    }

    /// <summary>
    /// Distinguishes empty XAML captures from downstream texture or drawing failures.
    /// </summary>
    [Event(85, Level = EventLevel.Verbose, Keywords = Keywords.Icons, Task = Tasks.Icons)]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "The fixed event payload contains only Int32 and Int64 primitives.")]
    public unsafe void IconRasterized(long textureId, long version, int pixelWidth, int pixelHeight, int nontransparentPixelCount)
    {
        if (IsEnabled(EventLevel.Verbose, Keywords.Icons))
        {
            EventData* data = stackalloc EventData[5];
            data[0] = new() { DataPointer = (IntPtr)(&textureId), Size = sizeof(long) };
            data[1] = new() { DataPointer = (IntPtr)(&version), Size = sizeof(long) };
            data[2] = new() { DataPointer = (IntPtr)(&pixelWidth), Size = sizeof(int) };
            data[3] = new() { DataPointer = (IntPtr)(&pixelHeight), Size = sizeof(int) };
            data[4] = new() { DataPointer = (IntPtr)(&nontransparentPixelCount), Size = sizeof(int) };
            WriteEventCore(85, 5, data);
        }
    }

    /// <summary>
    /// Separates interactive-icon backlog from vector textures and render-lock contention.
    /// </summary>
    [Event(86, Level = EventLevel.Verbose, Keywords = Keywords.Icons, Task = Tasks.Icons)]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "The fixed event payload contains only Int32 and Double primitives.")]
    public unsafe void IconUploadPassTiming(
        int queuedMapElements, int queuedVectorTextures, int uploadedMapElements, int uploadedVectorTextures,
        double renderLockMilliseconds, double totalMilliseconds)
    {
        if (IsEnabled(EventLevel.Verbose, Keywords.Icons))
        {
            EventData* data = stackalloc EventData[6];
            data[0] = new() { DataPointer = (IntPtr)(&queuedMapElements), Size = sizeof(int) };
            data[1] = new() { DataPointer = (IntPtr)(&queuedVectorTextures), Size = sizeof(int) };
            data[2] = new() { DataPointer = (IntPtr)(&uploadedMapElements), Size = sizeof(int) };
            data[3] = new() { DataPointer = (IntPtr)(&uploadedVectorTextures), Size = sizeof(int) };
            data[4] = new() { DataPointer = (IntPtr)(&renderLockMilliseconds), Size = sizeof(double) };
            data[5] = new() { DataPointer = (IntPtr)(&totalMilliseconds), Size = sizeof(double) };
            WriteEventCore(86, 6, data);
        }
    }

    /// <summary>
    /// Reports bounded glyph acquisition waiting without font or range identities.
    /// </summary>
    [Event(96, Level = EventLevel.Verbose, Keywords = Keywords.VectorTiles, Task = Tasks.VectorTiles)]
    public void VectorGlyphRangeBackpressure(int pendingRangeCount, int waitingRequestCount)
    {
        if (IsEnabled(EventLevel.Verbose, Keywords.VectorTiles))
            WriteEvent(96, pendingRangeCount, waitingRequestCount);
    }

    [Event(97, Level = EventLevel.Verbose, Keywords = Keywords.VectorTiles | Keywords.Cache, Task = Tasks.VectorTiles)]
    public void VectorCacheProtection(int residentTiles, int protectedTiles, int distantSources)
    {
        if (IsEnabled(EventLevel.Verbose, Keywords.VectorTiles | Keywords.Cache))
            WriteEvent(97, residentTiles, protectedTiles, distantSources);
    }

    [Event(98, Level = EventLevel.Verbose, Keywords = Keywords.VectorTiles | Keywords.Device, Task = Tasks.VectorTiles)]
    public void VectorExtrusionMeshReuse(int builtTiles, int reusedTiles, int fallbackBatches)
    {
        if (IsEnabled(EventLevel.Verbose, Keywords.VectorTiles | Keywords.Device))
            WriteEvent(98, builtTiles, reusedTiles, fallbackBatches);
    }

    [Event(99, Level = EventLevel.Verbose, Keywords = Keywords.VectorTiles | Keywords.Icons, Task = Tasks.VectorTiles)]
    public void VectorPointGlyphExpansion(int runCount, int candidateGlyphs, int expandedGlyphs)
    {
        if (IsEnabled(EventLevel.Verbose, Keywords.VectorTiles | Keywords.Icons))
            WriteEvent(99, runCount, candidateGlyphs, expandedGlyphs);
    }

    [Event(100, Level = EventLevel.Verbose, Keywords = Keywords.Frames)]
    public void IdentifyQuery(int topOnly, int hitCount, double elapsedMilliseconds)
    {
        if (IsEnabled(EventLevel.Verbose, Keywords.Frames))
            WriteEvent(100, topOnly, hitCount, elapsedMilliseconds);
    }

    [Event(101, Level = EventLevel.Verbose, Keywords = Keywords.VectorTiles | Keywords.Frames)]
    public void VectorSymbolPanReuse(int batchCount)
    {
        if (IsEnabled(EventLevel.Verbose, Keywords.VectorTiles | Keywords.Frames))
            WriteEvent(101, batchCount);
    }

    [Event(102, Level = EventLevel.Verbose, Keywords = Keywords.VectorTiles)]
    public void VectorStyleChanged(int reusedAcquisition, int changedColorCount)
    {
        if (IsEnabled(EventLevel.Verbose, Keywords.VectorTiles))
            WriteEvent(102, reusedAcquisition, changedColorCount);
    }

    [Event(103, Level = EventLevel.Verbose, Keywords = Keywords.VectorTiles | Keywords.Cache)]
    public void VectorStyleRebound(int retainedTiles, int compatibleGround)
    {
        if (IsEnabled(EventLevel.Verbose, Keywords.VectorTiles | Keywords.Cache))
            WriteEvent(103, retainedTiles, compatibleGround);
    }

    [Event(104, Level = EventLevel.Warning, Keywords = Keywords.VectorTiles | Keywords.Errors)]
    public void VectorTilePolygonWarning(int zoom, int x, int y,
        int reversedWindingFeatureCount, int skippedRingCount, int skippedFeatureCount)
    {
        if (IsEnabled(EventLevel.Warning, Keywords.VectorTiles | Keywords.Errors))
            WriteEvent(104, zoom, x, y, reversedWindingFeatureCount, skippedRingCount, skippedFeatureCount);
    }

    [Event(105, Level = EventLevel.Warning, Keywords = Keywords.VectorTiles | Keywords.Errors)]
    public void VectorTileFeatureWarning(int zoom, int x, int y, int layerIndex, int featureIndex,
        int geometryType, int reason)
    {
        if (IsEnabled(EventLevel.Warning, Keywords.VectorTiles | Keywords.Errors))
            WriteEvent(105, zoom, x, y, layerIndex, featureIndex, geometryType, reason);
    }

    [Event(106, Level = EventLevel.Warning, Keywords = Keywords.Tiles | Keywords.Errors)]
    public void Ogc3DTileIssue(int stage)
    {
        if (IsEnabled(EventLevel.Warning, Keywords.Tiles | Keywords.Errors))
            WriteEvent(106, stage);
    }

    [Event(107, Level = EventLevel.Verbose, Keywords = Keywords.Tiles | Keywords.Frames)]
    public void Ogc3DTileFrame(int tiles, int visibleSplats, long residentBytes, double preparationMilliseconds)
    {
        if (IsEnabled(EventLevel.Verbose, Keywords.Tiles | Keywords.Frames))
            WriteEvent(107, tiles, visibleSplats, residentBytes, preparationMilliseconds);
    }

    [Event(108, Level = EventLevel.Verbose, Keywords = Keywords.Tiles | Keywords.Frames)]
    public void Ogc3DOrbitFrame(int visibleSplats, bool accepted)
    {
        if (IsEnabled(EventLevel.Verbose, Keywords.Tiles | Keywords.Frames))
            WriteEvent(108, visibleSplats, accepted);
    }

    [Event(109, Level = EventLevel.Verbose, Keywords = Keywords.Tiles | Keywords.Frames)]
    public void Ogc3DMeshFrame(int tiles, int triangles, long residentBytes, double uploadMilliseconds)
    {
        if (IsEnabled(EventLevel.Verbose, Keywords.Tiles | Keywords.Frames))
            WriteEvent(109, tiles, triangles, residentBytes, uploadMilliseconds);
    }

    [Event(110, Level = EventLevel.Warning, Keywords = Keywords.Tiles | Keywords.Errors)]
    public void Ogc3DRequestFailed(int depth, int statusCode, bool manifest)
    {
        if (IsEnabled(EventLevel.Warning, Keywords.Tiles | Keywords.Errors))
            WriteEvent(110, depth, statusCode, manifest);
    }

    [Event(111, Level = EventLevel.Verbose, Keywords = Keywords.Tiles | Keywords.Cache)]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "The fixed event payload contains only Int32 and Int64 primitives.")]
    public unsafe void Ogc3DCacheLimit(int deferred, long residentBytes)
    {
        if (IsEnabled(EventLevel.Verbose, Keywords.Tiles | Keywords.Cache))
        {
            EventData* data = stackalloc EventData[2];
            data[0] = new() { DataPointer = (IntPtr)(&deferred), Size = sizeof(int) };
            data[1] = new() { DataPointer = (IntPtr)(&residentBytes), Size = sizeof(long) };
            WriteEventCore(111, 2, data);
        }
    }

    [Event(112, Level = EventLevel.Verbose, Keywords = Keywords.Tiles | Keywords.Frames)]
    public void Ogc3DMeshFallback(int ancestors, int detailTiles)
    {
        if (IsEnabled(EventLevel.Verbose, Keywords.Tiles | Keywords.Frames))
            WriteEvent(112, ancestors, detailTiles);
    }

    [Event(113, Level = EventLevel.Verbose, Keywords = Keywords.Camera | Keywords.Tiles)]
    public void Ogc3DMeshPick(int trianglesTested, int hit)
    {
        if (IsEnabled(EventLevel.Verbose, Keywords.Camera | Keywords.Tiles))
            WriteEvent(113, trianglesTested, hit);
    }

    [Event(114, Level = EventLevel.Verbose, Keywords = Keywords.Camera | Keywords.Tiles)]
    public void Ogc3DSplatPick(int candidates, int hit)
    {
        if (IsEnabled(EventLevel.Verbose, Keywords.Camera | Keywords.Tiles))
            WriteEvent(114, candidates, hit);
    }

    [Event(115, Level = EventLevel.Verbose, Keywords = Keywords.Camera | Keywords.Tiles)]
    public void Ogc3DMeshPanCommit(int tiles, int newSurfaces)
    {
        if (IsEnabled(EventLevel.Verbose, Keywords.Camera | Keywords.Tiles))
            WriteEvent(115, tiles, newSurfaces);
    }

    [Event(116, Level = EventLevel.Verbose, Keywords = Keywords.Tiles | Keywords.Cache)]
    public void Ogc3DCacheTrim(long evicted, long residentBytes)
    {
        if (IsEnabled(EventLevel.Verbose, Keywords.Tiles | Keywords.Cache))
            WriteEvent(116, evicted, residentBytes);
    }

    [Event(117, Level = EventLevel.Verbose, Keywords = Keywords.Tiles | Keywords.Frames)]
    public void Ogc3DMeshBuffer(int selected, int missing)
    {
        if (IsEnabled(EventLevel.Verbose, Keywords.Tiles | Keywords.Frames))
            WriteEvent(117, selected, missing);
    }
}
