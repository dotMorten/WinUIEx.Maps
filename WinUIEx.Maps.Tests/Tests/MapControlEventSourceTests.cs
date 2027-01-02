using WinUIEx.Maps.Rendering.Diagnostics;
using WinUIEx.Maps.Rendering;
using System.Collections.Concurrent;
using System.Diagnostics.Tracing;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace WinUIEx.Maps.Tests;

[TestClass]
public sealed class MapControlEventSourceTests
{
    [TestMethod]
    public void Ogc3DTileDiagnosticsOnlyExposeStageAndFrameStatistics()
    {
        using TestEventListener listener = new();
        listener.Enable(EventLevel.Verbose, MapControlEventSource.Keywords.Tiles);
        MapControlEventSource.Log.Ogc3DTileIssue(2);
        MapControlEventSource.Log.Ogc3DTileFrame(3, 100, 8192, 1.5);
        MapControlEventSource.Log.Ogc3DOrbitFrame(75, true);
        MapControlEventSource.Log.Ogc3DMeshFrame(2, 90, 4096, 2.5);
        MapControlEventSource.Log.Ogc3DRequestFailed(5, 404, true);
        MapControlEventSource.Log.Ogc3DCacheLimit(3, 12345678901L);
        MapControlEventSource.Log.Ogc3DMeshFallback(2, 45);
        MapControlEventSource.Log.Ogc3DMeshPick(350, 1);
        MapControlEventSource.Log.Ogc3DSplatPick(12, 1);
        MapControlEventSource.Log.Ogc3DMeshPanCommit(7, 3);
        MapControlEventSource.Log.Ogc3DCacheTrim(4, 512L << 20);
        MapControlEventSource.Log.Ogc3DMeshBuffer(8, 6);
        Assert.AreSequenceEqual<object?>(new object?[] { 8, 6 }, listener.Single(117).Payload);
        Assert.AreSequenceEqual<object?>(new object?[] { 4L, 512L << 20 }, listener.Single(116).Payload);
        Assert.AreSequenceEqual<object?>(new object?[] { 7, 3 }, listener.Single(115).Payload);
        Assert.AreSequenceEqual<object?>(new object?[] { 12, 1 }, listener.Single(114).Payload);
        Assert.AreSequenceEqual<object?>(new object?[] { 350, 1 }, listener.Single(113).Payload);
        Assert.AreSequenceEqual<object?>(new object?[] { 2, 45 }, listener.Single(112).Payload);
        Assert.AreSequenceEqual<object?>(new object?[] { 3, 12345678901L }, listener.Single(111).Payload);
        Assert.AreSequenceEqual<object?>(new object?[] { 5, 404, true }, listener.Single(110).Payload);
        Assert.AreSequenceEqual<object?>(new object?[] { 2, 90, 4096L, 2.5 }, listener.Single(109).Payload);
        Assert.AreSequenceEqual<object?>(new object?[] { 2 }, listener.Single(106).Payload);
        Assert.AreSequenceEqual<object?>(new object?[] { 3, 100, 8192L, 1.5 }, listener.Single(107).Payload);
        Assert.AreSequenceEqual<object?>(new object?[] { 75, true }, listener.Single(108).Payload);
    }

    [TestMethod]
    public void RecoverablePolygonIssuesReportOneWarningPerTileWithoutFeatureData()
    {
        using TestEventListener listener = new();
        listener.Enable(EventLevel.Warning, MapControlEventSource.Keywords.VectorTiles);
        TileId id = new(12, 1206, 1538);
        byte[] valid = new UITestHelpers.MapboxVectorTileBuilder()
            .AddPolygon("private-layer", [[new(0, 0), new(100, 0), new(100, 100)]])
            .Build();
        VectorTileDecoder.Decode(valid, id: id);
        Assert.DoesNotContain(e => e.Id is 104 or 105, listener.Events);

        byte[] tile = new UITestHelpers.MapboxVectorTileBuilder()
            .AddPolygon("private-layer", [
                [new(0, 0), new(0, 100), new(100, 100), new(100, 0)],
                [new(1, 1), new(2, 2), new(3, 3)]])
            .AddPolygon("private-layer", [[new(0, 0), new(10, 0), new(20, 0)]])
            .Build();
        var request = new TileRequest(id, 256, true, default);
        request.SetVectorTile(tile);
        Assert.AreEqual(1, request.Features!.PolygonCount);
        CapturedEvent warning = listener.Single(104);
        Assert.AreEqual("VectorTilePolygonWarning", warning.Name);
        Assert.AreSequenceEqual(new[] { "zoom", "x", "y", "reversedWindingFeatureCount",
            "skippedRingCount", "skippedFeatureCount" }, warning.PayloadNames);
        Assert.AreSequenceEqual<object?>(new object?[] { 12, 1206, 1538, 1, 2, 1 }, warning.Payload);
        Assert.AreSequenceEqual<object?>(new object?[] { 12, 1206, 1538, 0, 1, 3, 3 }, listener.Single(105).Payload);
    }

    [TestMethod]
    public void FeatureWarningsLocateSkippedFeaturesByEncodedPositionAndPreserveLaterFeatures()
    {
        using TestEventListener listener = new();
        listener.Enable(EventLevel.Warning, MapControlEventSource.Keywords.VectorTiles);
        byte[] tile = VectorTileDecoderTests.Tile(
            VectorTileDecoderTests.Layer("empty", 4096, [], []),
            VectorTileDecoderTests.Layer("private-layer", 4096, [], [],
                VectorTileDecoderTests.Feature([], 0),
                VectorTileDecoderTests.Feature([], 2, 9, 2, 2),
                VectorTileDecoderTests.Feature([0, 0], 1, 9, 2, 2),
                [0x80],
                VectorTileDecoderTests.Feature([], 1, 9, 4, 4)));
        var decoded = VectorTileDecoder.Decode(tile, id: new TileId(8, 50, 70));
        Assert.AreEqual(2d / 4096, Assert.ContainsSingle(decoded.Features).Points[0].X);
        var warnings = listener.Events.Where(e => e.Id == 105).ToArray();
        Assert.HasCount(3, warnings);
        Assert.AreEqual("VectorTileFeatureWarning", warnings[0].Name);
        Assert.AreSequenceEqual(new[] { "zoom", "x", "y", "layerIndex", "featureIndex",
            "geometryType", "reason" }, warnings[0].PayloadNames);
        Assert.AreSequenceEqual<object?>(new object?[] { 8, 50, 70, 1, 1, 2, 1 }, warnings[0].Payload);
        Assert.AreSequenceEqual<object?>(new object?[] { 8, 50, 70, 1, 2, 1, 2 }, warnings[1].Payload);
        Assert.AreSequenceEqual<object?>(new object?[] { 8, 50, 70, 1, 3, 0, 4 }, warnings[2].Payload);
    }

    [TestMethod]
    public void DashWorkDiagnosticsAreOptInAndContainOnlyWideCounters()
    {
        using TestEventListener listener = new();
        listener.Enable(EventLevel.Informational, MapControlEventSource.Keywords.Frames);
        MapControlEventSource.Log.VectorDashWork(1, 2, 0x123456789L);
        Assert.DoesNotContain(value => value.Id == 93, listener.Events);
        listener.Enable(EventLevel.Verbose, MapControlEventSource.Keywords.VectorTiles);
        MapControlEventSource.Log.VectorDashWork(1, 2, 0x123456789L);
        Assert.DoesNotContain(value => value.Id == 93, listener.Events);
        listener.Enable(EventLevel.Verbose, MapControlEventSource.Keywords.Frames);
        MapControlEventSource.Log.VectorDashWork(1, 2, 0x123456789L);
        Assert.AreSequenceEqual(new[] { "rendererId", "frameId", "skippedSpans" }, listener.Single(93).PayloadNames);
        Assert.AreSequenceEqual<object?>(new object?[] { 1L, 2L, 0x123456789L }, listener.Single(93).Payload);
        Assert.DoesNotContain(value => value.Id == 0, listener.Events);
    }

