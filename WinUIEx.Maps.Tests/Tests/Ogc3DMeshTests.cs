using WinUIEx.Maps.Rendering;
using WinUIEx.Maps.Rendering.Gltf;

namespace WinUIEx.Maps.Tests;

[TestClass]
public sealed class Ogc3DMeshTests
{
    [TestMethod]
    public async Task PanRevealsBufferedCoarseMeshBeforeAnotherUpload()
    {
        const double pixel = 360d / (256 << 18);
        Uri uri = new("https://example.org/tile.glb");
        Ogc3DTileNode Node(int x, params Ogc3DTileNode[] children) =>
            new(new(uri, null), 0, TileTransform.Identity, new(0, x * pixel, 0),
                (new(10, 0, 0), new(0, 10, 0), default), 15, 20, uri, children);
        var outer = Node(400, Node(400));
        var inner = Node(-180, Node(-180));
        var center = Node(0, Node(0));
        var root = new Ogc3DTileNode(new(uri, null), 0, TileTransform.Identity, default,
            (new(500, 0, 0), default, default), 500, 0, null, [outer, inner, center, Node(620)]);
        var scene = MapCamera.CreateScene(0, 0, 18d, 96d, 64d);
        var camera = new SplatCamera(scene, 0);
        Ogc3DTileSelection selection = new();
        selection.Update(root, camera.Visible, _ => null, 20, meshBuffer: camera.MeshBuffer);
        Assert.AreSequenceEqual(new[] { center, outer, inner }, selection.Missing);
        Assert.AreEqual(1, selection.MissingCoverageCount);
        selection.Update(root, camera.Visible, n => n.Children.Length > 0 ? new(null, 2, 2) : null,
            20, meshBuffer: camera.MeshBuffer);
        Assert.AreSequenceEqual(new[] { center.Children[0], inner.Children[0] }, selection.Missing);
        Assert.IsTrue(selection.Buffered.SetEquals([outer, inner]));

        using MapRenderer renderer = new();
        renderer.InitializeOffscreenForBenchmark(96, 64);
        renderer.SetLayerRenderPlan([new(LayerRenderKind.Ogc3DTiles, 0, 1, true, 1, TimeSpan.Zero, 0, 24, 0, 0)]);
        renderer.SetCameraTargetImmediately(0, 0, 18, 96, 64);
        renderer.RenderOffscreenFrameForBenchmark();
        const float size = 16f / (256 << 18);
        Ogc3DMesh Mesh(Ogc3DTileNode node) => new([new MeshSurface(
            MapCamera.LongitudeToWorldX(node.Center.Longitude), .5, 0, 40075016,
            [new(new(-size, -size, 0), default), new(new(size, -size, 0), default), new(new(0, size, 0), default)],
            [0, 1, 2], [0, 0, 255, 255], 1, 1)], "", 0, 1);
        await renderer.PublishMeshesAsync(1, scene, selection.Visible.Select(Mesh).ToArray(), 0, default);
        renderer.SetCameraTargetImmediately(368 * pixel, 0, 18, 96, 64);
        var frame = renderer.CaptureOffscreenFrameForBenchmark();
        int offset = 4 * (32 * 96 + 80);
        Assert.AreEqual((byte)0, frame.Pixels.Span[offset]);
        Assert.AreEqual((byte)255, frame.Pixels.Span[offset + 2]);
    }

