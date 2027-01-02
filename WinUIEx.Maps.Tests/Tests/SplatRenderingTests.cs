using System.Numerics;
using WinUIEx.Maps.Rendering;
using WinUIEx.Maps.Rendering.Gltf;

namespace WinUIEx.Maps.Tests;

[TestClass]
public sealed class SplatRenderingTests
{
    private static SplatInstance Ellipse(Vector2 center, Vector2 x, Vector2 y, Vector4 color, float depth = 0) =>
        new(center, new(x.X * x.X + y.X * y.X, x.X * x.Y + y.X * y.Y, x.Y * x.Y + y.Y * y.Y, 0),
            color, new(0, 0, 0, depth));

    [TestMethod]
    public async Task NavigationTracksOpaqueRoofThroughRetainedOrbitPanAndZoom()
    {
        using MapRenderer renderer = new();
        renderer.InitializeOffscreenForBenchmark(320, 240);
        renderer.SetLayerRenderPlan([new(LayerRenderKind.Ogc3DTiles, 0, 1, true, 1, TimeSpan.Zero, 0, 24, 0, 256)]);
        renderer.SetCameraTargetImmediately(0, 0, 18, 320, 240, 20, 45);
        renderer.RenderOffscreenFrameForBenchmark();
        var scene = MapCamera.CreateScene(0, 0, 18d, 320d, 240d, 20, 45);
        float distance = (float)MapCamera.GetPerspectiveDistance(240);
        SplatInstance Point(float depth, float alpha) =>
            Ellipse(new(184, 120), new(3, 1), new(0, 2), new(1, 1, 1, alpha), depth);
        SplatInstance[] instances = [
            Point(distance, 1), Point(distance - 40, .4f), Point(distance - 40, .4f),
            Point(distance - 80, .02f), Point(distance - 90, 1)
        ];
        SplatFrame frame = new(instances, false) { Camera = new(scene, 0), Count = 4 };
        await renderer.PublishSplatsAsync(1, scene, frame, default);
        renderer.RenderOffscreenFrameForBenchmark();
        var hit = renderer.PickNavigationAnchor(24, 0, 240)!.Value;
        double world = MapCamera.TileSize * Math.Pow(2, 18);
        Assert.AreEqual(40 / Math.Sqrt(2), hit.Elevation * world, .001);
        Assert.IsNull(renderer.PickNavigationAnchor(24, 9, 240));

        foreach (var (zoom, x, y, heading, pitch) in new[] { (18d, 24, 0, 115, 55), (19d, -32, 15, 115, 55) })
        {
            var center = hit.CenterAt(zoom, x, y, heading, pitch, 240);
            renderer.SetCameraTargetImmediately(center.Longitude, center.Latitude, zoom, 320, 240, heading, pitch);
            renderer.RenderOffscreenFrameForBenchmark();
            var next = renderer.PickNavigationAnchor(x, y, 240)!.Value;
            Assert.AreEqual(hit.Elevation * world, next.Elevation * world, .001);
            Assert.AreEqual(hit.Location.Longitude, next.Location.Longitude, 1e-8);
            Assert.AreEqual(hit.Location.Latitude, next.Location.Latitude, 1e-8);
        }
        renderer.SetLayerRenderPlan([]);
        Assert.IsNull(renderer.PickNavigationAnchor(-32, 15, 240));
    }

    [TestMethod]
    public async Task NavigationRejectsTransparentTailsAndShaderDiscardedSplats()
    {
        using MapRenderer renderer = new();
        renderer.InitializeOffscreenForBenchmark(96, 64);
        renderer.SetLayerRenderPlan([new(LayerRenderKind.Ogc3DTiles, 0, 1, true, 1, TimeSpan.Zero, 0, 24, 0, 256)]);
        renderer.SetCameraTargetImmediately(0, 0, 18, 96, 64);
        renderer.RenderOffscreenFrameForBenchmark();
        var scene = MapCamera.CreateScene(0, 0, 18d, 96d, 64d);
        var point = Ellipse(new(48, 32), new(2, 0), new(0, 2), Vector4.One, 60);
        SplatInstance[] instances = [
            point, point with { Screen = new(225, 0, 225, 0) },
            point with { Screen = new(.001f, 0, .001f, -.3f), Center = new(53, 32) }
        ];
        await renderer.PublishSplatsAsync(1, scene, new(instances, false), default);
        Assert.IsNotNull(renderer.PickNavigationAnchor(0, 0, 64));
        Assert.IsNull(renderer.PickNavigationAnchor(5, 0, 64));
        await renderer.PublishSplatsAsync(1, scene, new([], false), default);
        Assert.IsNull(renderer.PickNavigationAnchor(0, 0, 64));
    }

