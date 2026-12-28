using WinUIEx.Maps.Rendering;
using WinUIEx.Maps.Tests.UITestHelpers;

namespace WinUIEx.Maps.Tests;

[TestClass]
[DoNotParallelize]
public sealed class VectorGeometryPreparationTests
{
    [TestMethod]
    public void WarmPanKeepsPreparingAcrossCoveredSceneBoundary()
    {
        TileId first = new(4, 4, 6);
        TileId next = first with { X = first.X + 1 };
        const double zoom = 5.5;
        byte[] bytes = new MapboxVectorTileBuilder()
            .AddPolygon("land", [[new(-256, -256), new(4352, -256), new(4352, 4352), new(-256, 4352)]])
            .AddLine("road", [new(0, 2048), new(4096, 2048)]).Build();
        var source = TestVectorTileSource.Create(first, bytes, """
            {"version":8,"layers":[
              {"type":"fill","source-layer":"land","paint":{"fill-color":"#ff0000","fill-outline-color":"#000000"}},
              {"type":"line","source-layer":"road","paint":{"line-color":"#00ff00","line-width":8}}]}
            """, "{}", [0, 0, 0, 0], 1, 1);
        var center = source.TileCenter;
        using MapRenderer renderer = new();
        renderer.InitializeOffscreenForBenchmark(256, 256);
        renderer.SetLayerRenderPlan([new(LayerRenderKind.VectorPoints, 0, 1, true, 1,
            TimeSpan.Zero, 0, 24, 0, 512, (int)MapStyle.Road)]);
        void Pan(int offset, int version)
        {
            var location = MapCamera.LocationAtOffset(center.Longitude, center.Latitude, zoom, offset, 0);
            renderer.SetCameraTargetImmediately(location.Longitude, location.Latitude, zoom, 256, 256);
            if (version != 0)
                renderer.ActivateRasterTileSet(1, 1, version,
                    MapCamera.CreateScene(location.Longitude, location.Latitude, zoom, first.Zoom, 256, 256),
                    _ => true, RasterSourceKind.Azure, LayerRenderKind.VectorPoints, false);
        }

        Pan(0, 1);
        var features = VectorTileDecoder.Decode(bytes);
        renderer.AddVectorTileForBenchmark(new(1, first), features, source.StyleAssets);
        renderer.AddVectorTileForBenchmark(new(1, next), features, source.StyleAssets);
        renderer.AddVectorTileForBenchmark(new(1, new(3, 2, 3)), new([]), source.StyleAssets);
        renderer.RenderOffscreenFrameForBenchmark();

        using RenderingEventListener events = new("VectorGeometryFrameCacheSummary", "VectorGeometryPreparationSummary");
        using ManualResetEventSlim started = new(), release = new();
        renderer.VectorGeometryPreparationStartingForTest = () =>
        {
            started.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException();
        };
        try
        {
            Pan(180, 0);
            renderer.RenderOffscreenFrameForBenchmark();
            Assert.IsTrue(started.Wait(TimeSpan.FromSeconds(5)), "Recenter before the pan limit.");
            Pan(300, 2);
            renderer.RenderOffscreenFrameForBenchmark();
        }
        finally
        {
            release.Set();
            Assert.IsTrue(SpinWait.SpinUntil(() => renderer.ActiveVectorGeometryPreparations == 0,
                TimeSpan.FromSeconds(5)));
        }
        var frame = renderer.CaptureOffscreenFrameForBenchmark();
        Assert.AreEqual(1, Assert.ContainsSingle(events.Events("VectorGeometryPreparationSummary")).Payload[1]);
        var caches = events.Events("VectorGeometryFrameCacheSummary");
        Assert.HasCount(6, caches);
        Assert.IsTrue(caches.All(e => Equals(e.Payload[2], 1)), "No foreground rebuild on either side of the boundary.");
        // Both buffered closure edges are inside the viewport after the worker handoff.
        for (int x = 0; x < frame.Width; x++)
            Assert.AreEqual((byte)255, frame.Pixels.Span[(64 * frame.Width + x) * 4 + 2],
                $"Unexpected polygon outline at column {x}.");
        foreach (int x in new[] { 64, 230 })
            Assert.AreEqual((byte)255, frame.Pixels.Span[(128 * 256 + x) * 4 + 1]);
    }