    [TestMethod]
    public void PendingGeometryDiagnosticsAreOptInAndContainOnlyNumericOwnership()
    {
        using TestEventListener listener = new();
        listener.Enable(EventLevel.Informational, MapControlEventSource.Keywords.VectorTiles);
        MapControlEventSource.Log.VectorPendingGeometry(1, 1, 1, 0x123456789L);
        Assert.DoesNotContain(value => value.Id == 91, listener.Events);
        listener.Enable(EventLevel.Verbose, MapControlEventSource.Keywords.Frames);
        MapControlEventSource.Log.VectorPendingGeometry(1, 1, 1, 0x123456789L);
        Assert.DoesNotContain(value => value.Id == 91, listener.Events);
        listener.Enable(EventLevel.Verbose, MapControlEventSource.Keywords.VectorTiles);
        MapControlEventSource.Log.VectorPendingGeometry(1, 1, 1, 0x123456789L);
        Assert.AreSequenceEqual(new[] { "geometryKind", "reused", "retained", "retainedBytes" }, listener.Single(91).PayloadNames);
        Assert.AreSequenceEqual<object?>(new object?[] { 1, 1, 1, 0x123456789L }, listener.Single(91).Payload);
        Assert.DoesNotContain(value => value.Id == 0, listener.Events);
    }

    [TestMethod]
    public void CacheOwnershipDiagnosticsPreserveWideByteCountsAndKeywordGating()
    {
        using TestEventListener listener = new();
        listener.Enable(EventLevel.Informational, MapControlEventSource.Keywords.Frames);
        MapControlEventSource.Log.VectorCacheOwnership(1, 2, 0x123456789L, 64, 128, 3);
        Assert.DoesNotContain(value => value.Id == 92, listener.Events);
        listener.Enable(EventLevel.Verbose, MapControlEventSource.Keywords.VectorTiles);
        MapControlEventSource.Log.VectorCacheOwnership(1, 2, 0x123456789L, 64, 128, 3);
        Assert.DoesNotContain(value => value.Id == 92, listener.Events);
        listener.Enable(EventLevel.Verbose, MapControlEventSource.Keywords.Frames);
        MapControlEventSource.Log.VectorCacheOwnership(1, 2, 0x123456789L, 64, 128, 3);
        Assert.AreSequenceEqual(new[] { "rendererId", "frameId", "featureBytes", "derivedBytes", "pendingGeometryBytes", "tileCount" },
            listener.Single(92).PayloadNames);
        Assert.AreSequenceEqual<object?>(new object?[] { 1L, 2L, 0x123456789L, 64L, 128L, 3 }, listener.Single(92).Payload);
        Assert.DoesNotContain(value => value.Id == 0, listener.Events);
    }

    [TestMethod]
    public void GeometryScratchMemoryReportsWideCountersOnlyWithVerboseFrames()
    {
        using TestEventListener listener = new();
        listener.Enable(EventLevel.Informational, MapControlEventSource.Keywords.Frames);
        MapControlEventSource.Log.GeometryScratchMemory(1, 2, 0x123456789L, 0x123450000L);
        Assert.DoesNotContain(value => value.Id == 90, listener.Events);
        listener.Enable(EventLevel.Verbose, MapControlEventSource.Keywords.Device);
        MapControlEventSource.Log.GeometryScratchMemory(1, 2, 0x123456789L, 0x123450000L);
        Assert.DoesNotContain(value => value.Id == 90, listener.Events);
        listener.Enable(EventLevel.Verbose, MapControlEventSource.Keywords.Frames);
        MapControlEventSource.Log.GeometryScratchMemory(1, 2, 0x123456789L, 0x123450000L);
        CapturedEvent captured = listener.Single(90);
        Assert.AreSequenceEqual(
            new[] { "rendererId", "frameId", "allocatedBytes", "releasedBytes" }, captured.PayloadNames);
        Assert.AreSequenceEqual<object?>(new object?[] { 1L, 2L, 0x123456789L, 0x123450000L }, captured.Payload);
        Assert.DoesNotContain(value => value.Id == 0, listener.Events);
    }

    [TestMethod]
    public void LineCompositeReportsOnlyDimensionsOpacityAndResourceCounts()
    {
        using TestEventListener listener = new();
        listener.Enable(EventLevel.Verbose, MapControlEventSource.Keywords.VectorTiles);
        MapControlEventSource.Log.VectorLineComposite(2, 800, 600, 4, 0.5, 9600000);
        CapturedEvent captured = listener.Single(88);
        Assert.AreSequenceEqual(new[] { "sourceCount", "width", "height", "samples", "opacity", "retainedBytes" }, captured.PayloadNames);
        Assert.AreSequenceEqual<object?>(new object?[] { 2, 800, 600, 4, 0.5, 9600000L }, captured.Payload);
        Assert.DoesNotContain(value => value.Id == 0, listener.Events);
    }

    [TestMethod]
    public void GlyphRangeCacheTrimmingReportsOnlyAggregateByteCounts()
    {
        using TestEventListener listener = new();
        listener.Enable(
            EventLevel.Informational,
            MapControlEventSource.Keywords.Tiles |
                MapControlEventSource.Keywords.VectorTiles);

        MapControlEventSource.Log.VectorGlyphRangeCacheTrimmed(3, 2048, 5, 4096);

        CapturedEvent captured = listener.Single(89);
        Assert.AreSequenceEqual(
            new[] { "evictedCount", "evictedBytes", "remainingCount", "remainingBytes" },
            captured.PayloadNames);
        Assert.AreSequenceEqual<object?>(new object?[] { 3, 2048L, 5, 4096L }, captured.Payload);
        Assert.DoesNotContain(value => value.Id == 0, listener.Events);
    }

    [TestMethod]
    public void AzureOverlayRefreshContainsOnlyLayerCounts()
    {
        using TestEventListener listener = new();
        listener.Enable(EventLevel.Informational, MapControlEventSource.Keywords.Tiles);
        MapControlEventSource.Log.AzureOverlayRefresh(1, 2, 3);
        CapturedEvent captured = listener.Single(87);
        Assert.AreSequenceEqual(new[] { "trafficLayers", "radarLayers", "infraredLayers" }, captured.PayloadNames);
        Assert.AreSequenceEqual<object?>(new object?[] { 1, 2, 3 }, captured.Payload);
        Assert.DoesNotContain(value => value.Id == 0, listener.Events);
    }

    [TestMethod]
    public void IconUploadPassDiagnosticsAreOptInAndContainOnlyCountsAndDurations()
    {
        using TestEventListener listener = new();
        listener.Enable(EventLevel.Informational, MapControlEventSource.Keywords.Icons);
        MapControlEventSource.Log.IconUploadPassTiming(1, 200, 1, 31, 0.5, 2.5);
        Assert.DoesNotContain(value => value.Id == 86, listener.Events);
        listener.Enable(EventLevel.Verbose, MapControlEventSource.Keywords.Icons);
        MapControlEventSource.Log.IconUploadPassTiming(1, 200, 1, 31, 0.5, 2.5);
        CapturedEvent captured = listener.Single(86);
        Assert.AreSequenceEqual(
            new[] { "queuedMapElements", "queuedVectorTextures", "uploadedMapElements", "uploadedVectorTextures",
             "renderLockMilliseconds", "totalMilliseconds" }, captured.PayloadNames);
        Assert.AreSequenceEqual<object?>(new object?[] { 1, 200, 1, 31, 0.5d, 2.5d }, captured.Payload);
        Assert.DoesNotContain(value => value.Id == 0, listener.Events);
    }

    [TestMethod]
    public void IconRasterDiagnosticsAreOptInAndContainOnlyNumericCounts()
    {
        using TestEventListener listener = new();
        listener.Enable(EventLevel.Informational, MapControlEventSource.Keywords.Icons);
        MapControlEventSource.Log.IconRasterized(7, 2, 48, 48, 320);
        Assert.DoesNotContain(value => value.Id == 85, listener.Events);
        listener.Enable(EventLevel.Verbose, MapControlEventSource.Keywords.Icons);
        MapControlEventSource.Log.IconRasterized(7, 2, 48, 48, 320);
        CapturedEvent captured = listener.Single(85);
        Assert.AreSequenceEqual(
            new[] { "textureId", "version", "pixelWidth", "pixelHeight", "nontransparentPixelCount" },
            captured.PayloadNames);
        Assert.AreSequenceEqual<object?>(new object?[] { 7L, 2L, 48, 48, 320 }, captured.Payload);
        Assert.DoesNotContain(value => value.Id == 0, listener.Events);
    }

