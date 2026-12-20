using System.Numerics;
using Windows.Devices.Geolocation;
using WinUIEx.Maps.Rendering;
using WinUIEx.Maps.Tests.UITestHelpers;

namespace WinUIEx.Maps.Tests;

[TestClass]
[DoNotParallelize]
public sealed class GeometryIdentifyTests
{
    [TestMethod]
    public void IdentifyApiHasOptionalDipToleranceAndCancellation()
    {
        foreach (string method in new[] { nameof(MapControl.IdentifyAsync), nameof(MapControl.IdentifyAllAsync) })
        {
            var api = typeof(MapControl).GetMethod(method,
                [typeof(Windows.Foundation.Point), typeof(double), typeof(CancellationToken)]);
            Assert.IsNotNull(api);
            Assert.AreEqual(1d, api.GetParameters()[1].DefaultValue);
            Assert.IsTrue(api.GetParameters()[2].IsOptional);
        }
        Assert.IsNull(typeof(MapControl).GetProperty("IsIdentifyEnabled"));
        Assert.IsNull(typeof(MapIdentifyResult).GetProperty("SourceLayer"));
        Assert.IsNull(typeof(MapIdentifyResult).GetProperty("FeatureId"));
        Assert.IsNull(typeof(MapIdentifyResult).GetProperty("Geometry"));
        Assert.IsNull(typeof(MapIdentifyResult).GetProperty("Attributes"));
        Assert.AreEqual(typeof(MapGeometry), typeof(MapFeature).GetProperty("Geometry")?.PropertyType);
        Assert.AreEqual(typeof(GeoboundingBox), typeof(MapGeometry).GetProperty("Bounds")?.PropertyType);
        Assert.IsNull(typeof(MapElement).GetProperty("Geometry"));
        var getGeometry = typeof(MapElement).GetMethod(nameof(MapElement.GetGeometry), Type.EmptyTypes);
        Assert.IsNotNull(getGeometry);
        Assert.IsFalse(getGeometry.IsStatic);
        Assert.IsFalse(getGeometry.IsVirtual);
        Assert.AreEqual(typeof(MapGeometry), getGeometry.ReturnType);
        Assert.IsNotNull(typeof(MapPolygon).GetConstructor(Type.EmptyTypes));
        Assert.IsNotNull(typeof(MapPolygon).GetConstructor([typeof(MapPolygonGeometry)]));
    }

    [TestMethod]
    public async Task TileOnlyHitKeepsAttributesButNeverReturnsFragments()
    {
        var feature = new VectorTileFeature("road", VectorTileGeometryType.LineString, [],
            [new("name", VectorTileValue.FromString("Main"))], [new([new(0, 0.5), new(1, 0.5)])], []);
        MapIdentifyResult hit = new(null!, null, feature);
        var pending = hit.GetFeatureAsync();
        Assert.IsTrue(pending.IsCompletedSuccessfully);
        var record = await pending;
        Assert.IsNotNull(record);
        Assert.IsNull(record.Geometry);
        Assert.AreEqual("Main", record.Attributes["name"]);
        await Assert.ThrowsAsync<OperationCanceledException>(() => hit.GetFeatureAsync(new(true)).AsTask());
    }

    [TestMethod]
    public async Task ElementGeometryRetainsOriginalPathsAfterEdits()
    {
        Geopath path = new(new List<BasicGeoposition>
        {
            new() { Longitude = 10, Altitude = 42 },
            new() { Longitude = 11 },
            new() { Longitude = 10, Latitude = 1 }
        });
        MapPolygon polygon = new();
        polygon.Paths.Add(path);
        MapIdentifyResult hit = new(null!, polygon, null);
        polygon.Paths.Clear();
        var pending = hit.GetFeatureAsync();
        Assert.IsTrue(pending.IsCompletedSuccessfully);
        var geometry = (MapPolygonGeometry)(await pending)!.Geometry!;
        Assert.IsNull(polygon.GetGeometry());
        Assert.AreSame(path, geometry.Parts[0].ExteriorRing);
        Assert.AreSame(path, new MapPolygon(geometry).Path);
        Assert.AreSame(path, ((MapPolylineGeometry)new MapPolyline { Path = path }.GetGeometry()!).Paths[0]);
    }