    [TestMethod]
    public async Task RecycledStorageUploadsNewFrameAndIgnoresUnusedTail()
    {
        using MapRenderer renderer = new();
        renderer.InitializeOffscreenForBenchmark(96, 64);
        renderer.SetPresentationSurface(PresentationSurfaceMode.Opaque, 0, 0, 0, 1);
        renderer.SetLayerRenderPlan([new(LayerRenderKind.Ogc3DTiles, 0, 1, true, 1, TimeSpan.Zero, 0, 24, 0, 256)]);
        renderer.SetCameraTargetImmediately(0, 0, 18, 96, 64);
        renderer.RenderOffscreenFrameForBenchmark();
        var scene = MapCamera.CreateScene(0, 0, 18d, 96d, 64d);
        SplatInstance[] storage =
        [
            Ellipse(new(32.5f, 32.5f), new(2, 0), new(0, 2), new(1, 0, 0, 1)),
            Ellipse(new(64.5f, 32.5f), new(2, 0), new(0, 2), Vector4.One),
        ];
        await renderer.PublishSplatsAsync(1, scene, new(storage, false), CancellationToken.None);
        renderer.RenderOffscreenFrameForBenchmark();

        // Retire the uploaded array without drawing the intervening frame.
        var retired = await renderer.PublishSplatsAsync(1, scene, new([], false), CancellationToken.None);
        Assert.AreSame(storage, retired);
        retired[0] = retired[0] with { Color = new(0, 1, 0, 1) };
        await renderer.PublishSplatsAsync(1, scene, new(retired, false) { Count = 1 }, CancellationToken.None);
        var result = renderer.CaptureOffscreenFrameForBenchmark();
        Assert.AreEqual((byte)255, result.Pixels.Span[4 * (32 * 96 + 32) + 1]);
        Assert.AreEqual((byte)0, result.Pixels.Span[4 * (32 * 96 + 64) + 1]);
    }