    [TestMethod]
    public void SymbolUploadDiagnosticsAreOptInAndContainOnlyNumericCosts()
    {
        using TestEventListener listener = new();
        listener.Enable(EventLevel.Informational, MapControlEventSource.Keywords.Frames);
        MapControlEventSource.Log.SymbolInstanceUploadTiming(4, 12, 10, 2, 8, 65536, 1048576, 1.25);
        Assert.DoesNotContain(value => value.Id == 84, listener.Events);
        listener.Enable(EventLevel.Verbose, MapControlEventSource.Keywords.Frames);
        MapControlEventSource.Log.SymbolInstanceUploadTiming(4, 12, 10, 2, 8, 65536, 1048576, 1.25);
        CapturedEvent captured = listener.Single(84);
        Assert.AreSequenceEqual(
            new[] { "rendererId", "frameId", "uploadCount", "discardCount", "noOverwriteCount",
             "byteCount", "bufferBytes", "uploadMilliseconds" }, captured.PayloadNames);
        Assert.AreSequenceEqual<object?>(
            new object?[] { 4L, 12L, 10, 2, 8, 65536L, 1048576L, 1.25d }, captured.Payload);
        Assert.DoesNotContain(value => value.Id == 0, listener.Events);
    }

    [TestMethod]
    public void VectorMemoryDiagnosticsAreOptInNumericAndCorrelated()
    {
        using TestEventListener listener = new();
        listener.Enable(EventLevel.Informational, MapControlEventSource.Keywords.Frames);
        MapControlEventSource.Log.VectorRetainedMemory(4, 12, 100, 200, 300, 400, 1, 0);
        Assert.DoesNotContain(value => value.Id == 83, listener.Events);
        listener.Enable(EventLevel.Verbose, MapControlEventSource.Keywords.Frames);
        MapControlEventSource.Log.VectorRetainedMemory(4, 12, 100, 200, 300, 400, 1, 0);
        CapturedEvent captured = listener.Single(83);
        Assert.AreEqual("VectorRetainedMemory", captured.Name);
        Assert.AreSequenceEqual(
            new[] { "rendererId", "frameId", "decodedBytes", "symbolPayloadBytes",
             "projectionIndexBytes", "geometryBufferBytes",
             "runningPreparations", "completedPreparations" }, captured.PayloadNames);
        Assert.AreSequenceEqual<object?>(new object?[] { 4L, 12L, 100L, 200L, 300L, 400L, 1, 0 }, captured.Payload);
        Assert.DoesNotContain(value => value.Id == 0, listener.Events);
    }

    [TestMethod]
    public void TextureDisposalPreservesMixedWidthPayloadValues()
    {
        using TestEventListener listener = new();
        listener.Enable(EventLevel.Informational, MapControlEventSource.Keywords.Device);
        MapControlEventSource.Log.TextureDisposalSummary(12, 0x123456789L, 7);
        Assert.AreSequenceEqual<object?>(new object?[] { 12, 0x123456789L, 7 }, listener.Single(41).Payload);
    }

    [TestMethod]
    public void SymbolFallbackDiagnosticsContainOnlyStyleAndCounts()
    {
        using TestEventListener listener = new();
        listener.Enable(EventLevel.Verbose, MapControlEventSource.Keywords.VectorTiles);
        MapControlEventSource.Log.VectorSymbolFallbackSummary(1, 5, 3);
        CapturedEvent captured = listener.Single(82);
        Assert.AreEqual("VectorSymbolFallbackSummary", captured.Name);
        Assert.AreSequenceEqual(new[] { "style", "candidateTileCount", "coveredTileCount" }, captured.PayloadNames);
        Assert.AreSequenceEqual<object?>(new object?[] { 1, 5, 3 }, captured.Payload);
    }

    [TestMethod]
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Tests manifest generation for a fixed provider with primitive payloads, not arbitrary EventSource types.")]
    [UnconditionalSuppressMessage("Trimming", "IL2111", Justification = "Manifest generation inspects event metadata and never invokes inherited EventSource.Write overloads.")]
    public void ProviderManifestCanBeGenerated()
    {
        Assert.IsNull(MapControlEventSource.Log.ConstructionException);
        Assert.IsNotNull(EventSource.GenerateManifest(
            typeof(MapControlEventSource), null));
    }

    [TestMethod]
    public void SurfaceDiagnosticsExposeOnlyDimensionsScaleAndResourceCost()
    {
        using TestEventListener listener = new();
        listener.Enable(EventLevel.Informational, MapControlEventSource.Keywords.Device);
        MapControlEventSource.Log.RenderSurfaceChanged(1, 800, 600, 1.5, 1.5, 1200, 900, 8640000, 1);
        CapturedEvent captured = listener.Single(81);
        Assert.AreEqual("RenderSurfaceChanged", captured.Name);
        Assert.AreSequenceEqual(
            new[] { "rendererId", "logicalWidth", "logicalHeight", "scaleX", "scaleY", "pixelWidth", "pixelHeight", "bufferBytes", "sampleCount" },
            captured.PayloadNames);
        Assert.AreSequenceEqual<object?>(new object?[] { 1L, 800d, 600d, 1.5d, 1.5d, 1200, 900, 8640000L, 1 }, captured.Payload);
    }

    [TestMethod]
    public void ProviderHasStableName()
    {
        Assert.AreEqual(
            "WinUIEx-Maps-Rendering",
            MapControlEventSource.Log.Name);
        Assert.DoesNotContain(
            source => source.Name == "Microsoft-MapControl-Rendering",
            EventSource.GetSources());
    }

    [TestMethod]
    public void SupportedExtrusionsDoNotReportFlatFallbackDiagnostics()
    {
        byte[] json = Encoding.UTF8.GetBytes(
            """
            {"version":8,"layers":[{
              "id":"private-building-layer","type":"fill-extrusion","source-layer":"private-source",
              "paint":{
                "fill-extrusion-color":"#abc","fill-extrusion-opacity":0.8,
                "fill-extrusion-height":["get","private-height"],
                "fill-extrusion-base":["get","private-base"],
                "fill-extrusion-vertical-gradient":true
              }
            }]}
            """);
        using TestEventListener listener = new();
        listener.Enable(EventLevel.Warning, MapControlEventSource.Keywords.VectorTiles);
        VectorStyleCompatibility.Report(-1, json, VectorStyle.ParseCustom(json));
        Assert.DoesNotContain(value => value.Id == 75, listener.Events);
        listener.Enable(EventLevel.Informational, MapControlEventSource.Keywords.VectorTiles);
        VectorStyleCompatibility.Report(-1, json, VectorStyle.ParseCustom(json));
        var events = listener.Events.Where(value => value.Id == 75).ToArray();
        Assert.IsEmpty(events);
        Assert.DoesNotContain(value => value.Id == 0, listener.Events);
    }

    [TestMethod]
    public void VectorCacheAndMeshReuseReportOnlyVerboseAggregateCounts()
    {
        using TestEventListener listener = new();
        listener.Enable(EventLevel.Informational, MapControlEventSource.Keywords.VectorTiles);
        MapControlEventSource.Log.VectorCacheProtection(30, 20, 1);
        MapControlEventSource.Log.VectorExtrusionMeshReuse(4, 16, 2);
        MapControlEventSource.Log.VectorPointGlyphExpansion(180, 3600, 120);
        MapControlEventSource.Log.VectorSymbolPanReuse(12);
        MapControlEventSource.Log.VectorStyleChanged(1, 2);
        MapControlEventSource.Log.VectorStyleRebound(12, 1);
        Assert.DoesNotContain(value => value.Id is 97 or 98 or 99 or 101 or 102 or 103, listener.Events);
        listener.Enable(EventLevel.Verbose, MapControlEventSource.Keywords.VectorTiles);
        MapControlEventSource.Log.VectorCacheProtection(30, 20, 1);
        MapControlEventSource.Log.VectorExtrusionMeshReuse(4, 16, 2);
        MapControlEventSource.Log.VectorPointGlyphExpansion(180, 3600, 120);
        var protection = listener.Single(97);
        MapControlEventSource.Log.VectorSymbolPanReuse(12);
        var pan = listener.Single(101);
        MapControlEventSource.Log.VectorStyleChanged(1, 2);
        var update = listener.Single(102);
        Assert.AreSequenceEqual(new[] { "reusedAcquisition", "changedColorCount" }, update.PayloadNames);
        Assert.AreSequenceEqual(new object?[] { 1, 2 }, update.Payload);
        MapControlEventSource.Log.VectorStyleRebound(12, 1);
        var rebound = listener.Single(103);
        Assert.AreSequenceEqual(new[] { "retainedTiles", "compatibleGround" }, rebound.PayloadNames);
        Assert.AreSequenceEqual(new object?[] { 12, 1 }, rebound.Payload);
        Assert.AreSequenceEqual(new[] { "batchCount" }, pan.PayloadNames);
        Assert.AreSequenceEqual(new object?[] { 12 }, pan.Payload);
        Assert.AreSequenceEqual(new[] { "residentTiles", "protectedTiles", "distantSources" }, protection.PayloadNames);
        Assert.AreSequenceEqual(new object?[] { 30, 20, 1 }, protection.Payload);
        var reuse = listener.Single(98);
        Assert.AreSequenceEqual(new[] { "builtTiles", "reusedTiles", "fallbackBatches" }, reuse.PayloadNames);
        Assert.AreSequenceEqual(new object?[] { 4, 16, 2 }, reuse.Payload);
        var expansion = listener.Single(99);
        Assert.AreSequenceEqual(new[] { "runCount", "candidateGlyphs", "expandedGlyphs" }, expansion.PayloadNames);
        Assert.AreSequenceEqual(new object?[] { 180, 3600, 120 }, expansion.Payload);
        Assert.DoesNotContain(value => value.Id == 0, listener.Events);
    }