    [TestMethod]
    public async Task MeshUploadSurvivesNearbyPanButNotJumpOrSourceReplacement()
    {
        using MapRenderer renderer = new();
        renderer.InitializeOffscreenForBenchmark(96, 64);
        LayerRenderSnapshot layer = new(LayerRenderKind.Ogc3DTiles, 0, 1, true, 1, TimeSpan.Zero, 0, 24, 0, 0);
        renderer.SetLayerRenderPlan([layer]);
        var selected = MapCamera.CreateScene(0, 0, 18d, 96d, 64d);
        const double pixel = 360d / (256 << 18);
        const float size = 12f / (256 << 18);
        MeshSurface surface = new(.5, .5, 0, 40075016,
            [new(new(-size, -size, 0), default), new(new(size, -size, 0), default), new(new(0, size, 0), default)],
            [0, 1, 2], [0, 0, 255, 255], 1, 1);
        Ogc3DMesh mesh = new([surface], "Survey", 0, 1);
        List<string> updates = [];
        renderer.MeshAttributionChanged += (_, text) => updates.Add(text);
        renderer.SetCameraTargetImmediately(200 * pixel, 0, 18, 96, 64);
        renderer.RenderOffscreenFrameForBenchmark();
        await renderer.PublishMeshesAsync(1, selected, [mesh], 0, default);
        Assert.IsEmpty(updates);
        renderer.SetCameraTargetImmediately(16 * pixel, 0, 18, 96, 64);
        renderer.RenderOffscreenFrameForBenchmark();
        await renderer.PublishMeshesAsync(1, selected, [mesh], 0, default);
        Assert.AreEqual("Survey", Assert.ContainsSingle(updates));
        var frame = renderer.CaptureOffscreenFrameForBenchmark();
        Assert.AreEqual((byte)255, frame.Pixels.Span[4 * (32 * 96 + 32) + 2]);
        renderer.SetLayerRenderPlan([layer with { RuntimeId = 2 }]);
        updates.Clear();
        await renderer.PublishMeshesAsync(1, selected, [mesh], 0, default);
        Assert.IsEmpty(updates);
    }

    [TestMethod]
    public async Task PickedRoofStaysUnderPointerDuringPanOrbitAndZoom()
    {
        using MapRenderer renderer = new();
        renderer.InitializeOffscreenForBenchmark(320, 240);
        renderer.SetLayerRenderPlan([new(LayerRenderKind.Ogc3DTiles, 0, 1, true, 1, TimeSpan.Zero, 0, 24, 0, 0)]);
        renderer.SetCameraTargetImmediately(0, 0, 18, 320, 240, 25, 45);
        renderer.RenderOffscreenFrameForBenchmark();
        const float size = 80f / (256 << 18);
        MeshSurface roof = new(.5, .5, 120, 40075016,
            [new(new(-size, -size, 0), default), new(new(size, -size, 0), default),
             new(new(size, size, 0), default), new(new(-size, size, 0), default)],
            [0, 1, 2, 0, 2, 3], [0, 0, 255, 255], 1, 1)
            { Minimum = new(-size, -size, 0), Maximum = new(size, size, 0) };
        var scene = MapCamera.CreateScene(0, 0, 18d, 320d, 240d, 25, 45);
        await renderer.PublishMeshesAsync(1, scene, [new([roof, roof with { Height = 100 }], "", 0, 4)], 100, default);
        var hit = renderer.PickNavigationAnchor(24, -12, 240)!.Value;
        Assert.AreEqual(20, hit.Elevation * roof.MetersPerWorld, .001);
        Assert.IsNull(renderer.PickNavigationAnchor(-150, -100, 240));
        foreach (var (x, y, zoom, heading, pitch) in new[]
            { (74, 16, 18, 25, 45), (74, 16, 18, 130, 55), (74, 16, 19, 130, 55) })
        {
            MapCenter center = zoom == 19
                ? renderer.SetZoomTarget(zoom, x, y, 320, 240, heading, pitch, hit)
                : hit.CenterAt(zoom, x, y, heading, pitch, 240);
            renderer.SetCameraTargetImmediately(center.Longitude, center.Latitude, zoom, 320, 240, heading, pitch);
            renderer.RenderOffscreenFrameForBenchmark();
            var next = renderer.PickNavigationAnchor(x, y, 240)!.Value;
            Assert.AreEqual(hit.Location.Latitude, next.Location.Latitude, 1e-8);
            Assert.AreEqual(hit.Location.Longitude, next.Location.Longitude, 1e-8);
        }
        renderer.SetLayerRenderPlan([]);
        Assert.IsNull(renderer.PickNavigationAnchor(74, 16, 240));
    }