    [TestMethod]
    public void SupersededPreparationReleasesBeforeLatestInputIsCaptured()
    {
        TileId id = new(14, 4823, 6160);
        byte[] bytes = new MapboxVectorTileBuilder()
            .AddLine("road", [new(0, 2048), new(4096, 2048)])
            .Build();
        TestVectorTileSource source = TestVectorTileSource.Create(id, bytes,
            """
            {"version":8,"layers":[{"type":"line","source-layer":"road",
              "paint":{"line-color":"#000000","line-width":4}}]}
            """, "{}", [0, 0, 0, 0], 1, 1);
        VectorTileFeatureCollection features = VectorTileDecoder.Decode(bytes);
        using MapRenderer renderer = new();
        renderer.InitializeOffscreenForBenchmark(256, 256);
        var center = source.TileCenter;
        renderer.SetCameraTargetImmediately(center.Longitude, center.Latitude, id.Zoom, 256, 256);
        renderer.SetLayerRenderPlan(
        [
            new LayerRenderSnapshot(LayerRenderKind.VectorPoints, 0, 1, true, 1,
                TimeSpan.Zero, 0, 24, 0, 256, Style: (int)MapStyle.Road),
        ]);
        renderer.ActivateRasterTileSet(1, 1, 1,
            MapCamera.CreateScene(center.Longitude, center.Latitude, id.Zoom, id.Zoom, 256, 256),
            tile => tile == id, RasterSourceKind.Custom, LayerRenderKind.VectorPoints, false);
        renderer.AddVectorTileForBenchmark(new(1, id), features, source.StyleAssets);
        renderer.RenderOffscreenFrameForBenchmark();

        using ManualResetEventSlim started = new();
        using ManualResetEventSlim release = new();
        int starts = 0;
        renderer.VectorGeometryPreparationStartingForTest = () =>
        {
            Interlocked.Increment(ref starts);
            started.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("The preparation test did not release its gate.");
        };
        try
        {
            renderer.ActivateRasterTileSet(1, 1, 2,
                MapCamera.CreateScene(center.Longitude, center.Latitude, id.Zoom, id.Zoom, 256, 256),
                tile => tile == id, RasterSourceKind.Custom, LayerRenderKind.VectorPoints, false);
            renderer.RenderOffscreenFrameForBenchmark();
            Assert.IsTrue(started.Wait(TimeSpan.FromSeconds(5)));
            for (int index = 0; index < 12; index++)
            {
                renderer.ActivateRasterTileSet(1, 1, index + 3,
                    MapCamera.CreateScene(center.Longitude, center.Latitude, id.Zoom, id.Zoom, 256, 256),
                    tile => tile == id, RasterSourceKind.Custom, LayerRenderKind.VectorPoints, false);
                renderer.RenderOffscreenFrameForBenchmark();
                Assert.AreEqual(1, renderer.ActiveVectorGeometryPreparations);
            }
            Assert.AreEqual(1, Volatile.Read(ref starts));
        }
        finally
        {
            release.Set();
            Assert.IsTrue(SpinWait.SpinUntil(
                () => renderer.ActiveVectorGeometryPreparations == 0, TimeSpan.FromSeconds(5)));
        }
        renderer.VectorGeometryPreparationStartingForTest = null;
        renderer.RenderOffscreenFrameForBenchmark();
        Assert.IsTrue(SpinWait.SpinUntil(
            () => renderer.ActiveVectorGeometryPreparations == 0, TimeSpan.FromSeconds(5)));
        renderer.RenderOffscreenFrameForBenchmark();
    }
}