    [TestMethod]
    public async Task ContinuousOrbitAcceptsCloserSortButNotOlderOrDistantViews()
    {
        using MapRenderer renderer = new();
        renderer.InitializeOffscreenForBenchmark(96, 64);
        renderer.SetLayerRenderPlan([new(LayerRenderKind.Ogc3DTiles, 0, 1, true, 1, TimeSpan.Zero, 0, 24, 0, 256)]);
        renderer.SetCameraTargetImmediately(0, 0, 18, 96, 64, 350, 50);
        renderer.RenderOffscreenFrameForBenchmark();
        float depth = (float)MapCamera.GetPerspectiveDistance(64);
        Task Publish(double heading, Vector4 color, double longitude = 0)
        {
            var scene = MapCamera.CreateScene(longitude, 0, 18d, 96d, 64d, heading, 50);
            SplatFrame frame = new([Ellipse(new(48, 32), new(5, 0), new(0, 5), color, depth)], false)
                { Camera = new(scene, 0) };
            return renderer.PublishSplatsAsync(1, scene, frame, CancellationToken.None);
        }

        await Publish(350, new(1, 0, 0, 1));
        renderer.SetCameraTargetImmediately(0, 0, 18, 96, 64, 20, 50);
        renderer.RenderOffscreenFrameForBenchmark();
        await Publish(5, new(0, 1, 0, 1));
        await Publish(355, new(1, 0, 0, 1));
        await Publish(19, new(1, 0, 0, 1), 10);
        var frame = renderer.CaptureOffscreenFrameForBenchmark();
        int offset = 4 * (32 * 96 + 48);
        Assert.IsGreaterThan((byte)240, frame.Pixels.Span[offset + 1]);
        Assert.IsLessThan((byte)15, frame.Pixels.Span[offset + 2]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RotatedRetainedSplatsMatchFreshProjection(bool antialiased)
    {
        using MapRenderer renderer = new();
        renderer.InitializeOffscreenForBenchmark(160, 128);
        renderer.SetPresentationSurface(PresentationSurfaceMode.PremultipliedAlpha, 0, 0, 0, 0);
        renderer.SetLayerRenderPlan([new(LayerRenderKind.Ogc3DTiles, 0, 1, true, 1, TimeSpan.Zero, 0, 24, 0, 256)]);
        MapScene? scene = null;
        renderer.DisplayedCameraChanged += current => scene = current;
        renderer.SetCameraTargetImmediately(0, 0, 18, 160, 128, 0, 55);
        renderer.RenderOffscreenFrameForBenchmark();
        Assert.IsNotNull(scene);
        var tile = Ogc3DTileTree.Parse("""
            {"asset":{"version":"1.1"},"geometricError":0,"root":{
              "transform":[0,1,0,0,0,0,1,0,1,0,0,0,6378137,0,0,1],
              "boundingVolume":{"box":[0,0,0,20,0,0,0,20,0,0,0,20]},
              "refine":"REPLACE","geometricError":0,"content":{"uri":"tile.glb"}}}
            """u8.ToArray(), new Uri("https://example.org/tileset.json"), null);
        SpzCloud cloud = new([
            new(new(-12, 0, 0), new(4, 4, 4), Quaternion.Identity, Vector4.One),
            new(new(12, 5, 2), new(1, 5, 0.4f), Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.6f), Vector4.One)
        ], false, antialiased);
        SplatFrame Project(MapScene view) => new SplatCamera(view, 0).Project(new[] { (tile, cloud) }, CancellationToken.None, new());
        await renderer.PublishSplatsAsync(1, scene, Project(scene), CancellationToken.None);
        renderer.SetCameraTargetImmediately(0, 0, 18.25, 160, 128, 110, 48);
        var retained = renderer.CaptureOffscreenFrameForBenchmark();
        Assert.AreEqual(110d, scene.Heading);
        await renderer.PublishSplatsAsync(1, scene, Project(scene), CancellationToken.None);
        var fresh = renderer.CaptureOffscreenFrameForBenchmark();
        int covered = 0, differing = 0;
        for (int i = 3; i < fresh.Pixels.Length; i += 4)
        {
            if (fresh.Pixels.Span[i] > 32)
                covered++;
            if (Math.Abs(fresh.Pixels.Span[i] - retained.Pixels.Span[i]) > 2)
                differing++;
        }
        Assert.IsGreaterThan(300, covered);
        Assert.IsLessThan(5, differing);
    }

    [TestMethod]
    public async Task DisplayContrastCompressesBlackAndWhiteWithoutChangingCoverage()
    {
        using MapRenderer renderer = new();
        renderer.SetPresentationSurface(PresentationSurfaceMode.PremultipliedAlpha, 0, 0, 0, 0);
        renderer.InitializeOffscreenForBenchmark(96, 64);
        MapScene? scene = null;
        renderer.DisplayedCameraChanged += current => scene = current;
        renderer.SetCameraTargetImmediately(0, 0, 12, 96, 64);
        renderer.SetLayerRenderPlan([new(LayerRenderKind.Ogc3DTiles, 0, 1, true, 1, TimeSpan.Zero, 0, 24, 0, 256)]);
        renderer.RenderOffscreenFrameForBenchmark();
        Assert.IsNotNull(scene);
        SplatInstance[] instances =
        [
            Ellipse(new(16.5f, 32.5f), new(2, 0), new(0, 2), new(0, 0, 0, 1)),
            Ellipse(new(48.5f, 32.5f), new(2, 0), new(0, 2), new(1, 1, 1, 1)),
            Ellipse(new(80.5f, 32.5f), new(2, 0), new(0, 2), new(0, 0, 0, 0.5f)),
        ];
        await renderer.PublishSplatsAsync(1, scene, new(instances, false) { Contrast = 2f / 3 }, CancellationToken.None);
        MapRenderFrame frame = renderer.CaptureOffscreenFrameForBenchmark();
        Check(16, 42.5, 255);
        Check(48, 212.5, 255);
        Check(80, 21.25, 127.5);
        Check(32, 0, 0);

        void Check(int x, double gray, double alpha)
        {
            int offset = 4 * (32 * 96 + x);
            for (int channel = 0; channel < 3; channel++)
                Assert.AreEqual(gray, frame.Pixels.Span[offset + channel], 1);
            Assert.AreEqual(alpha, frame.Pixels.Span[offset + 3], 1);
        }
    }

    [TestMethod]
    public async Task RetainedEllipsesRejectStreaksAfterReprojection()
    {
        using MapRenderer renderer = new();
        renderer.InitializeOffscreenForBenchmark(96, 64);
        renderer.SetPresentationSurface(PresentationSurfaceMode.Opaque, 0, 0, 0, 1);
        MapScene? scene = null;
        renderer.DisplayedCameraChanged += current => scene = current;
        renderer.SetCameraTargetImmediately(0, 0, 12, 96, 64);
        renderer.SetLayerRenderPlan([new(LayerRenderKind.Ogc3DTiles, 0, 1, true, 1, TimeSpan.Zero, 0, 24, 0, 256)]);
        renderer.RenderOffscreenFrameForBenchmark();
        Assert.IsNotNull(scene);
        float distance = (float)MapCamera.GetPerspectiveDistance(64);
        SplatInstance[] instances =
        [
            // Both axes individually stay below the size limit after zoom, but their major radius does not.
            Ellipse(new(48.25f, 32.25f), new(5, 0), new(5, 2), new(1, 0, 0, 1), distance),
            // Nearly parallel axes produce a thin streak despite similar lengths.
            Ellipse(new(16.5f, 10.5f), new(8, 0), new(8, 0.1f), new(0, 1, 0, 1), distance),
            Ellipse(new(60.25f, 40.25f), new(2, 0), new(0, 2), new(0, 0, 1, 1), distance),
        ];
        await renderer.PublishSplatsAsync(1, scene, new(instances, false) { Camera = new(scene, 0) }, CancellationToken.None);
        MapRenderFrame before = renderer.CaptureOffscreenFrameForBenchmark();
        Assert.IsGreaterThan((byte)240, before.Pixels.Span[4 * (32 * 96 + 48) + 2]);
        Assert.AreEqual((byte)0, before.Pixels.Span[4 * (10 * 96 + 16) + 1]);

        renderer.SetCameraTargetImmediately(0, 0, 13, 96, 64);
        MapRenderFrame after = renderer.CaptureOffscreenFrameForBenchmark();
        Assert.AreEqual((byte)0, after.Pixels.Span[4 * (32 * 96 + 48) + 2]);
        Assert.AreEqual((byte)255, after.Pixels.Span[4 * (48 * 96 + 72)]);
    }

    [TestMethod]
    public async Task RetainedEllipsesFollowZoomWithoutPublishingAnotherFrame()
    {
        using MapRenderer renderer = new();
        renderer.InitializeOffscreenForBenchmark(96, 64);
        renderer.SetPresentationSurface(PresentationSurfaceMode.Opaque, 0, 0, 0, 1);
        MapScene? scene = null;
        renderer.DisplayedCameraChanged += current => scene = current;
        renderer.SetCameraTargetImmediately(0, 0, 12, 96, 64);
        renderer.SetLayerRenderPlan([new(LayerRenderKind.Ogc3DTiles, 0, 1, true, 1, TimeSpan.Zero, 0, 24, 0, 256)]);
        renderer.RenderOffscreenFrameForBenchmark();
        Assert.IsNotNull(scene);
        float distance = (float)MapCamera.GetPerspectiveDistance(64);
        SplatInstance[] instances =
        [
            Ellipse(new(32.25f, 24.25f), new(3, 0), new(0, 1), new(1, 0, 0, 1), distance),
            Ellipse(new(48.5f, 32.5f), new(2, 0), new(0, 2), new(0, 1, 0, 1), distance / 2),
            Ellipse(new(72.5f, 40.5f), new(2, 0), new(0, 2), new(0, 0, 1, 1)),
        ];
        await renderer.PublishSplatsAsync(1, scene, new(instances, false) { Camera = new(scene, 0) }, CancellationToken.None);
        MapRenderFrame before = renderer.CaptureOffscreenFrameForBenchmark();
        Assert.AreEqual((byte)255, before.Pixels.Span[4 * (32 * 96 + 48) + 1]);

        renderer.SetCameraTargetImmediately(0, 0, 13, 96, 64);
        MapRenderFrame after = renderer.CaptureOffscreenFrameForBenchmark();
        Assert.AreEqual(255d, after.Pixels.Span[4 * (16 * 96 + 16) + 2], 1);
        Assert.AreEqual(255 * Math.Exp(-0.5), after.Pixels.Span[4 * (16 * 96 + 22) + 2], 2);
        Assert.AreEqual(255 * Math.Exp(-0.5), after.Pixels.Span[4 * (18 * 96 + 16) + 2], 2);
        Assert.AreEqual((byte)0, after.Pixels.Span[4 * (32 * 96 + 48) + 1]);
        Assert.AreEqual((byte)255, after.Pixels.Span[4 * (40 * 96 + 72)]);
    }

    [TestMethod]
    [DataRow(1, false)]
    [DataRow(4, true)]
    public async Task OverlappingEllipsesBlendInOrderBeforeApplyingLayerOpacity(int samples, bool linearColor)
    {
        using MapRenderer renderer = new();
        renderer.InitializeOffscreenForBenchmark(96, 64, samples);
        renderer.SetPresentationSurface(PresentationSurfaceMode.Opaque, 0, 0, 0, 1);
        MapScene? scene = null;
        renderer.DisplayedCameraChanged += current => scene = current;
        renderer.SetCameraTargetImmediately(0, 0, 12, 96, 64);
        LayerRenderSnapshot layer = new(LayerRenderKind.Ogc3DTiles, 0, 1, true, 0.5, TimeSpan.Zero, 0, 24, 0, 256);
        renderer.SetLayerRenderPlan([layer]);
        SplatInstance[] instances =
        [
            Ellipse(new(32.5f, 24.5f), new(8, 0), new(0, 2), new(1, 0, 0, 0.5f)),
            Ellipse(new(32.5f, 24.5f), new(8, 0), new(0, 2), new(0, 0, 1, 0.5f)),
        ];
        renderer.RenderOffscreenFrameForBenchmark();
        Assert.IsNotNull(scene);
        await renderer.PublishSplatsAsync(1, scene, new(instances, linearColor), CancellationToken.None);
        MapRenderFrame frame = renderer.CaptureOffscreenFrameForBenchmark();
        Check(32, 24, 0.5);
        Check(40, 24, 0.5 * Math.Exp(-0.5));
        Check(32, 26, 0.5 * Math.Exp(-0.5));
        Check(32, 32, 0);

        renderer.SetLayerRenderPlan([layer with { Opacity = 1 }]);
        frame = renderer.CaptureOffscreenFrameForBenchmark();
        Check(32, 24, 0.5, 1);

        void Check(int x, int y, double alpha, double opacity = 0.5)
        {
            double total = alpha + (1 - alpha) * alpha;
            int offset = 4 * (y * 96 + x);
            Assert.AreEqual(Expected(alpha), frame.Pixels.Span[offset], 2, $"Blue at {x}, {y}");
            Assert.AreEqual(Expected((1 - alpha) * alpha), frame.Pixels.Span[offset + 2], 2, $"Red at {x}, {y}");

            double Expected(double premultiplied)
            {
                if (linearColor && total > 0)
                    premultiplied = total * (1.055 * Math.Pow(premultiplied / total, 1 / 2.4) - 0.055);
                return premultiplied * opacity * 255;
            }
        }
    }
}