    [TestMethod]
    public async Task PolarMeshUsesFiniteMercatorHeightScale()
    {
        var tile = MeshDecoder.Decode(MeshDecoderTests.CenteredGlb(), default);
        var part = tile.Parts.Single() with
        {
            Translation = default,
            Positions = [new(0, 0, 6356752), new(0, 100, 6356762), new(100, 0, 6356752)]
        };
        var node = new Ogc3DTileNode(new(new Uri("https://example.org/root.json"), null),
            0, TileTransform.Identity, default, default, 100, 0, null, []);
        var mesh = await Ogc3DMesh.PrepareAsync(node, tile with { Parts = [part] }, default);
        var surface = mesh.Surfaces.Single();
        double pixels = surface.Vertices[1].Position.Z * MapCamera.TileSize * 4;
        Assert.IsTrue(pixels > 0 && pixels < .01);
    }

    [TestMethod]
    public void GlobalGroundFollowsCityChangesButNotLocalGesturesOrDistantVertices()
    {
        var zurich = MapCamera.CreateScene(8.5439, 47.3701, 17d, 900d, 500d);
        var seattle = MapCamera.CreateScene(-122.335, 47.608, 19d, 900d, 500d);
        static Ogc3DMesh City(MapScene scene, double height)
        {
            MeshSurface surface = new(MapCamera.LongitudeToWorldX(scene.Longitude),
                MapCamera.LatitudeToWorldY(scene.Latitude), height + 10, 27000000,
                Enumerable.Range(0, 40).Select(i => new MeshVertex(
                    new(i * 1e-7f, 0, (i < 20 ? -10f : 60f) / 27000000), default)).ToArray(),
                [], [], 0, 0);
            return new([surface], "", 0, 0);
        }
        Ogc3DMesh[] meshes = [City(zurich, 455), City(seattle, 12)];
        MeshGround ground = new();
        Assert.IsTrue(ground.NeedsEstimate(zurich));
        Assert.AreEqual(455d, ground.Estimate(zurich, meshes)!.Value, .001);
        Assert.IsFalse(ground.NeedsEstimate(MapCamera.CreateScene(8.545, 47.3701, 18d, 900d, 500d)));
        Assert.IsTrue(ground.NeedsEstimate(seattle));
        Assert.IsNull(ground.Estimate(seattle, [meshes[0]]));
        Assert.AreEqual(12d, ground.Estimate(seattle, meshes)!.Value, .001);
        Assert.IsFalse(ground.NeedsEstimate(seattle));
    }

    [TestMethod]
    public void ForegroundMeshRefinesBeforeLowerErrorCenteredMesh()
    {
        Uri uri = new("https://example.org/tile.glb");
        Ogc3DTileNode Node(double error, params Ogc3DTileNode[] children) =>
            new(new(uri, null), 0, TileTransform.Identity, default, default, 10, error, uri, children);
        var front = Node(100, Node(0), Node(0));
        var distant = Node(10, Node(0), Node(0));
        var root = Node(500, distant, front);
        bool Visible(Ogc3DTileNode n, out double error)
        {
            error = n.GeometricError;
            return true;
        }
        Ogc3DTileSelection selection = new();
        selection.Update(root, Visible, _ => new(null, 1, 2), 3, priority: n => n == front ? 1000 : 0);
        Assert.IsTrue(selection.Visible.SetEquals([distant, .. front.Children]));
        selection.Update(root, Visible, n => n.GeometricError == 0 ? null : new(null, 1, 2),
            3, priority: n => n == front ? 1000 : 0);
        Assert.AreSame(front.Children[0], selection.Missing[0]);
    }