    [TestMethod]
    public void EvenOddPolygonPreservesDisjointPartsHolesAndIslands()
    {
        static Geopath Square(double origin, double size) => new(new List<BasicGeoposition>
        {
            new() { Longitude = origin, Latitude = origin },
            new() { Longitude = origin + size, Latitude = origin },
            new() { Longitude = origin + size, Latitude = origin + size },
            new() { Longitude = origin, Latitude = origin + size }
        });
        Geopath exterior = Square(0, 10), hole = Square(1, 8), island = Square(2, 1), other = Square(15, 2);
        MapPolygon polygon = new();
        foreach (var path in new[] { hole, island, other, exterior })
            polygon.Paths.Add(path);
        var geometry = (MapPolygonGeometry)polygon.GetGeometry()!;
        Assert.HasCount(3, geometry.Parts);
        var shell = geometry.Parts.Single(part => part.ExteriorRing == exterior);
        Assert.AreSame(hole, Assert.ContainsSingle(shell.InteriorRings));
        Assert.IsTrue(geometry.Parts.Any(part => part.ExteriorRing == island));
        var restored = new MapPolygon(geometry);
        Assert.HasCount(4, restored.Paths);
        foreach (var path in polygon.Paths)
            Assert.Contains(path, restored.Paths);
        Assert.AreEqual(17d, geometry.Bounds.NorthwestCorner.Latitude, 1e-6);
    }

    [TestMethod]
    public void GeometryCopiesInputsAndComputesBoundsAcrossAllParts()
    {
        Geopoint point = new(new BasicGeoposition { Longitude = 10, Latitude = 5 });
        var points = new List<Geopoint> { point, new(new BasicGeoposition { Longitude = 12, Latitude = -10 }) };
        var group = new MapMultiPointGeometry(points);
        points.Clear();
        Assert.HasCount(2, group.Points);
        Assert.AreEqual(10d, new MapPointGeometry(point).Bounds.Center.Longitude, 1e-6);
        var line = new MapPolylineGeometry(new Geopath(new List<BasicGeoposition>
        {
            new() { Longitude = 15 }, new() { Longitude = 30 }
        }));
        var geometry = new MapGeometryCollection(new MapGeometry[] { group, line });
        Assert.AreEqual(30d, geometry.Bounds.SoutheastCorner.Longitude, 1e-6);
        Assert.AreEqual(-10d, geometry.Bounds.SoutheastCorner.Latitude, 1e-6);
        Assert.Throws<ArgumentException>(() => new MapMultiPointGeometry([]));
    }

    [TestMethod]
    public async Task StreamingCachedAndPendingTilesPreservePolygonHolesAndLineGaps()
    {
        TileId first = new(14, 4823, 6160);
        TileId second = new(first.Zoom, first.X + 1, first.Y);
        byte[] bytes = new MapboxVectorTileBuilder()
            .AddPolygon("area", [
                [new(0, 0), new(4096, 0), new(4096, 4096), new(0, 4096)],
                [new(1024, 1024), new(1024, 3072), new(3072, 3072), new(3072, 1024)]])
            .AddLine("road", [new(0, 2048), new(4096, 2048)])
            .Build();
        const string style = """
            {"version":8,"layers":[
              {"type":"fill","source-layer":"area","paint":{"fill-color":"#408080"}},
              {"type":"line","source-layer":"road","paint":{"line-color":"#8040c0","line-width":4,"line-gap-width":8}}]}
            """;
        var source = TestVectorTileSource.Create(first, bytes, style, "{}", [0, 0, 0, 0], 1, 1);
        var center = source.TileCenter;
        using MapRenderer renderer = new();
        renderer.InitializeOffscreenForBenchmark(512, 256);
        renderer.SetCameraTargetImmediately(center.Longitude, center.Latitude, first.Zoom, 512, 256, 0, 0);
        renderer.SetLayerRenderPlan([new(LayerRenderKind.VectorPoints, 0, 1, true, 1,
            TimeSpan.FromMinutes(1), 0, 24, 0, 256)]);
        renderer.ActivateRasterTileSet(1, 1, 1,
            MapCamera.CreateScene(center.Longitude, center.Latitude, first.Zoom, first.Zoom, 512, 256),
            _ => true, RasterSourceKind.Custom, LayerRenderKind.VectorPoints, false);
        renderer.AddVectorTileForBenchmark(new(1, first), VectorTileDecoder.Decode(bytes), source.StyleAssets);
        renderer.SetVectorTileAgeForBenchmark(new(1, first), TimeSpan.FromSeconds(30));
        await CheckTile(128);
        renderer.SetVectorTileAgeForBenchmark(new(1, first), TimeSpan.FromMinutes(2));
        await CheckTile(128);
        await CheckTile(128);
        renderer.AddVectorTileForBenchmark(new(1, second), VectorTileDecoder.Decode(bytes), source.StyleAssets);
        renderer.SetVectorTileAgeForBenchmark(new(1, second), TimeSpan.FromSeconds(30));
        await CheckTile(384);
        await CheckTile(384);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            renderer.IdentifyAsync(128, 128, true, token: cancelled.Token));