    [TestMethod]
    public void ExtrusionDiagnosticsAreGatedAndPreserveNativeByteWidths()
    {
        using TestEventListener listener = new();
        listener.Enable(EventLevel.Informational, MapControlEventSource.Keywords.VectorTiles);
        MapControlEventSource.Log.VectorExtrusionRenderBatch(10, 2, 0, 0x123456789L, 0x23456789AL);
        Assert.DoesNotContain(value => value.Id == 94, listener.Events);
        listener.Enable(EventLevel.Verbose, MapControlEventSource.Keywords.VectorTiles);
        MapControlEventSource.Log.VectorExtrusionRenderBatch(10, 2, 0, 0x123456789L, 0x23456789AL);
        var captured = listener.Single(94);
        Assert.AreSequenceEqual(new[] { "triangles", "draws", "evaluationFailures", "meshBytes", "targetBytes" }, captured.PayloadNames);
        Assert.AreSequenceEqual<object?>(new object?[] { 10, 2, 0, 0x123456789L, 0x23456789AL }, captured.Payload);
        MapControlEventSource.Log.VectorExtrusionPreparationFailed("InvalidDataException");
        Assert.AreSequenceEqual<object?>(new object?[] { "InvalidDataException" }, listener.Single(95).Payload);
        Assert.DoesNotContain(value => value.Id == 0, listener.Events);
    }

    [TestMethod]
    public void SkippedStyleComponentsReportOnlyParseReasonsAndCounts()
    {
        using TestEventListener listener = new();
        byte[] json = Encoding.UTF8.GetBytes(
            """
            {
              "version":8,
              "layers":[{
                "id":"private-layer",
                "type":"fill",
                "source-layer":"private-source",
                "filter":["unsupported-private-expression","private-value"]
              }]
            }
            """);
        VectorStyle parsed = VectorStyle.ParseCustom(json);
        Assert.AreEqual(1, parsed.UnsupportedLayerCount);
        listener.Enable(EventLevel.Warning, MapControlEventSource.Keywords.VectorTiles);
        VectorStyleCompatibility.Report(-1, json, parsed);
        Assert.DoesNotContain(value => value.Id == 75, listener.Events);

        listener.Enable(EventLevel.Informational, MapControlEventSource.Keywords.VectorTiles);
        VectorStyleCompatibility.Report(-1, json, parsed);
        CapturedEvent captured = listener.Single(75);
        Assert.AreSequenceEqual(
            new[] { "style", "issueKind", "construct", "count" }, captured.PayloadNames);
        Assert.AreSequenceEqual<object?>(new object?[] { -1, 5, "UnsupportedExpression", 1 }, captured.Payload);
        Assert.DoesNotContain(value => value.Id == 0, listener.Events);
    }

    [TestMethod]
    public void IgnoredTileEdgeLayoutReportsOnlySanitizedCompatibilityCounts()
    {
        using TestEventListener listener = new();
        listener.Enable(
            EventLevel.Informational,
            MapControlEventSource.Keywords.Tiles |
            MapControlEventSource.Keywords.VectorTiles);

        VectorStyleCompatibility.Report(-1, Encoding.UTF8.GetBytes(
            """
            {
              "layers": [
                {
                  "id": "private-layer",
                  "type": "symbol",
                  "source-layer": "private-source",
                  "layout": {
                    "text-field": "private-label",
                    "symbol-avoid-edges": true
                  }
                },
                {
                  "type": "symbol",
                  "layout": {"symbol-avoid-edges": false}
                }
              ]
            }
            """));

        CapturedEvent captured = listener.Single(75);
        Assert.AreEqual("VectorStyleCompatibilityIssue", captured.Name);
        Assert.AreSequenceEqual(
            new[] { "style", "issueKind", "construct", "count" },
            captured.PayloadNames);
        Assert.AreSequenceEqual<object?>(new object?[] { -1, 4, "symbol-avoid-edges", 2 }, captured.Payload);
    }

    [TestMethod]
    public void PublicControlHasWinUIExMapsIdentity()
    {
        Type controlType = typeof(global::WinUIEx.Maps.MapControl);

        Assert.AreEqual("WinUIEx.Maps.MapControl", controlType.FullName);
        Assert.AreEqual("WinUIEx.Maps", controlType.Assembly.GetName().Name);
        Assert.IsNull(Type.GetType("MapControl.MapControl, WinUIEx.Maps"));
    }