    [TestMethod]
    public void TransformCanSetHeadersAndQueryAfterSessionResolution()
    {
        var options = new TilesetOptions(request =>
        {
            request.Headers.Append("X-Test", "value");
            var uri = new UriBuilder(request.RequestUri);
            uri.Query = uri.Query.Length == 0 ? "key=test%2Bvalue" : uri.Query + "&key=test%2Bvalue";
            request.RequestUri = uri.Uri;
        });
        Uri root = new("https://example.org/v1/root.json");
        string Query(Uri target, Ogc3DTileTree.Document? manifest = null)
        {
            using var request = new Windows.Web.Http.HttpRequestMessage(Windows.Web.Http.HttpMethod.Get, target);
            options.Apply(root, request, manifest);
            Assert.AreEqual("value", request.Headers["X-Test"]);
            return request.RequestUri.Query;
        }
        Assert.AreEqual("?key=test%2Bvalue", Query(root));
        Uri child = new(root, "/v1/tile.glb?session=hello%2Fworld");
        var parent = new Ogc3DTileTree.Document(new Uri(root, "child.json?session=old"), null);
        Assert.AreEqual("?session=old&key=test%2Bvalue", Query(new Uri(root, "next.glb"), parent));
        Assert.AreEqual("?session=hello%2Fworld&key=test%2Bvalue", Query(child, parent));
    }

    [TestMethod]
    [DataRow("https://other.example.org/")]
    [DataRow("https://example.org:8080/")]
    [DataRow("http://example.org/")]
    public void TransformChecksOriginBeforeAndAfterCallback(string url)
    {
        Uri root = new("https://example.org/v1/root.json");
        var options = new TilesetOptions(request => request.RequestUri = new Uri(url));
        using var request = new Windows.Web.Http.HttpRequestMessage(Windows.Web.Http.HttpMethod.Get, root);
        Assert.ThrowsExactly<InvalidDataException>(() => options.Apply(root, request));
        var unexpected = new TilesetOptions(_ => Assert.Fail("Transform invoked for an unrelated origin."));
        Assert.ThrowsExactly<InvalidDataException>(() => unexpected.Apply(root, request));
    }

    [TestMethod]
    public void StreetViewTraversesContinentalBoxesWithoutFetchingGlobeGeometry()
    {
        var root = Ogc3DTileTree.Parse("""
            {"asset":{"version":"1.1"},"root":{"refine":"REPLACE","geometricError":1000000,
            "boundingVolume":{"box":[0,0,0,6500000,0,0,0,6500000,0,0,0,6500000]},
            "content":{"uri":"world.glb"},"children":[
              {"geometricError":0,"boundingVolume":{"box":[6378137,0,0,20000,0,0,0,20000,0,0,0,20000]},
               "content":{"uri":"local.json"}},
              {"geometricError":0,"boundingVolume":{"box":[-6378137,0,0,20000,0,0,0,20000,0,0,0,20000]},
               "content":{"uri":"distant.json"}}]}}
            """u8.ToArray(), new Uri("https://example.org/root.json"), null);
        var camera = new SplatCamera(MapCamera.CreateScene(0, 0, 17d, 900d, 500d), 0);
        Ogc3DTileSelection selection = new();
        selection.Update(root, camera.Visible, _ => null, 1000);
        Assert.AreSame(root.Children[0], Assert.ContainsSingle(selection.Missing));
    }

    [TestMethod]
    public void CopyrightCountsTilesNotPartsAndSortsByFrequency()
    {
        Ogc3DMesh first = new([], "Z; A; A; B", 0, 0);
        Ogc3DMesh second = new([], "B; Z", 0, 0);
        Assert.AreEqual("B; Z; A", Ogc3DMesh.Credits(new[] { first, second }));
    }