        async Task CheckTile(int left)
        {
            renderer.RenderOffscreenFrameForBenchmark();
            var hole = await renderer.IdentifyAsync(left + 96, 128, true);
            Assert.IsNull(hole.First);
            var gap = await renderer.IdentifyAsync(left + 32, 128, true);
            Assert.AreEqual("area", gap.First?.Feature?.SourceLayer);
            var both = await renderer.IdentifyAsync(left + 32, 134, false);
            Assert.HasCount(2, both.Hits!);
            Assert.AreEqual("road", both.Hits![0].Feature?.SourceLayer);
            Assert.AreEqual("area", both.Hits[1].Feature?.SourceLayer);
            Assert.HasCount(2, Assert.ContainsSingle(both.Hits[1].Feature!.Polygons).Rings);
            var near = await renderer.IdentifyAsync(left + 96, 128, true, 6);
            Assert.AreEqual("road", near.First?.Feature?.SourceLayer);
            Assert.IsNull((await renderer.IdentifyAsync(left + 96, 131.25, true, 0)).First);
            Assert.AreEqual("road", (await renderer.IdentifyAsync(left + 96, 131.25, true)).First?.Feature?.SourceLayer);
        }
    }

    [TestMethod]
    public void ReleasedGeometryRetainsOnlyPaintedBandsInReverseDrawOrder()
    {
        VectorTileFeature bottom = new("bottom", VectorTileGeometryType.LineString, [], [], [], []);
        VectorTileFeature top = bottom with { SourceLayer = "top" };
        VectorLineStyle style = new(Vector4.One, 4, VectorLineCap.Butt, VectorLineJoin.Miter,
            GapWidth: 8);
        IIdentifySource source;
        using (MapRenderer.NativeGeometryBuffer buffer = new())
        {
            var bands = MapRenderer.ExpandVectorLineTriangles(new MapScreenPoint[] { new(10, 50), new(90, 50) }, style, 100, 100);
            MapRenderer.FeatureRuns runs = new();
            foreach (var point in bands)
                buffer.Add(point);
            for (int i = 0; i < 12; i++)
            {
                buffer.Add(new(i, 0));
                buffer.Add(new(i, 1));
                buffer.Add(new(i + 1, 1));
            }
            runs.Record(buffer.Count, bottom);
            runs.Record(buffer.Count, bottom with { SourceLayer = "clipped" });
            foreach (var point in bands)
                buffer.Add(point);
            runs.Record(buffer.Count, top);
            source = runs.Build(buffer, CancellationToken.None);
        }

        IdentifyQuery all = new(false);
        source.Query(37, 56, ref all);
        Assert.HasCount(2, all.Hits!);
        Assert.AreSame(top, all.Hits![0].Feature);
        Assert.AreSame(bottom, all.Hits[1].Feature);
        Assert.AreSame(top, First(source, 37, 44));
        Assert.IsNull(First(source, 37, 50));
        Assert.IsNull(First(source, 37, 59));
        Assert.IsNull(First(source, 9, 56));
    }

    [TestMethod]
    public void PitchedPanQueriesTheReprojectedMesh()
    {
        VectorTileFeature polygon = new("area", VectorTileGeometryType.Polygon, [], [], [], []);
        using MapRenderer.NativeGeometryBuffer buffer = new();
        VisibleTile tile = new(default, 0, 175, 120, 40);
        var triangle = MapRenderer.ProjectVectorPolygonTriangles(
            new VectorTilePoint[] { new(0, 0), new(0, 1), new(1, 0) }, tile, 600, 400, 0, 52);
        foreach (var point in triangle)
            buffer.Add(point);
        MapRenderer.FeatureRuns runs = new();
        runs.Record(buffer.Count, polygon);
        var source = runs.Build(buffer, CancellationToken.None);
        MapCamera.TransformViewportOffset(185 - 300, 130 - 200, 0, 52, 400, out double x, out double y);
        Assert.AreSame(polygon, First(source, x + 300, y + 200));
        MapCamera.TransformViewportOffset(205 - 300, 150 - 200, 0, 52, 400, out x, out y);
        Assert.IsNull(First(source, x + 300, y + 200));
        Assert.IsNull(First(source, 110, 90));
    }

    private static VectorTileFeature? First(IIdentifySource source, double x, double y)
    {
        IdentifyQuery query = new(true);
        source.Query(x, y, ref query);
        return query.First?.Feature;
    }
}