    [TestMethod]
    public void KeyEventsExposeStableIdsNamesAndPayloads()
    {
        using TestEventListener listener = new();
        listener.Enable();

        MapControlEventSource.Log.TileWaveStart(42, 7, 2, 12, 20, 8, 4, 8);
        MapControlEventSource.Log.TileRequestFailed(
            12,
            654,
            1582,
            2,
            42,
            401,
            "ServiceResponse",
            "AzureMapsRequestException");
        MapControlEventSource.Log.TileCacheEvicted(3, 786432, 133169152);
        MapControlEventSource.Log.TileUploadCommitSummary(6, 1, 1);
        MapControlEventSource.Log.LayersChanged("LayersAdd", 2, 2, 100003);
        MapControlEventSource.Log.CustomTileLayerConfigured(true, 256, 0, 19, false);
        MapControlEventSource.Log.CustomTileRequestFailed(
            4, 3, 2, 9, 404, "Network", "HttpRequestException");
        MapControlEventSource.Log.TextureDisposalSummary(12, 3145728, 0);
        MapControlEventSource.Log.TilePipelineBacklog(24, 3, 2, 1, 5);
        MapControlEventSource.Log.TileRequestTiming(1, 24, 30, 2, 4, 36, 8, 8);
        MapControlEventSource.Log.TileUploadTiming(8, 8, 0, 3, 1, 5, 1);
        MapControlEventSource.Log.RasterCoverageMilestone(
            1, 24, 3, "OpaqueCoverage", 48, 48, 48, 1250, 12582912, 48);
        MapControlEventSource.Log.TileSchedulerSummary(1, 24, 3, 48, 48, 48, 8, 0, 900);
        MapControlEventSource.Log.CameraHeadingTargetChanged(315, true);
        MapControlEventSource.Log.CameraPitchTargetChanged(45, false);
        MapControlEventSource.Log.VectorTileCommitSummary(6, 4, 1, 120, 7, 18, 4096);
        MapControlEventSource.Log.VectorStyleAssetsLoaded(
            6, 36, 5, 1400, 1024, 1024, 250);
        MapControlEventSource.Log.VectorSymbolRenderBatch(
            6, 120, 96, 2, 3, 12, 12);
        MapControlEventSource.Log.VectorGlyphRangeLoaded(6, 220, 74511, 80);
        MapControlEventSource.Log.VectorLabelRenderBatch(
            6, 840, 810, 2, 4, 42, 42);
        MapControlEventSource.Log.VectorGlyphRangeUnavailable(
            6, 256, 400, "AzureMapsRequestException", 75);
        MapControlEventSource.Log.VectorLabelCollisionSummary(
            6, 120, 80, 40, 215);
        MapControlEventSource.Log.VectorLineRenderBatch(
            6, 400, 360, 7200, 2, 24);
        MapControlEventSource.Log.VectorLineFallbackSummary(
            6, 18, 12, 6, 3);
        MapControlEventSource.Log.VectorPolygonRenderBatch(
            6, 250, 220, 4800, 3, 4, 16);
        MapControlEventSource.Log.VectorGeometryFallbackOpacitySummary(
            6, 1, 18, 8, 2, 0.25, 1);
        MapControlEventSource.Log.VectorLineSymbolPlacementSummary(
            6, 240, 180, 150);
        MapControlEventSource.Log.VectorGeometryFrameCacheSummary(
            6, 1, 1, 750000, 12000000);
        MapControlEventSource.Log.VectorGeometryDeferredRebuildSummary(
            6, 1, 2, 96, -24);
        MapControlEventSource.Log.VectorGeometryPreparationSummary(
            6, 1, 750000, 120000, 85.5, 4.25);
        MapControlEventSource.Log.VectorLabelTextureReadinessSummary(
            6, 12, 84);
        MapControlEventSource.Log.VectorLabelFadeSummary(
            6, 8, 42);
        MapControlEventSource.Log.VectorLineDecorationSummary(
            6, 2, 14, 112);
        MapControlEventSource.Log.VectorPolygonDecorationSummary(
            6, 9, 180, 72);
        MapControlEventSource.Log.VectorAdvancedLineStyleSummary(
            6, 3, 4, 5, 6, 7);
        MapControlEventSource.Log.VectorAdvancedSymbolStyleSummary(
            6, 8, 9, 10, 11, 12);
        MapControlEventSource.Log.CameraViewChangeRequested(1, true, false, true);
        MapControlEventSource.Log.TextScaleFactorChanged(1.5, true);
        MapControlEventSource.Log.AccessibilitySnapshotPublished(
            6, 40, 32, 8, 24);
        MapControlEventSource.Log.AccessibilityAnnouncementDecision(8, 1, true);
        MapControlEventSource.Log.AnimationsEnabledChanged(false);
        MapControlEventSource.Log.VectorStyleCompatibilityIssue(
            -1, 2, "text-max-width", 767);
        MapControlEventSource.Log.VectorSymbolWorkingMemoryReleased(
            15, 32768, 65536, 4096, 512);

        CapturedEvent wave = listener.Single(11);
        Assert.AreEqual("TileWaveStart", wave.Name);
        Assert.AreSequenceEqual(
            new[] { "generation", "sceneVersion", "style", "tileZoom", "requiredCount",
             "cacheHitCount", "pendingCount", "batchCount" },
            wave.PayloadNames);
        Assert.AreEqual(42L, wave.Payload[0]);

        CapturedEvent failure = listener.Single(13);
        Assert.AreEqual("TileRequestFailed", failure.Name);
        Assert.AreSequenceEqual(
            new[] { "zoom", "x", "y", "style", "generation", "statusCode", "failureKind",
             "exceptionType" },
            failure.PayloadNames);
        Assert.AreEqual(42L, failure.Payload[4]);
        Assert.AreEqual(401, failure.Payload[5]);
        Assert.AreEqual("ServiceResponse", failure.Payload[6]);

        CapturedEvent eviction = listener.Single(20);
        Assert.AreEqual("TileCacheEvicted", eviction.Name);
        Assert.AreEqual(3, eviction.Payload[0]);

        CapturedEvent commit = listener.Single(31);
        Assert.AreEqual("TileUploadCommitSummary", commit.Name);
        Assert.AreSequenceEqual(
            new[] { "acceptedCount", "staleDroppedCount", "duplicateDroppedCount" },
            commit.PayloadNames);
        Assert.AreEqual(6, commit.Payload[0]);

        CapturedEvent layers = listener.Single(32);
        Assert.AreEqual("LayersChanged", layers.Name);
        Assert.AreSequenceEqual(
            new[] { "operation", "layerCount", "mapElementsLayerCount", "elementCount" },
            layers.PayloadNames);
        Assert.AreEqual("LayersAdd", layers.Payload[0]);
        Assert.AreEqual(2, layers.Payload[1]);
        Assert.AreEqual(100003, layers.Payload[3]);

        CapturedEvent customConfiguration = listener.Single(33);
        Assert.AreEqual("CustomTileLayerConfigured", customConfiguration.Name);
        Assert.AreSequenceEqual(
            new[] { "added", "tileSize", "minimumSourceZoom", "maximumSourceZoom", "isTms" },
            customConfiguration.PayloadNames);
        CapturedEvent customFailure = listener.Single(37);
        Assert.AreEqual("CustomTileRequestFailed", customFailure.Name);
        Assert.DoesNotContain(
            name => name.Contains("url", StringComparison.OrdinalIgnoreCase),
            customFailure.PayloadNames);
        CapturedEvent disposal = listener.Single(41);
        Assert.AreEqual("TextureDisposalSummary", disposal.Name);
        Assert.AreSequenceEqual(
            new[] { "disposedCount", "disposedBytes", "remainingCount" },
            disposal.PayloadNames);
        Assert.AreEqual(12, disposal.Payload[0]);
        Assert.AreEqual(3145728L, disposal.Payload[1]);
        Assert.AreEqual(0, disposal.Payload[2]);
        CapturedEvent backlog = listener.Single(42);
        Assert.AreEqual("TilePipelineBacklog", backlog.Name);
        Assert.AreSequenceEqual(
            new[] { "generation", "decodedQueueCount", "completedQueueCount",
             "disposalQueueCount", "occupiedUploadSlots" },
            backlog.PayloadNames);
        Assert.AreEqual(24L, backlog.Payload[0]);
        Assert.AreEqual(5, backlog.Payload[4]);
        CapturedEvent requestTiming = listener.Single(43);
        Assert.AreSequenceEqual(
            new[] { "sourceKind", "generation", "downloadMilliseconds", "decodeMilliseconds",
             "uploadWaitMilliseconds", "totalMilliseconds", "activeRequests", "peakRequests" },
            requestTiming.PayloadNames);
        CapturedEvent uploadTiming = listener.Single(44);
        Assert.AreSequenceEqual(
            new[] { "uploadedCount", "queueStartCount", "queueRemainingCount",
             "textureCreateMilliseconds", "renderLockWaitMilliseconds",
             "totalMilliseconds", "renderWakeCount" },
            uploadTiming.PayloadNames);
        CapturedEvent coverage = listener.Single(45);
        Assert.AreEqual("OpaqueCoverage", coverage.Payload[3]);
        Assert.DoesNotContain(
            name => name.Contains("url", StringComparison.OrdinalIgnoreCase),
            coverage.PayloadNames);
        CapturedEvent scheduler = listener.Single(46);
        Assert.AreEqual(8, scheduler.Payload[6]);
        CapturedEvent heading = listener.Single(47);
        Assert.AreSequenceEqual(
            new[] { "heading", "isImmediate" },
            heading.PayloadNames);
        Assert.AreEqual(315d, heading.Payload[0]);
        Assert.AreEqual(true, heading.Payload[1]);
        CapturedEvent pitch = listener.Single(48);
        Assert.AreSequenceEqual(
            new[] { "pitch", "isImmediate" },
            pitch.PayloadNames);
        Assert.AreEqual(45d, pitch.Payload[0]);
        Assert.AreEqual(false, pitch.Payload[1]);
        CapturedEvent vectorCommit = listener.Single(49);
        Assert.AreSequenceEqual(
            new[] { "style", "acceptedCount", "staleDroppedCount", "acceptedPointCount",
             "preparedSpriteCount", "cacheEntryCount", "cacheBytes" },
            vectorCommit.PayloadNames);
        Assert.AreEqual(120, vectorCommit.Payload[3]);
        CapturedEvent styleAssets = listener.Single(50);
        Assert.AreSequenceEqual(
            new[] { "style", "symbolLayerCount", "unsupportedLayerCount",
             "spriteEntryCount", "atlasWidth", "atlasHeight",
             "durationMilliseconds" },
            styleAssets.PayloadNames);
        Assert.AreEqual(5, styleAssets.Payload[2]);
        CapturedEvent vectorBatch = listener.Single(51);
        Assert.AreSequenceEqual(
            new[] { "style", "candidateCount", "drawableCount", "evaluationFailureCount",
             "unavailableSpriteCount", "textureBatchCount", "drawCallCount" },
            vectorBatch.PayloadNames);
        Assert.AreEqual(96, vectorBatch.Payload[2]);
        CapturedEvent glyphRange = listener.Single(52);
        Assert.AreSequenceEqual(
            new[] { "style", "glyphCount", "encodedByteCount", "durationMilliseconds" },
            glyphRange.PayloadNames);
        Assert.AreEqual(220, glyphRange.Payload[1]);
        CapturedEvent labelBatch = listener.Single(53);
        Assert.AreSequenceEqual(
            new[] { "style", "candidateGlyphCount", "drawableGlyphCount",
             "evaluationFailureCount", "unavailableGlyphCount",
             "textureBatchCount", "drawCallCount" },
            labelBatch.PayloadNames);
        Assert.AreEqual(810, labelBatch.Payload[2]);
        CapturedEvent unavailableGlyphRange = listener.Single(54);
        Assert.AreSequenceEqual(
            new[] { "style", "rangeStart", "statusCode", "exceptionType",
             "durationMilliseconds" },
            unavailableGlyphRange.PayloadNames);
        Assert.AreEqual(256, unavailableGlyphRange.Payload[1]);
        Assert.AreEqual(400, unavailableGlyphRange.Payload[2]);
        CapturedEvent labelCollisions = listener.Single(55);
        Assert.AreSequenceEqual(
            new[] { "style", "candidateLabelCount", "acceptedLabelCount",
             "suppressedLabelCount", "suppressedGlyphCount" },
            labelCollisions.PayloadNames);
        Assert.AreEqual(120, labelCollisions.Payload[1]);
        Assert.AreEqual(80, labelCollisions.Payload[2]);
        Assert.AreEqual(40, labelCollisions.Payload[3]);
        Assert.AreEqual(215, labelCollisions.Payload[4]);
        CapturedEvent vectorLines = listener.Single(56);
        Assert.AreSequenceEqual(
            new[] { "style", "candidateLineCount", "drawableLineCount", "triangleCount",
             "evaluationFailureCount", "drawCallCount" },
            vectorLines.PayloadNames);
        Assert.AreEqual(400, vectorLines.Payload[1]);
        Assert.AreEqual(360, vectorLines.Payload[2]);
        Assert.AreEqual(7200, vectorLines.Payload[3]);
        CapturedEvent lineFallback = listener.Single(57);
        Assert.AreSequenceEqual(
            new[] { "style", "candidateInstanceCount", "drawnInstanceCount",
             "suppressedDistantInstanceCount", "maximumZoomDifference" },
            lineFallback.PayloadNames);
        Assert.AreEqual(18, lineFallback.Payload[1]);
        Assert.AreEqual(12, lineFallback.Payload[2]);
        Assert.AreEqual(6, lineFallback.Payload[3]);
        Assert.AreEqual(3d, lineFallback.Payload[4]);
        CapturedEvent vectorPolygons = listener.Single(58);
        Assert.AreSequenceEqual(
            new[] { "style", "candidatePolygonCount", "drawablePolygonCount",
             "triangleCount", "evaluationFailureCount",
             "suppressedFallbackInstanceCount", "drawCallCount" },
            vectorPolygons.PayloadNames);
        Assert.AreEqual(250, vectorPolygons.Payload[1]);
        Assert.AreEqual(220, vectorPolygons.Payload[2]);
        Assert.AreEqual(4800, vectorPolygons.Payload[3]);
        CapturedEvent fallbackOpacity = listener.Single(59);
        Assert.AreSequenceEqual(
            new[] { "style", "geometryKind", "fallbackInstanceCount",
             "fadedInstanceCount", "suppressedInstanceCount",
             "minimumOpacity", "maximumOpacity" },
            fallbackOpacity.PayloadNames);
        Assert.AreEqual(1, fallbackOpacity.Payload[1]);
        Assert.AreEqual(8, fallbackOpacity.Payload[3]);
        Assert.AreEqual(0.25d, fallbackOpacity.Payload[5]);
        CapturedEvent lineSymbols = listener.Single(60);
        Assert.AreSequenceEqual(
            new[] { "style", "candidateComponentCount", "projectedComponentCount",
             "drawnComponentCount" },
            lineSymbols.PayloadNames);
        Assert.AreEqual(240, lineSymbols.Payload[1]);
        Assert.AreEqual(180, lineSymbols.Payload[2]);
        Assert.AreEqual(150, lineSymbols.Payload[3]);
        CapturedEvent geometryFrameCache = listener.Single(61);
        Assert.AreSequenceEqual(
            new[] { "style", "geometryKind", "reused", "vertexCount", "retainedBytes" },
            geometryFrameCache.PayloadNames);
        Assert.AreEqual(1, geometryFrameCache.Payload[1]);
        Assert.AreEqual(1, geometryFrameCache.Payload[2]);
        Assert.AreEqual(750000, geometryFrameCache.Payload[3]);
        Assert.AreEqual(12000000L, geometryFrameCache.Payload[4]);
        CapturedEvent deferredGeometry = listener.Single(62);
        Assert.AreSequenceEqual(
            new[] { "style", "geometryKind", "pendingTileCount", "offsetX", "offsetY" },
            deferredGeometry.PayloadNames);
        Assert.AreEqual(2, deferredGeometry.Payload[2]);
        Assert.AreEqual(96d, deferredGeometry.Payload[3]);
        Assert.AreEqual(-24d, deferredGeometry.Payload[4]);
        CapturedEvent preparedGeometry = listener.Single(63);
        Assert.AreSequenceEqual(
            new[] { "style", "accepted", "lineVertexCount", "polygonVertexCount",
             "preparationMilliseconds", "uploadMilliseconds" },
            preparedGeometry.PayloadNames);
        Assert.AreEqual(1, preparedGeometry.Payload[1]);
        Assert.AreEqual(750000, preparedGeometry.Payload[2]);
        Assert.AreEqual(120000, preparedGeometry.Payload[3]);
        Assert.AreEqual(85.5d, preparedGeometry.Payload[4]);
        CapturedEvent labelReadiness = listener.Single(64);
        Assert.AreSequenceEqual(
            new[] { "style", "pendingLabelCount", "pendingGlyphCount" },
            labelReadiness.PayloadNames);
        Assert.AreEqual(12, labelReadiness.Payload[1]);
        Assert.AreEqual(84, labelReadiness.Payload[2]);
        CapturedEvent labelFade = listener.Single(65);
        Assert.AreSequenceEqual(
            new[] { "style", "fadingLabelCount", "fadingGlyphCount" },
            labelFade.PayloadNames);
        Assert.AreEqual(8, labelFade.Payload[1]);
        Assert.AreEqual(42, labelFade.Payload[2]);
        CapturedEvent lineDecoration = listener.Single(66);
        Assert.AreSequenceEqual(
            new[] { "style", "decorationKind", "candidateLineCount",
             "drawablePrimitiveCount" },
            lineDecoration.PayloadNames);
        Assert.AreEqual(2, lineDecoration.Payload[1]);
        Assert.AreEqual(14, lineDecoration.Payload[2]);
        Assert.AreEqual(112, lineDecoration.Payload[3]);
        CapturedEvent polygonDecoration = listener.Single(67);
        Assert.AreSequenceEqual(
            new[] { "style", "patternedPolygonCount", "patternTriangleCount",
             "outlineTriangleCount" },
            polygonDecoration.PayloadNames);
        Assert.AreEqual(9, polygonDecoration.Payload[1]);
        Assert.AreEqual(180, polygonDecoration.Payload[2]);
        Assert.AreEqual(72, polygonDecoration.Payload[3]);
        CapturedEvent advancedLine = listener.Single(68);
        Assert.AreSequenceEqual(
            new[] { "style", "offsetLineCount", "gapLineCount",
             "gradientLineCount", "blurredLineCount", "miterLineCount" },
            advancedLine.PayloadNames);
        Assert.AreEqual(3, advancedLine.Payload[1]);
        Assert.AreEqual(4, advancedLine.Payload[2]);
        Assert.AreEqual(5, advancedLine.Payload[3]);
        Assert.AreEqual(6, advancedLine.Payload[4]);
        Assert.AreEqual(7, advancedLine.Payload[5]);
        CapturedEvent advancedSymbol = listener.Single(69);
        Assert.AreSequenceEqual(
            new[] { "style", "rotatedIconCount", "tintedIconCount",
             "fittedIconCount", "sortedSymbolCount",
             "collisionOverrideSymbolCount" },
            advancedSymbol.PayloadNames);
        Assert.AreEqual(8, advancedSymbol.Payload[1]);
        Assert.AreEqual(9, advancedSymbol.Payload[2]);
        Assert.AreEqual(10, advancedSymbol.Payload[3]);
        Assert.AreEqual(11, advancedSymbol.Payload[4]);
        Assert.AreEqual(12, advancedSymbol.Payload[5]);
        CapturedEvent viewChange = listener.Single(70);
        Assert.AreEqual("CameraViewChangeRequested", viewChange.Name);
        Assert.AreSequenceEqual(
            new[] { "animationKind", "hasZoomLevel", "hasHeading", "hasPitch" },
            viewChange.PayloadNames);
        Assert.AreEqual(1, viewChange.Payload[0]);
        Assert.AreEqual(true, viewChange.Payload[1]);
        Assert.AreEqual(false, viewChange.Payload[2]);
        Assert.AreEqual(true, viewChange.Payload[3]);
        CapturedEvent textScale = listener.Single(71);
        Assert.AreEqual("TextScaleFactorChanged", textScale.Name);
        Assert.AreSequenceEqual(
            new[] { "textScaleFactor", "isEnabled" },
            textScale.PayloadNames);
        Assert.AreEqual(1.5d, textScale.Payload[0]);
        Assert.AreEqual(true, textScale.Payload[1]);
        CapturedEvent accessibilitySnapshot = listener.Single(72);
        Assert.AreSequenceEqual(
            new[] { "style", "candidateCount", "deduplicatedCount", "publishedCount",
             "sceneVersion" },
            accessibilitySnapshot.PayloadNames);
        Assert.AreEqual(8, accessibilitySnapshot.Payload[3]);
        Assert.AreEqual(24L, accessibilitySnapshot.Payload[4]);
        CapturedEvent accessibilityAnnouncement = listener.Single(73);
        Assert.AreSequenceEqual(
            new[] { "featureCount", "reason", "raised" },
            accessibilityAnnouncement.PayloadNames);
        Assert.AreEqual(true, accessibilityAnnouncement.Payload[2]);
        CapturedEvent animationsEnabled = listener.Single(74);
        Assert.AreEqual("AnimationsEnabledChanged", animationsEnabled.Name);
        Assert.AreSequenceEqual(
            new[] { "animationsEnabled" },
            animationsEnabled.PayloadNames);
        Assert.AreEqual(false, animationsEnabled.Payload[0]);
        CapturedEvent compatibility = listener.Single(75);
        Assert.AreEqual("VectorStyleCompatibilityIssue", compatibility.Name);
        Assert.AreSequenceEqual(
            new[] { "style", "issueKind", "construct", "count" },
            compatibility.PayloadNames);
        Assert.AreEqual(-1, compatibility.Payload[0]);
        Assert.AreEqual(2, compatibility.Payload[1]);
        Assert.AreEqual("text-max-width", compatibility.Payload[2]);
        Assert.AreEqual(767, compatibility.Payload[3]);
        CapturedEvent workingMemory = listener.Single(76);
        Assert.AreEqual(
            "VectorSymbolWorkingMemoryReleased",
            workingMemory.Name);
        Assert.AreSequenceEqual(
            new[] { "instanceBufferCount", "instanceCapacity", "placementCapacity",
             "collisionCapacity", "accessibilityCapacity" },
            workingMemory.PayloadNames);
        Assert.AreEqual(15, workingMemory.Payload[0]);
        Assert.AreEqual(32768, workingMemory.Payload[1]);
        Assert.AreEqual(65536, workingMemory.Payload[2]);
        Assert.AreEqual(4096, workingMemory.Payload[3]);
        Assert.AreEqual(512, workingMemory.Payload[4]);
        Assert.AreEqual(4.25d, preparedGeometry.Payload[5]);
        Assert.DoesNotContain(captured => captured.Id == 0, listener.Events);
    }