    [TestMethod]
    public void ZoomOutRetainsDetailAcrossSkippedAncestorUntilNewCoverageLoads()
    {
        Uri uri = new("https://example.org/tile.glb");
        Ogc3DTileNode Node(double radius, params Ogc3DTileNode[] children) =>
            new(new(uri, null), 0, TileTransform.Identity, default, default, radius, 0, uri, children);
        var detail = Node(100);
        var edge = Node(100);
        var root = Node(20000, Node(500, detail), edge);
        double error = 800;
        bool parentReady = false, edgeReady = false;
        bool Visible(Ogc3DTileNode node, out double screenError)
        {
            screenError = node == root ? error : 20;
            return node != edge || error <= 400;
        }
        Ogc3DTileSelection.Content? Lookup(Ogc3DTileNode node) =>
            (node == root && !parentReady) || (node == edge && !edgeReady) ? null : new(null, 1, 2);
        Ogc3DTileSelection selection = new();
        selection.Update(root, Visible, Lookup, 4);
        Assert.AreSame(detail, Assert.ContainsSingle(selection.Visible));
        error = 500;
        selection.Update(root, Visible, Lookup, 4);
        Assert.AreSame(detail, Assert.ContainsSingle(selection.Visible));
        Assert.IsEmpty(selection.Missing);
        error = 400;
        selection.Update(root, Visible, Lookup, 4);
        Assert.AreSame(detail, Assert.ContainsSingle(selection.Visible));
        Assert.Contains(edge, selection.Missing);
        error = 4;
        selection.Update(root, Visible, Lookup, 4, meshBuffer: Visible);
        Assert.AreSame(detail, Assert.ContainsSingle(selection.Visible));
        Assert.AreSame(root, Assert.ContainsSingle(selection.Missing));
        error = 400;
        parentReady = true;
        selection.Update(root, Visible, Lookup, 4);
        Assert.IsTrue(selection.Visible.SetEquals([root, detail]));
        Assert.IsTrue(selection.MeshFallbacks.ContainsKey(root));
        edgeReady = true;
        selection.Update(root, Visible, Lookup, 4);
        Assert.IsTrue(selection.Visible.SetEquals([detail, edge]));
        error = 4;
        selection.Update(root, Visible, Lookup, 4);
        Assert.AreSame(root, Assert.ContainsSingle(selection.Visible));
    }

    [TestMethod]
    public void RotationKeepsRefinedMeshBranchWhenAnotherSiblingEntersView()
    {
        Uri uri = new("https://example.org/tile.glb");
        Ogc3DTileNode Node(params Ogc3DTileNode[] children) =>
            new(new(uri, null), 0, TileTransform.Identity, default, default, 10, 20, uri, children);
        var detail = Node();
        var sibling = Node();
        var root = Node(Node(detail), sibling);
        bool rotated = false, loaded = false;
        bool Visible(Ogc3DTileNode node, out double error)
        {
            error = node.GeometricError;
            return rotated || node != sibling;
        }
        Ogc3DTileSelection.Content? Lookup(Ogc3DTileNode node) =>
            node == sibling && !loaded ? null : new(null, 1, 2);
        Ogc3DTileSelection selection = new();
        selection.Update(root, Visible, Lookup, 3);
        Assert.AreSame(detail, Assert.ContainsSingle(selection.Visible));
        rotated = true;
        selection.Update(root, Visible, Lookup, 3);
        Assert.IsTrue(selection.Visible.SetEquals([root, detail]));
        Assert.AreSame(root, Assert.ContainsSingle(selection.MeshFallbacks.Keys));
        Assert.AreSame(sibling, Assert.ContainsSingle(selection.Missing));
        loaded = true;
        selection.Update(root, Visible, Lookup, 3);
        Assert.IsTrue(selection.Visible.SetEquals([detail, sibling]));
        Assert.IsEmpty(selection.MeshFallbacks);
    }

    [TestMethod]
    public async Task MeshFallbackOnlyShowsThroughGapsEvenWhenHigherThanDetail()
    {
        using MapRenderer renderer = new();
        renderer.InitializeOffscreenForBenchmark(96, 64);
        renderer.SetLayerRenderPlan([new(LayerRenderKind.Ogc3DTiles, 0, 1, true, 1, TimeSpan.Zero, 0, 24, 0, 0)]);
        renderer.SetCameraTargetImmediately(0, 0, 18, 96, 64);
        renderer.RenderOffscreenFrameForBenchmark();
        const float size = 32f / (256 << 18);
        MeshSurface coarse = new(.5, .5, 5, 40075016,
            [new(new(-size, -size, 0), default), new(new(size, -size, 0), default),
             new(new(size, size, 0), default), new(new(-size, size, 0), default)],
            [0, 1, 2, 0, 2, 3], [255, 0, 0, 255], 1, 1);
        var fine = coarse with { Height = 0, Indices = [0, 1, 2], Pixels = [0, 0, 255, 255] };
        var scene = MapCamera.CreateScene(0, 0, 18d, 96d, 64d);
        Ogc3DMesh child = new([fine], "", 0, 1);
        await renderer.PublishMeshesAsync(1, scene, [child], 0, default);
        await renderer.PublishMeshesAsync(1, scene, [new([coarse], "", 0, 2), child], 0, default, [0, 1]);
        Assert.AreEqual(0d, renderer.PickNavigationAnchor(16, 0, 64)!.Value.Elevation * fine.MetersPerWorld, .001);
        Assert.AreEqual(5d, renderer.PickNavigationAnchor(-16, 0, 64)!.Value.Elevation * coarse.MetersPerWorld, .001);
        var frame = renderer.CaptureOffscreenFrameForBenchmark();
        Assert.AreEqual((byte)255, frame.Pixels.Span[4 * (32 * 96 + 32)]);
        Assert.AreEqual((byte)255, frame.Pixels.Span[4 * (32 * 96 + 64) + 2]);
    }

    [TestMethod]
    public async Task WorldViewRepeatsMeshesAndKeepsSkirtsBehindTerrain()
    {
        using MapRenderer renderer = new();
        renderer.InitializeOffscreenForBenchmark(640, 128);
        renderer.SetLayerRenderPlan([new(LayerRenderKind.Ogc3DTiles, 0, 1, true, 1, TimeSpan.Zero, 0, 24, 0, 0)]);
        renderer.SetCameraTargetImmediately(0, 0, 0, 640, 128);
        renderer.RenderOffscreenFrameForBenchmark();
        MeshSurface land = new(.5, .5, 0, 40075016,
            [new(new(-.1f, -.1f, 0), default), new(new(.1f, -.1f, 0), default), new(new(0, .1f, 0), default)],
            [0, 1, 2], [0, 0, 255, 255], 1, 1);
        MeshSurface skirt = land with { Height = -50000, Pixels = [255, 0, 0, 255] };
        await renderer.PublishMeshesAsync(1, MapCamera.CreateScene(0, 0, 0d, 640d, 128d),
            [new([land, skirt], "", 0, 2)], 0, CancellationToken.None);
        var frame = renderer.CaptureOffscreenFrameForBenchmark();
        foreach (int x in new[] { 64, 320, 576 })
        {
            int offset = (64 * 640 + x) * 4;
            Assert.AreEqual((byte)255, frame.Pixels.Span[offset + 2]);
            Assert.AreEqual((byte)0, frame.Pixels.Span[offset]);
        }
    }