    [TestMethod]
    public void EventIdsAreUniqueAndContiguous()
    {
        EventAttribute[] events = GetProviderMethods()
            .Select(method => method.GetCustomAttribute<EventAttribute>())
            .OfType<EventAttribute>()
            .ToArray();

        Assert.AreSequenceEqual(
            Enumerable.Range(1, 117),
            events.Select(attribute => attribute.EventId).Order());
        Assert.AreEqual(events.Length, events.Select(attribute => attribute.EventId).Distinct().Count());
    }

    [TestMethod]
    public void IdentifyReportsOnlyOptInCountsAndTiming()
    {
        using TestEventListener listener = new();
        listener.Enable(EventLevel.Informational, MapControlEventSource.Keywords.Frames);
        MapControlEventSource.Log.IdentifyQuery(1, 1, 0.1);
        Assert.DoesNotContain(value => value.Id == 100, listener.Events);
        listener.Enable(EventLevel.Verbose, MapControlEventSource.Keywords.Frames);
        MapControlEventSource.Log.IdentifyQuery(0, 3, 0.125);
        var query = listener.Single(100);
        Assert.AreSequenceEqual(new[] { "topOnly", "hitCount", "elapsedMilliseconds" }, query.PayloadNames);
        Assert.AreSequenceEqual(new object?[] { 0, 3, 0.125 }, query.Payload);
    }