    [TestMethod]
    public async Task RendererTeardownDoesNotDispatchAttributionToRetiredControl()
    {
        using MapRenderer renderer = new();
        renderer.InitializeOffscreenForBenchmark(96, 64);
        renderer.SetLayerRenderPlan([new(LayerRenderKind.Ogc3DTiles, 0, 1, true, 1, TimeSpan.Zero, 0, 24, 0, 0)]);
        renderer.SetCameraTargetImmediately(0, 0, 18, 96, 64);
        renderer.RenderOffscreenFrameForBenchmark();
        List<string> updates = [];
        renderer.MeshAttributionChanged += (_, text) => updates.Add(text);
        await renderer.PublishMeshesAsync(1, MapCamera.CreateScene(0, 0, 18d, 96d, 64d),
            [new([], "Survey", 0, 0)], 0, default);
        renderer.Dispose();
        Assert.AreEqual("Survey", Assert.ContainsSingle(updates));
    }

    [TestMethod]
    public async Task TexturesInterpolateAcrossTrianglesAndNearerGeometryWins()
    {
        using MapRenderer renderer = new();
        renderer.InitializeOffscreenForBenchmark(96, 64);
        renderer.SetLayerRenderPlan([new(LayerRenderKind.Ogc3DTiles, 0, 1, true, 1, TimeSpan.Zero, 0, 24, 0, 0)]);
        renderer.SetCameraTargetImmediately(0, 0, 18, 96, 64);
        renderer.RenderOffscreenFrameForBenchmark();
        const float size = 32f / (256 << 18);
        MeshSurface front = new(0.5, 0.5, 0, 40075016,
            [new(new(-size, -size, 0), new(0, 0)), new(new(size, -size, 0), new(1, 0)),
             new(new(size, size, 0), new(1, 1)), new(new(-size, size, 0), new(0, 1))],
            [0, 1, 2, 0, 2, 3], [0, 0, 255, 255, 0, 255, 0, 255], 2, 1);
        MeshSurface back = front with { Height = -5, PixelWidth = 1, Pixels = [255, 0, 0, 255] };
        string? attribution = null;
        renderer.MeshAttributionChanged += (_, text) => attribution = text;
        await renderer.PublishMeshesAsync(1, MapCamera.CreateScene(0, 0, 18d, 96d, 64d),
            [new([front, back], "Survey", 0, 4)], 0, CancellationToken.None);
        var frame = renderer.CaptureOffscreenFrameForBenchmark();
        // Filtering at the tile edge must not pick up the opposite edge.
        Assert.AreEqual((byte)0, frame.Pixels.Span[4 * (32 * 96 + 16) + 1]);
        Assert.AreEqual((byte)0, frame.Pixels.Span[4 * (32 * 96 + 79) + 2]);
        Assert.IsGreaterThan((byte)220, frame.Pixels.Span[4 * (32 * 96 + 32) + 2]);
        Assert.IsGreaterThan((byte)220, frame.Pixels.Span[4 * (32 * 96 + 64) + 1]);
        Assert.AreEqual("Survey", attribution);
        renderer.SetLayerRenderPlan([]);
        Assert.AreEqual(string.Empty, attribution);
    }

    [TestMethod]
    public async Task PanDisplaysReadyMeshWhileSiblingRequestIsStillPending()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        using var server = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        server.Start();
        using MapRenderer renderer = new();
        renderer.InitializeOffscreenForBenchmark(96, 64);
        LayerRenderSnapshot layer = new(LayerRenderKind.Ogc3DTiles, 0, 1, true, 1, TimeSpan.Zero, 0, 24, 0, 0)
            { TilesetSource = new Uri($"http://{server.LocalEndpoint}/tileset.json") };
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        renderer.MeshAttributionChanged += (_, text) => { if (text == "Provider") published.TrySetResult(); };
        renderer.SetLayerRenderPlan([layer]);
        renderer.SetCameraTargetImmediately(0, 0, 22, 96, 64);
        renderer.RenderOffscreenFrameForBenchmark();
        using RasterTileManager manager = new(renderer);
        manager.SetLayers([], [layer]);
        manager.UpdateScene(MapCamera.CreateScene(0, 0, 22d, 96d, 64d));
        manager.Resume();
        using var manifest = await server.AcceptTcpClientAsync(token);
        await Respond(manifest, """
            {"asset":{"version":"1.1"},"root":{"refine":"REPLACE","geometricError":100,
             "transform":[0,1,0,0,0,0,1,0,1,0,0,0,6378137,0,0,1],
             "boundingVolume":{"box":[0,0,0,200000,0,0,0,200000,0,0,0,200000]},
             "children":[
              {"boundingVolume":{"box":[0,0,0,20,0,0,0,20,0,0,0,20]},"geometricError":0,"content":{"uri":"a.glb"}},
              {"boundingVolume":{"box":[0,0,0,20,0,0,0,20,0,0,0,20]},"geometricError":0,"content":{"uri":"b.glb"}}]}}
            """u8.ToArray());
        using var slow = await server.AcceptTcpClientAsync(token);
        using var fast = await server.AcceptTcpClientAsync(token);
        renderer.SetCameraTargetImmediately(.000002, 0, 22, 96, 64);
        renderer.RenderOffscreenFrameForBenchmark();
        await Respond(fast, MeshDecoderTests.CenteredGlb());
        await published.Task.WaitAsync(token);
        await Respond(slow, MeshDecoderTests.CenteredGlb());
        await manager.WaitForIdleAsync(token);
        Assert.IsFalse(server.Pending(), "The pan should reuse both in-flight tile requests.");

        async Task Respond(System.Net.Sockets.TcpClient client, byte[] body)
        {
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream);
            while (await reader.ReadLineAsync(token) is { Length: > 0 }) { }
            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n"), token);
            await stream.WriteAsync(body, token);
        }
    }

    [TestMethod]
    public async Task LocalTexturedTileStreamsThroughManagerAndCompositesAtLayerOpacity()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(folder.FullName, "tileset.json"), """
                {"asset":{"version":"1.0"},"geometricError":0,"root":{
                  "transform":[0,1,0,0,0,0,1,0,1,0,0,0,6378137,0,0,1],
                  "boundingVolume":{"box":[0,0,0,20,0,0,0,20,0,0,0,20]},
                  "refine":"REPLACE","geometricError":0,"content":{"uri":"tile.glb"}}}
                """);
            await File.WriteAllBytesAsync(Path.Combine(folder.FullName, "tile.glb"), MeshDecoderTests.CenteredGlb());
            using MapRenderer renderer = new();
            renderer.InitializeOffscreenForBenchmark(96, 64);
            renderer.SetPresentationSurface(PresentationSurfaceMode.Opaque, 0, 0, 0, 1);
            LayerRenderSnapshot layer = new(LayerRenderKind.Ogc3DTiles, 0, 1, true, 0.5, TimeSpan.Zero, 0, 24, 0, 0)
                { TilesetSource = new Uri(folder.FullName) };
            renderer.SetLayerRenderPlan([layer]);
            renderer.SetCameraTargetImmediately(0, 0, 22, 96, 64);
            renderer.RenderOffscreenFrameForBenchmark();
            using RasterTileManager manager = new(renderer);
            manager.SetLayers(Array.Empty<TileLayerSnapshot>(), [layer]);
            manager.UpdateScene(MapCamera.CreateScene(0, 0, 22d, 96d, 64d));
            manager.Resume();
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
            await manager.WaitForIdleAsync(timeout.Token);
            var frame = renderer.CaptureOffscreenFrameForBenchmark();
            const int center = 4 * (32 * 96 + 48);
            Assert.AreEqual(128, (int)frame.Pixels.Span[center + 2], 2);
            Assert.AreEqual((byte)0, frame.Pixels.Span[center]);
            renderer.SetLayerRenderPlan([]);
            Assert.AreEqual((byte)0, renderer.CaptureOffscreenFrameForBenchmark().Pixels.Span[center + 2]);
        }
        finally
        {
            folder.Delete(true);
        }
    }
}