    [TestMethod]
    public void FrameTimingsAreOptInNumericAndCorrelated()
    {
        using TestEventListener listener = new();
        listener.Enable();
        MapControlEventSource.Log.RenderFrameTiming(4, 12, 1, 2, 3, 4, 5, 15);
        MapControlEventSource.Log.MapFrameStageTiming(4, 12, 1, 2, 3, 4, 5, 6, 7);
        MapControlEventSource.Log.GeometryStreamUploadTiming(4, 12, 10, 2, 8, 524280, 1.25);
        CapturedEvent frame = listener.Single(77);
        Assert.AreSequenceEqual(
            new[] { "rendererId", "frameId", "renderLockMilliseconds", "renderMilliseconds",
             "captureMilliseconds", "presentMilliseconds", "handoffMilliseconds",
             "totalMilliseconds" },
            frame.PayloadNames);
        CapturedEvent stages = listener.Single(78);
        Assert.AreSequenceEqual(
            new[] { "rendererId", "frameId", "cameraMilliseconds", "commitMilliseconds",
             "rasterMilliseconds", "polygonMilliseconds", "lineMilliseconds",
             "symbolMilliseconds", "otherMilliseconds" },
            stages.PayloadNames);
        Assert.AreEqual(4L, frame.Payload[0]);
        Assert.AreEqual(12L, frame.Payload[1]);
        Assert.AreEqual(15d, frame.Payload[7]);
        Assert.AreEqual(frame.Payload[0], stages.Payload[0]);
        Assert.AreEqual(frame.Payload[1], stages.Payload[1]);
        Assert.AreEqual(7d, stages.Payload[8]);
        CapturedEvent uploads = listener.Single(80);
        Assert.AreEqual("GeometryStreamUploadTiming", uploads.Name);
        Assert.AreSequenceEqual(
            new[] { "rendererId", "frameId", "uploadCount", "discardCount",
             "noOverwriteCount", "byteCount", "uploadMilliseconds" },
            uploads.PayloadNames);
        Assert.AreEqual(frame.Payload[0], uploads.Payload[0]);
        Assert.AreEqual(frame.Payload[1], uploads.Payload[1]);
        Assert.AreEqual(10, uploads.Payload[2]);
        Assert.AreEqual(2, uploads.Payload[3]);
        Assert.AreEqual(8, uploads.Payload[4]);
        Assert.AreEqual(524280L, uploads.Payload[5]);
        Assert.AreEqual(1.25d, uploads.Payload[6]);
        foreach (string name in new[] { "RenderFrameTiming", "MapFrameStageTiming", "GeometryStreamUploadTiming" })
        {
            MethodInfo method = GetProviderMethods().Single(m => m.Name == name);
            EventAttribute attribute = method.GetCustomAttribute<EventAttribute>()!;
            Assert.AreEqual(EventLevel.Verbose, attribute.Level);
            Assert.AreEqual(MapControlEventSource.Keywords.Frames, attribute.Keywords);
            Assert.IsTrue(method.GetParameters().All(parameter =>
                parameter.ParameterType == typeof(int) ||
                parameter.ParameterType == typeof(long) ||
                parameter.ParameterType == typeof(double)));
        }
        Assert.DoesNotContain(captured => captured.Id == 0, listener.Events);
    }

    [TestMethod]
    public void PipelineStageFailurePreservesSanitizedDiagnosticBoundaries()
    {
        using TestEventListener listener = new();
        listener.Enable();
        MapControlEventSource.Log.TilePipelineStageFailed(
            0, 12, 669, 1430, 3, 1, nameof(InvalidOperationException), -1);
        CapturedEvent failure = listener.Single(79);
        Assert.AreSequenceEqual(
            new[] { "sourceKind", "zoom", "x", "y", "generation", "stage", "exceptionType", "hresult" },
            failure.PayloadNames);
        Assert.AreEqual(3L, failure.Payload[4]);
        Assert.AreEqual(1, failure.Payload[5]);
        Assert.AreEqual(nameof(InvalidOperationException), failure.Payload[6]);
        Assert.AreEqual(-1, failure.Payload[7]);
        Assert.DoesNotContain(captured => captured.Id == 0, listener.Events);
    }

    [TestMethod]
    public void GlyphBackpressureReportsOnlyCountsAtVerboseVectorLevel()
    {
        using TestEventListener listener = new();
        listener.Enable(EventLevel.Informational);
        MapControlEventSource.Log.VectorGlyphRangeBackpressure(32, 7);
        Assert.DoesNotContain(captured => captured.Id is 0 or 96, listener.Events);
        listener.Enable(EventLevel.Verbose, MapControlEventSource.Keywords.Device);
        MapControlEventSource.Log.VectorGlyphRangeBackpressure(32, 7);
        Assert.DoesNotContain(captured => captured.Id is 0 or 96, listener.Events);
        listener.Enable(EventLevel.Verbose, MapControlEventSource.Keywords.VectorTiles);
        MapControlEventSource.Log.VectorGlyphRangeBackpressure(32, 7);
        var captured = listener.Single(96);
        Assert.AreSequenceEqual(new[] { "pendingRangeCount", "waitingRequestCount" }, captured.PayloadNames);
        Assert.AreSequenceEqual<object?>(new object?[] { 32, 7 }, captured.Payload);
        Assert.DoesNotContain(item => item.Id == 0, listener.Events);
    }

    [TestMethod]
    public void InformationalTracingDoesNotEmitFrameTimings()
    {
        using TestEventListener listener = new();
        listener.Enable(EventLevel.Informational);
        MapControlEventSource.Log.RenderFrameTiming(4, 12, 1, 2, 3, 4, 5, 15);
        MapControlEventSource.Log.MapFrameStageTiming(4, 12, 1, 2, 3, 4, 5, 6, 7);
        MapControlEventSource.Log.GeometryStreamUploadTiming(4, 12, 10, 2, 8, 524280, 1.25);
        Assert.DoesNotContain(captured => captured.Id is 77 or 78 or 80, listener.Events);
    }

    [TestMethod]
    public void GeometryStreamTimingRequiresFramesKeyword()
    {
        using TestEventListener listener = new();
        listener.Enable(EventLevel.Verbose, MapControlEventSource.Keywords.Device);
        MapControlEventSource.Log.GeometryStreamUploadTiming(4, 12, 10, 2, 8, 524280, 1.25);
        Assert.DoesNotContain(captured => captured.Id is 0 or 80, listener.Events);
        listener.Enable(EventLevel.Verbose, (EventKeywords)0x400);
        MapControlEventSource.Log.GeometryStreamUploadTiming(4, 12, 10, 2, 8, 524280, 1.25);
        Assert.AreEqual("GeometryStreamUploadTiming", listener.Single(80).Name);
    }

    [TestMethod]
    public void ErrorEventsDoNotExposeTokenOrUrlPayloads()
    {
        const string secret = "SECRET-MAP-TOKEN-DO-NOT-LOG";
        using TestEventListener listener = new();
        listener.Enable();

        MapControlEventSource.Log.TileRequestFailed(
            4,
            3,
            2,
            (int)MapStyle.Road,
            17,
            0,
            "Network",
            typeof(HttpRequestException).FullName!);
        MapControlEventSource.Log.AttributionRequestFailed(
            (int)MapStyle.Road,
            4,
            403,
            "ServiceResponse",
            "AzureMapsRequestException");
        MapControlEventSource.Log.CustomTileRequestFailed(
            4,
            3,
            2,
            17,
            0,
            "Network",
            typeof(HttpRequestException).FullName!);

        MethodInfo[] eventMethods = GetProviderMethods()
            .Where(method => method.GetCustomAttribute<EventAttribute>() is not null)
            .ToArray();
        Assert.DoesNotContain(
            parameter =>
                parameter.Name!.Contains("token", StringComparison.OrdinalIgnoreCase) ||
                parameter.Name.Contains("url", StringComparison.OrdinalIgnoreCase) ||
                parameter.Name.Contains("query", StringComparison.OrdinalIgnoreCase) ||
                parameter.Name.Contains("sourceLayer", StringComparison.OrdinalIgnoreCase) ||
                parameter.Name.Contains("propertyName", StringComparison.OrdinalIgnoreCase) ||
                parameter.Name.Contains("spriteName", StringComparison.OrdinalIgnoreCase),
            eventMethods.SelectMany(method => method.GetParameters()));

        string payloadText = string.Join(
            "|",
            listener.Events.SelectMany(captured => captured.Payload)
                .Select(value => value?.ToString() ?? string.Empty));
        Assert.DoesNotContain(secret, payloadText, StringComparison.Ordinal);
    }

    [TestMethod]
    public void RemovedMapServiceErrorApiIsNotPublic()
    {
        Type controlType = typeof(global::WinUIEx.Maps.MapControl);

        Assert.IsNull(controlType.GetEvent("MapServiceErrorOccurred"));
        Assert.IsNull(Type.GetType("MapControl.MapControlMapServiceErrorOccurredEventArgs, WinUIEx.Maps"));
    }

    [TestMethod]
    public void MapControlDoesNotExposeDisposalState()
    {
        Type controlType = typeof(global::WinUIEx.Maps.MapControl);

        Assert.IsFalse(typeof(IDisposable).IsAssignableFrom(controlType));
        Assert.IsNull(controlType.GetMethod(
            "Dispose",
            BindingFlags.Instance | BindingFlags.Public));
    }

    [TestMethod]
    public void XamlRootChangedSubscriptionDoesNotRetainControlOrRoot()
    {
        Type controlType = typeof(global::WinUIEx.Maps.MapControl);
        Type subscriptionType = controlType.GetNestedType(
            "WeakXamlRootChangedSubscription",
            BindingFlags.NonPublic)!;

        Assert.IsNotNull(subscriptionType);
        FieldInfo[] fields = subscriptionType.GetFields(
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.DoesNotContain(
            field => field.FieldType == controlType ||
                field.FieldType == typeof(Microsoft.UI.Xaml.XamlRoot),
            fields);
    }

    [TestMethod]
    public void MapIconServiceDoesNotOwnXamlRoot()
    {
        Type serviceType = typeof(MapIconService);
        FieldInfo[] fields = serviceType.GetFields(
            BindingFlags.Instance | BindingFlags.NonPublic);
        MethodInfo[] methods = serviceType.GetMethods(
            BindingFlags.Instance |
            BindingFlags.Public |
            BindingFlags.NonPublic |
            BindingFlags.DeclaredOnly);

        Assert.DoesNotContain(
            field => ContainsXamlRoot(field.FieldType),
            fields);
        Assert.DoesNotContain(
            method => ContainsXamlRoot(method.ReturnType) ||
                method.GetParameters().Any(parameter =>
                    ContainsXamlRoot(parameter.ParameterType)),
            methods);
    }

    private static bool ContainsXamlRoot(Type type) =>
        type == typeof(Microsoft.UI.Xaml.XamlRoot) ||
        type.GenericTypeArguments.Any(ContainsXamlRoot);

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "DeclaredOnly excludes the reflection-based Write overloads on EventSource.")]
    [UnconditionalSuppressMessage("Trimming", "IL2111", Justification = "Only the provider's declared event metadata is inspected, never inherited Write methods.")]
    private static MethodInfo[] GetProviderMethods() =>
        typeof(MapControlEventSource).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly);

    private sealed class TestEventListener : EventListener
    {
        private readonly ConcurrentQueue<CapturedEvent> _events = new();

        internal IEnumerable<CapturedEvent> Events => _events;

        internal void Enable(
            EventLevel level = EventLevel.Verbose,
            EventKeywords keywords = EventKeywords.All)
        {
            EnableEvents(
                MapControlEventSource.Log,
                level,
                keywords);
        }

        internal CapturedEvent Single(int eventId)
        {
            CapturedEvent[] matches = _events.Where(captured => captured.Id == eventId).ToArray();
            Assert.IsTrue(
                matches.Length == 1,
                $"Expected event {eventId}; captured: {string.Join(
                    "; ",
                    _events.Select(captured =>
                        $"{captured.Id}:{captured.Name} [{string.Join(", ", captured.Payload)}]"))}");
            return matches[0];
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            if (eventData.EventSource.Name != MapControlEventSource.ProviderName)
            {
                return;
            }

            _events.Enqueue(new CapturedEvent(
                eventData.EventId,
                eventData.EventName ?? string.Empty,
                eventData.PayloadNames?.ToArray() ?? [],
                eventData.Payload?.ToArray() ?? []));
        }
    }

    private sealed record CapturedEvent(
        int Id,
        string Name,
        IReadOnlyList<string> PayloadNames,
        IReadOnlyList<object?> Payload);
}
