using System.Reflection;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using Microsoft.UI.Xaml;
using WinUIEx.Maps.Rendering;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Windows.Devices.Geolocation;
using Windows.Web.Http;
using Windows.Web.Http.Filters;

namespace WinUIEx.Maps.Tests;

[TestClass]
public sealed class TileLayerTests
{
    [TestMethod]
    public void ApplicationTileLayerHasNoTransportProperties()
    {
        Type type = typeof(TileLayerBase);
        Assert.IsTrue(type.IsPublic && type.IsAbstract);
        Assert.AreEqual(typeof(MapLayer), type.BaseType);
        foreach (string name in new[] { "Bounds", "TileSize", "MinZoom", "MaxZoom",
            "MinSourceZoom", "MaxSourceZoom", "FadeDuration" })
            AssertDependencyProperty(type.GetField(name + "Property"));
        foreach (string name in new[] { "TileUrl", "StyleUrl", "RequestHeaders", "Subdomains", "IsTMS" })
            Assert.IsNull(type.GetProperty(name));
        var factory = type.GetMethod("CreateTileRequestHandler", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Assert.IsTrue(factory.IsAbstract && factory.IsFamily);
        Assert.AreEqual(typeof(Func<TileRequest, CancellationToken, ValueTask>), factory.ReturnType);
        var query = type.GetMethod("CreateFeatureRequestHandler", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Assert.IsTrue(query.IsFamily && query.IsVirtual && !query.IsAbstract);
        var notify = type.GetMethod("NotifyStyleChanged", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Assert.IsTrue(notify.IsFamily && notify.IsVirtual && !notify.IsAbstract);
        Assert.AreEqual(typeof(Func<FeatureRequest, CancellationToken, ValueTask>), query.ReturnType);
        Assert.IsNull(typeof(MapIdentifyResult).GetProperty("CanQueryFeature"));
        Assert.IsNull(typeof(MapIdentifyResult).GetMethod("QueryFeatureAsync"));
        Assert.IsNull(typeof(MapIdentifyResult).GetMethod("QueryFeaturesAsync"));
        var getFeature = typeof(MapIdentifyResult).GetMethod("GetFeatureAsync", [typeof(CancellationToken)])!;
        Assert.IsFalse(getFeature.IsStatic);
        Assert.IsTrue(getFeature.GetParameters()[0].IsOptional);
        Assert.AreEqual(typeof(ValueTask<MapFeature>), getFeature.ReturnType);
    }

    [TestMethod]
    public void PaintDiffPreservesOpacityAndLeavesUnchangedRulesAlone()
    {
        const string original = """
            {"version":8,"layers":[
                {"type":"fill","paint":{"fill-color":"#ff0000"}},
                {"type":"fill","paint":{"fill-color":"#ff0000","fill-outline-color":"#000000"}},
                {"type":"line","paint":{"line-color":"#ff0000","line-width":2}}]}
            """;
        var paint = VectorStyleState.Reconcile(original, original.Replace("#ff0000", "#0000ff"));
        Assert.IsNotNull(paint);
        System.Numerics.Vector4 red = new(.25f, 0, 0, .25f), blue = new(0, 0, .25f, .25f);
        Assert.AreEqual(blue, paint.Resolve(0, false, red));
        Assert.AreEqual(blue, paint.Resolve(0, true, red));
        Assert.AreEqual(red, paint.Resolve(1, true, red));
        Assert.AreEqual(blue, paint.Resolve(2, false, red));
        Assert.AreEqual(red, paint.Resolve(3, false, red));
        var restored = VectorStyleState.Reconcile(original, original, paint);
        Assert.IsNotNull(restored);
        Assert.AreEqual(red, restored.Resolve(2, false, blue));
        Assert.AreEqual(blue, paint.Resolve(2, false, red));
        Assert.AreSame(restored, VectorStyleState.Reconcile(original, original + " ", restored));
        Assert.IsNull(VectorStyleState.Reconcile(original, original.Replace("#ff0000", "#0000ff80")));
        Assert.IsNull(VectorStyleState.Reconcile(original, original.Replace("width\":2", "width\":3")));
        Assert.IsNull(VectorStyleState.Reconcile(original, original.Replace("\"#ff0000\"", """["get","color"]""")));
    }

    [TestMethod]
    public async Task HandlerClipsCrossingLinesAndPreservesSeamsWhenSimplifying()
    {
        var session = new HandlerTileAcquisitionSession((request, token) =>
        {
            var builder = request.CreateVectorTileBuilder();
            builder.AddLine("line", [
                new() { Longitude = -0.1, Latitude = -0.01 },
                new() { Longitude = 0.000001, Latitude = -0.01 },
                new() { Longitude = 0.1, Latitude = -0.01 },
            ]);
            return ValueTask.CompletedTask;
        }, """{"version":8,"layers":[{"id":"line","type":"line","source-layer":"line","paint":{"line-width":2}}]}""",
            new TileLayerBounds(-1, -1, 1, 1), 256, 10, 18);
        Assert.IsFalse(session.IncludesTile(new TileId(14, 0, 0)));
        var id = new TileId(14, 8192, 8192);
        Assert.IsTrue(session.IncludesTile(id));
        var tile = await session.GetVectorTileAsync(id, default);
        var line = Assert.ContainsSingle(tile.StyleAssets.ResolveLines(tile.Features, id.Zoom).Lines);
        Assert.AreEqual(2, line.Points.Length);
        Assert.AreEqual(0d, line.Points[0].X, 1e-9);
        Assert.AreEqual(1d, line.Points[1].X, 1e-9);
    }

    [TestMethod]
    public async Task HandlerResolvesLineAttributesAndLocalRoadLabels()
    {
        var session = new HandlerTileAcquisitionSession((request, _) =>
        {
            var builder = request.CreateVectorTileBuilder();
            BasicGeoposition[] path = [new() { Longitude = 1 }, new() { Longitude = 45 }];
            KeyValuePair<string, string>[] properties = [new("class", "1"), new("name", "Main St")];
            builder.AddLine("roads", path, properties);
            properties[0] = new("class", "4");
            properties[1] = new("name", "");
            builder.AddLine("roads", path, properties);
            return ValueTask.CompletedTask;
        }, """
        {"version":8,"layers":[
          {"id":"road","type":"line","source-layer":"roads",
           "paint":{"line-width":["interpolate",["linear"],["zoom"],0,1,1,["match",["get","class"],"1",7,3],2,12]}},
          {"id":"name","type":"symbol","source-layer":"roads","filter":["!=","name",""],
           "layout":{"symbol-placement":"line","text-field":["get","name"],"text-font":["Segoe UI"],"text-size":12}}
        ]}
        """, TileLayerBounds.World, 256, 0, 18);
        var tile = await session.GetVectorTileAsync(new TileId(1, 1, 1), default);
        var lines = tile.StyleAssets.ResolveLines(tile.Features, 1).Lines;
        Assert.HasCount(2, lines);
        Assert.AreEqual(7d, lines[0].Style.Width, 1e-6);
        Assert.AreEqual(3d, lines[1].Style.Width, 1e-6);
        var labels = tile.StyleAssets.ResolveSymbols(tile.Features, 1);
        Assert.IsNotEmpty(tile.SpriteTextures);
        Assert.IsNotEmpty(labels.Symbols);
        Assert.IsTrue(labels.Symbols.All(s => s.LinePoints == lines[0].Points));
    }

    [TestMethod]
    public void BuilderCopiesPointAndPolygonFieldsWithoutMergingDistinctRecords()
    {
        var builder = new VectorTileBuilder(new TileId(0, 0, 0), 256, default);
        KeyValuePair<string, string>[] fields = [new("name", "First")];
        builder.AddPoint("places", default, fields, null);
        fields[0] = new("name", "Second");
        builder.AddPoint("places", new() { Longitude = 10 }, fields, null);
        fields[0] = new("name", "Park");
        builder.AddPolygon("areas", [new BasicGeoposition[]
        {
            new() { Longitude = 1, Latitude = 1 },
            new() { Longitude = 1, Latitude = 10 },
            new() { Longitude = 10, Latitude = 10 },
        }], fields, null);
        fields[0] = new("name", "Changed");
        var features = builder.Build().Features;
        Assert.HasCount(3, features);
        Assert.AreSequenceEqual(new[] { "First", "Second", "Park" },
            features.Select(feature => Assert.ContainsSingle(feature.Properties).Value.StringValue).ToArray());
        Assert.ContainsSingle(features[2].Polygons);
    }

    [TestMethod]
    public void BuilderSimplifiesDenseSegmentsButPreservesCornersAndSeams()
    {
        var builder = new VectorTileBuilder(new TileId(1, 1, 1), 256, default);
        var path = Enumerable.Range(-1, 92)
            .Select(i => new BasicGeoposition { Longitude = i, Latitude = -10 }).ToList();
        path.Add(new() { Longitude = 90, Latitude = -30 });
        builder.AddLine("roads", path.ToArray());
        var line = Assert.ContainsSingle(Assert.ContainsSingle(builder.Build().Features).Lines);
        Assert.AreEqual(3, line.Points.Length);
        Assert.AreEqual(0d, line.Points[0].X, 1e-12);
        Assert.AreEqual(0.5, line.Points[1].X, 1e-12);
        Assert.IsGreaterThan(line.Points[1].Y, line.Points[2].Y);
    }

    [TestMethod]
    public void BuilderAssignsBoundaryPointsOnceAndTessellatesPolygonHoles()
    {
        var west = new VectorTileBuilder(new TileId(1, 0, 1), 256, default);
        var east = new VectorTileBuilder(new TileId(1, 1, 1), 256, default);
        west.AddPoint("places", default);
        east.AddPoint("places", default);
        east.AddPoint("places", new() { Longitude = 20, Latitude = -5 });
        Assert.IsEmpty(west.Build().Features);
        static BasicGeoposition[] Square(double min, double max) =>
        [
            new() { Longitude = min, Latitude = -min }, new() { Longitude = max, Latitude = -min },
            new() { Longitude = max, Latitude = -max }, new() { Longitude = min, Latitude = -max },
            new() { Longitude = min, Latitude = -min },
        ];
        east.AddPolygon("land", [Square(1, 30), Square(5, 10)]);
        east.AddPolygon("land", [Square(40, 45)]);
        east.AddPolygon("land", [Square(-30, -10)]);
        var features = east.Build().Features;
        Assert.AreEqual(2, features.Single(f => f.GeometryType == VectorTileGeometryType.MultiPoint).Points.Length);
        var polygons = features.Single(f => f.GeometryType == VectorTileGeometryType.MultiPolygon).Polygons;
        Assert.AreEqual(2, polygons.Length);
        Assert.AreEqual(2, polygons[0].Rings.Length);
        var triangles = polygons[0].FillTriangles;
        double area = 0;
        for (int i = 0; i < triangles.Length; i += 3)
        {
            var a = triangles[i];
            var b = triangles[i + 1];
            var c = triangles[i + 2];
            area += Math.Abs((b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X)) / 2;
        }
        static double Area(VectorTileRing ring) => (ring.Points[2].X - ring.Points[0].X) *
            (ring.Points[2].Y - ring.Points[0].Y);
        Assert.AreEqual(Area(polygons[0].Rings[0]) - Area(polygons[0].Rings[1]), area, 1e-12);
        Assert.ThrowsExactly<InvalidOperationException>(() => east.AddPoint("places", default));
    }

    [TestMethod]
    public async Task HandlerReleasesPooledImageWhenCallbackFails()
    {
        PooledByteBuffer? image = null;
        var session = new HandlerTileAcquisitionSession((request, _) =>
        {
            byte[] source = [1, 2, 3];
            request.SetImage(source);
            source[0] = 4;
            image = request.Image;
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, image!.Memory.ToArray());
            throw new InvalidDataException();
        }, null, TileLayerBounds.World, 256, 0, 18);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => session.GetTileAsync(default, default));
        Assert.IsNotNull(image);
        Assert.ThrowsExactly<ObjectDisposedException>(() => image.CreateReadStream());
    }

    [TestMethod]
    public void TileResponseCannotBeMissingMixedOrReused()
    {
        var request = new TileRequest(new TileId(1, 0, 0), 256, true, default);
        Assert.ThrowsExactly<InvalidOperationException>(request.VerifyResponse);
        Assert.ThrowsExactly<InvalidOperationException>(() => request.SetImage([1]));
        request.SetEmpty();
        request.VerifyResponse();
        Assert.IsEmpty(request.Features!.Features);
        Assert.ThrowsExactly<InvalidOperationException>(() => request.CreateVectorTileBuilder());
        var canceled = new TileRequest(new TileId(0, 0, 0), 256, false, new CancellationToken(true));
        Assert.ThrowsExactly<OperationCanceledException>(canceled.SetEmpty);
    }

    [TestMethod]
    public void PublicApiHasDocumentedDependencyPropertyShape()
    {
        Assert.IsTrue(typeof(MapLayer).IsAssignableFrom(typeof(TileLayer)));
        Assert.IsFalse(typeof(TileLayer).IsSealed);
        ConstructorInfo constructor = Assert.ContainsSingle(typeof(TileLayer).GetConstructors());
        ParameterInfo[] parameters = constructor.GetParameters();
        Assert.AreSequenceEqual(new[] { typeof(TileLayerOptions), typeof(string) }, parameters.Select(p => p.ParameterType));
        foreach (var parameter in parameters)
        {
            Assert.IsTrue(parameter.IsOptional);
        }
        Assert.AreSequenceEqual(
            new[] { "TileUrl", "StyleUrl", "RequestHeaders", "Bounds", "IsTMS",
             "MaxSourceZoom", "MinSourceZoom", "Subdomains", "TileSize",
             "MinZoom", "MaxZoom", "FadeDuration" },
            typeof(TileLayer)
                .GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
                .Where(property => property.CanWrite)
                .Select(property => property.Name));

        foreach (string name in new[]
        {
            nameof(MapLayer.IsVisible),
            nameof(MapLayer.Opacity),
        })
        {
            AssertDependencyProperty(typeof(MapLayer).GetField(name + "Property"));
        }
        foreach (string name in new[]
        {
            nameof(TileLayer.TileUrl),
            nameof(TileLayer.StyleUrl),
            nameof(TileLayer.RequestHeaders),
            nameof(TileLayer.Bounds),
            nameof(TileLayer.IsTMS),
            nameof(TileLayer.MaxSourceZoom),
            nameof(TileLayer.MinSourceZoom),
            nameof(TileLayer.Subdomains),
            nameof(TileLayer.TileSize),
            nameof(TileLayer.MinZoom),
            nameof(TileLayer.MaxZoom),
            nameof(TileLayer.FadeDuration),
        })
        {
            AssertDependencyProperty(typeof(TileLayer).GetField(name + "Property"));
        }
        PropertyInfo id = typeof(TileLayer).GetProperty(nameof(TileLayer.Id))!;
        Assert.IsTrue(id.CanRead);
        Assert.IsFalse(id.CanWrite);
        MethodInfo createSnapshot = typeof(TileLayer).GetMethod(
            "CreateSnapshot",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.IsTrue(createSnapshot.IsVirtual);
        Assert.IsFalse(createSnapshot.IsPublic);
        Assert.IsNull(Type.GetType("WinUIEx.Maps.TileSource, WinUIEx.Maps"));
        Assert.AreEqual(typeof(MapLayer), typeof(AzureTileLayer).BaseType);
        Assert.IsTrue(typeof(AzureTileLayer).IsAbstract);
        Assert.IsTrue(typeof(AzureTileLayer).IsAssignableFrom(typeof(AzureBaseTileLayer)));
        Assert.IsTrue(typeof(AzureBaseTileLayer).IsSealed);
        Assert.IsNull(Type.GetType("WinUIEx.Maps.Rendering.TileManager, WinUIEx.Maps"));
        Assert.IsNull(Type.GetType("WinUIEx.Maps.Rendering.CustomRasterTileManager, WinUIEx.Maps"));
        Assert.IsNull(Type.GetType("WinUIEx.Maps.Rendering.AzureMapsTileSource, WinUIEx.Maps"));
    }

    [TestMethod]
    public void OptionDefaultsMatchRasterContract()
    {
        TileLayerOptions options = new();

        Assert.AreEqual(string.Empty, options.TileUrl);
        Assert.IsNull(options.StyleUrl);
        Assert.IsEmpty(options.RequestHeaders);
        Assert.AreEqual(TileLayerBounds.World, options.Bounds);
        Assert.IsFalse(options.IsTMS);
        Assert.AreEqual(22, options.MaxSourceZoom);
        Assert.AreEqual(0, options.MinSourceZoom);
        Assert.IsEmpty(options.Subdomains);
        Assert.AreEqual(512, options.TileSize);
        Assert.AreEqual(0, options.MinZoom);
        Assert.AreEqual(24, options.MaxZoom);
        Assert.Contains(nameof(MapStyle.Blank), Enum.GetNames<MapStyle>());
        Assert.AreSequenceEqual(
            new[] {
                nameof(MapStyle.RoadRaster),
                nameof(MapStyle.GrayscaleDarkRaster),
                nameof(MapStyle.Satellite),
                nameof(MapStyle.RoadShadedReliefRaster),
                nameof(MapStyle.Blank),
                nameof(MapStyle.BlankAccessible),
                nameof(MapStyle.GrayscaleLight),
                nameof(MapStyle.Night),
                nameof(MapStyle.HighContrastDark),
                nameof(MapStyle.HighContrastLight),
                nameof(MapStyle.SatelliteWithRoads),
                nameof(MapStyle.Road),
                nameof(MapStyle.GrayscaleDark),
                nameof(MapStyle.RoadShadedRelief),
            },
            Enum.GetNames<MapStyle>());
        Assert.AreEqual(
            0,
            (int)Enum.Parse<MapStyle>(nameof(MapStyle.RoadRaster)));
        Assert.AreEqual(
            1,
            (int)Enum.Parse<MapStyle>(nameof(MapStyle.GrayscaleDarkRaster)));
        Assert.AreEqual(
            3,
            (int)Enum.Parse<MapStyle>(nameof(MapStyle.RoadShadedReliefRaster)));
        Assert.AreEqual(4, (int)Enum.Parse<MapStyle>(nameof(MapStyle.Blank)));
        Assert.AreEqual(11, (int)Enum.Parse<MapStyle>(nameof(MapStyle.Road)));
        Assert.AreEqual(
            12,
            (int)Enum.Parse<MapStyle>(nameof(MapStyle.GrayscaleDark)));
        Assert.AreEqual(
            13,
            (int)Enum.Parse<MapStyle>(nameof(MapStyle.RoadShadedRelief)));
    }

    [TestMethod]
    public void BoundsRejectInvalidOrWrappedBoxes()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => new TileLayerBounds(-181, -10, 10, 10));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => new TileLayerBounds(10, -10, -10, 10));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => new TileLayerBounds(-10, double.NaN, 10, 10));
    }

    [TestMethod]
    public void UrlExpansionSupportsAliasesTmsQuadkeySubdomainAndBbox()
    {
        TileLayerSnapshot aliases = Snapshot(
            "https://tiles.example/[level]/[column]/[row].png",
            isTms: false);
        Assert.AreEqual(
            "https://tiles.example/3/2/5.png",
            CustomAcquisition(aliases).ExpandUrl(new TileId(3, 2, 5)));

        TileLayerSnapshot braces = Snapshot(
            "https://{subdomain}.example/{z}/{x}/{y}/{quadkey}?bbox={bbox-epsg-3857}",
            isTms: true,
            subdomains: ["a"]);
        string expanded = CustomAcquisition(braces).ExpandUrl(new TileId(3, 2, 5));
        Assert.StartsWith("https://a.example/3/2/2/212?bbox=", expanded);
        Assert.DoesNotContain("{", expanded);
    }

    [TestMethod]
    public void TileUrlValidationAcceptsSubdomainTemplates()
    {
        TileLayer.ValidateTileUrl(
            "https://{subdomain}.example/{z}/{x}/{y}.pbf");

        Assert.ThrowsExactly<ArgumentException>(
            () => TileLayer.ValidateTileUrl(
                "https://{unknown}.example/{z}/{x}/{y}.pbf"));
    }

    [TestMethod]
    [DataRow(8.9, 256, 8)]
    [DataRow(8.9, 512, 7)]
    [DataRow(8.9, 128, 9)]
    [DataRow(8.9, 1, 11)]
    [DataRow(0d, 512, 0)]
    [DataRow(0.99, 512, 0)]
    [DataRow(0d, 1024, 0)]
    [DataRow(1d, 1024, 0)]
    public void TileSizeSelectsLogicalSourceZoom(double zoom, int tileSize, int expected)
    {
        Assert.AreEqual(
            expected,
            CustomRasterTileAcquisitionSession.GetSourceZoom(zoom, tileSize));
    }

    [TestMethod]
    public void BoundsFilterUsesTileWorldCoverage()
    {
        TileLayerBounds northWest = new(-180, 0, 0, MapCamera.MaximumLatitude);

        Assert.IsTrue(CustomRasterTileAcquisitionSession.IntersectsBounds(
            new TileId(1, 0, 0),
            northWest));
        Assert.IsFalse(CustomRasterTileAcquisitionSession.IntersectsBounds(
            new TileId(1, 1, 1),
            northWest));
    }

    [TestMethod]
    public void QuadkeyUsesStandardDigitOrder()
    {
        Assert.AreEqual("1203", CustomRasterTileAcquisitionSession.GetQuadKey(4, 9, 5));
    }

    [TestMethod]
    [DataRow(0d, 300d, 0.5, 0d)]
    [DataRow(150d, 300d, 0.5, 0.25)]
    [DataRow(300d, 300d, 0.5, 0.5)]
    [DataRow(0d, 0d, 0.5, 0.5)]
    [DataRow(600d, 300d, 1d, 1d)]
    public void FadeMultipliesLayerOpacity(
        double elapsedMilliseconds,
        double fadeMilliseconds,
        double opacity,
        double expected)
    {
        double actual = MapRenderer.ComputeLayerTileOpacity(
                TimeSpan.FromMilliseconds(elapsedMilliseconds),
                TimeSpan.FromMilliseconds(fadeMilliseconds),
                opacity);

        Assert.AreEqual(Math.Round(expected, 10), Math.Round(actual, 10));
    }

    [TestMethod]
    public void VisibilityOpacityAndZoomControlAcquisition()
    {
        TileLayerSnapshot visible = Snapshot("https://tiles.example/{z}/{x}/{y}", false);

        Assert.IsTrue(RasterTileManager.ShouldAcquire(visible, 12));
        Assert.IsFalse(RasterTileManager.ShouldAcquire(visible with { IsVisible = false }, 12));
        Assert.IsFalse(RasterTileManager.ShouldAcquire(visible with { Opacity = 0 }, 12));
        Assert.IsFalse(RasterTileManager.ShouldAcquire(visible with { MinZoom = 13 }, 12));
        Assert.IsFalse(RasterTileManager.ShouldAcquire(visible with { MaxZoom = 12 }, 12));
        Assert.IsNull(RasterTileManager.NormalizeSourceZoom(12, 13, 22));
    }

    [TestMethod]
    public void SourceKeyChangesOnlyForAcquisitionConfiguration()
    {
        TileLayerSnapshot original = Snapshot("https://tiles.example/{z}/{x}/{y}", false);

        Assert.AreEqual(original.SourceKey, (original with { Opacity = 0.25 }).SourceKey);
        Assert.AreNotEqual(
            original.SourceKey,
            Snapshot("https://other.example/{z}/{x}/{y}", false).SourceKey);
        Assert.AreNotEqual(original.SourceKey, Snapshot(
            "https://tiles.example/{z}/{x}/{y}",
            true).SourceKey);
        Assert.AreNotEqual(
            original.SourceKey,
            Snapshot("https://tiles.example/{z}/{x}/{y}", false, tileSize: 512).SourceKey);
    }

    [TestMethod]
    public void HeterogeneousRenderPlanPreservesFirstToLastOrder()
    {
        LayerRenderPlanBuilder builder = new();
        builder.Add(new(
            LayerRenderKind.RasterTiles, 0, 11, true, 1, TimeSpan.Zero, 0, 24, 0, 256));
        builder.Add(new(
            LayerRenderKind.MapElements, 1, 0, true, 0.75, TimeSpan.Zero, 0, 24, 0, 256));
        builder.Add(new(
            LayerRenderKind.RasterTiles, 2, 12, true, 0.5, TimeSpan.Zero, 0, 24, 0, 256));
        builder.Add(new(
            LayerRenderKind.MapElements, 3, 0, true, 1, TimeSpan.Zero, 0, 24, 0, 256));

        LayerRenderSnapshot[] plan = builder.Build();

        Assert.AreSequenceEqual(
            new[] { LayerRenderKind.RasterTiles, LayerRenderKind.MapElements,
             LayerRenderKind.RasterTiles, LayerRenderKind.MapElements },
            plan.Select(item => item.Kind));
        Assert.AreSequenceEqual(new[] { 0, 1, 2, 3 }, plan.Select(item => item.LayerIndex));
    }

    [TestMethod]
    public void HiddenAzureLayerIsPrependedWithoutChangingPublicLayerIdentityOrIndexes()
    {
        TileLayerSnapshot azure = new(
            100,
            0,
            new AzureTileAcquisitionSession(MapStyle.RoadRaster, "token"),
            0,
            24,
            true,
            1,
            TimeSpan.FromMilliseconds(250));
        TileLayerSnapshot raster = Snapshot(
            "https://tiles.example/{z}/{x}/{y}",
            false) with { RuntimeId = 200 };
        LayerRenderSnapshot[] publicPlan =
        [
            new(
                LayerRenderKind.RasterTiles,
                0,
                raster.RuntimeId,
                true,
                1,
                TimeSpan.FromMilliseconds(300),
                0,
                24,
                0,
                256),
            new(
                LayerRenderKind.MapElements,
                1,
                0,
                true,
                1,
                TimeSpan.Zero,
                0,
                24,
                0,
                256),
        ];

        LayerSnapshotPublication publication = LayerSnapshotPublication.PrependHiddenAzure(
            azure,
            publicPlan,
            [raster]);

        Assert.AreEqual(3, publication.RenderPlan.Length);
        Assert.AreEqual(azure.RuntimeId, publication.RenderPlan[0].RuntimeId);
        Assert.AreEqual(-1, publication.RenderPlan[0].LayerIndex);
        Assert.AreEqual(raster.RuntimeId, publication.RenderPlan[1].RuntimeId);
        Assert.AreEqual(0, publication.RenderPlan[1].LayerIndex);
        Assert.AreEqual(1, publication.RenderPlan[2].LayerIndex);
        Assert.AreSequenceEqual(new long[] { azure.RuntimeId, raster.RuntimeId },
            publication.RasterLayers.Select(layer => layer.RuntimeId));
        Assert.AreEqual(publicPlan[0], publication.RenderPlan[1]);
    }

    [TestMethod]
    public void BlankPublicationAddsNoHiddenRasterState()
    {
        LayerRenderSnapshot[] publicPlan =
        [
            new(
                LayerRenderKind.MapElements,
                0,
                0,
                true,
                1,
                TimeSpan.Zero,
                0,
                24,
                0,
                256),
        ];
        TileLayerSnapshot[] publicRaster = [];

        LayerSnapshotPublication publication =
            LayerSnapshotPublication.PrependHiddenAzure(null, publicPlan, publicRaster);

        Assert.AreSame(publicPlan, publication.RenderPlan);
        Assert.AreSame(publicRaster, publication.RasterLayers);
        Assert.DoesNotContain(
            layer => layer.Acquisition.SourceKind == RasterSourceKind.Azure,
            publication.RasterLayers);
    }

    [TestMethod]
    public void SnapshotOwnsImmutableAcquisitionStateAfterUiLayerChanges()
    {
        string[] mutableSubdomains = ["a"];
        CustomRasterTileAcquisitionSession acquisition = new(
            "https://{subdomain}.example/{z}/{x}/{y}",
            TileLayerBounds.World,
            false,
            22,
            0,
            mutableSubdomains,
            256);
        object sourceKey = acquisition.SourceKey;

        mutableSubdomains[0] = "mutated";

        Assert.AreEqual(
            "https://a.example/2/1/1",
            acquisition.ExpandUrl(new TileId(2, 1, 1)));
        Assert.AreEqual(256, acquisition.TileSize);
        Assert.AreEqual(sourceKey, acquisition.SourceKey);
        Assert.DoesNotContain(
            "https://",
            acquisition.SourceKey.ToString()!,
            StringComparison.OrdinalIgnoreCase);
    }

    [TestMethod]
    [DataRow(null, "https://tiles.example.com/tile", "WinUIEx.Maps/1.0")]
    [DataRow("CustomClient/2.0", "https://tiles.example.com/tile", "CustomClient/2.0")]
    [DataRow("CustomClient/2.0", "https://external.example/tile", "WinUIEx.Maps/1.0")]
    public void CustomUserAgentIsRequestLocalAndRespectsOrigin(
        string? userAgent, string uri, string expected)
    {
        using Windows.Web.Http.HttpClient client = CustomTileHttp.CreateHttpClient();
        Dictionary<string, string> values = [];
        if (userAgent is not null)
        {
            values.Add("User-Agent", userAgent);
        }
        CustomRequestHeaders headers = new(values, "https://tiles.example.com/{z}/{x}/{y}");
        using Windows.Web.Http.HttpRequestMessage request = new(
            Windows.Web.Http.HttpMethod.Get, new Uri(uri));

        CustomTileHttp.ApplyRequestHeaders(request, "image/png", headers);

        Assert.AreEqual(0, client.DefaultRequestHeaders.Count);
        Assert.AreEqual(expected, request.Headers.UserAgent.ToString());
        Assert.AreEqual("image/png", request.Headers.Accept.ToString());
    }

    [TestMethod]
    public void CustomTileHttpClientReadsAndWritesTheResponseCache()
    {
        using HttpBaseProtocolFilter filter =
            CustomRasterTileAcquisitionSession.CreateHttpFilter();

        Assert.AreEqual(
            HttpCacheReadBehavior.Default,
            filter.CacheControl.ReadBehavior);
        Assert.AreEqual(
            HttpCacheWriteBehavior.Default,
            filter.CacheControl.WriteBehavior);
    }

    [TestMethod]
    public void CustomHeadersApplyOnlyToConfiguredOrigins()
    {
        CustomRequestHeaders headers = new(
            new Dictionary<string, string>
            {
                ["X-Custom-Header"] = "Bearer test",
            },
            "https://tiles.example.com/{z}/{x}/{y}.pbf",
            "https://styles.example.com/root.json");
        using Windows.Web.Http.HttpRequestMessage tileRequest =
            new(Windows.Web.Http.HttpMethod.Get, new Uri("https://tiles.example.com/1/0/0.pbf"));
        using Windows.Web.Http.HttpRequestMessage styleRequest =
            new(Windows.Web.Http.HttpMethod.Get, new Uri("https://styles.example.com/sprite.json"));
        using Windows.Web.Http.HttpRequestMessage externalRequest =
            new(Windows.Web.Http.HttpMethod.Get, new Uri("https://external.example/sprite.json"));

        headers.Apply(tileRequest);
        headers.Apply(styleRequest);
        headers.Apply(externalRequest);

        Assert.IsTrue(tileRequest.Headers.TryGetValue(
            "X-Custom-Header",
            out string tileValue));
        Assert.AreEqual("Bearer test", tileValue);
        Assert.IsTrue(styleRequest.Headers.TryGetValue(
            "X-Custom-Header",
            out string styleValue));
        Assert.AreEqual("Bearer test", styleValue);
        Assert.IsFalse(externalRequest.Headers.ContainsKey(
            "X-Custom-Header"));
        Assert.DoesNotContain("Bearer test", headers.Fingerprint);
    }

    [TestMethod]
    public void CustomHeadersAllowOnlyOneConfiguredSubdomainLabel()
    {
        CustomRequestHeaders headers = new(
            new Dictionary<string, string> { ["X-Test"] = "value" },
            "https://{subdomain}.tiles.example.com/{z}/{x}/{y}.pbf");
        using Windows.Web.Http.HttpRequestMessage allowed =
            new(Windows.Web.Http.HttpMethod.Get, new Uri(
                "https://a.tiles.example.com/1/0/0.pbf"));
        using Windows.Web.Http.HttpRequestMessage nested =
            new(Windows.Web.Http.HttpMethod.Get, new Uri(
                "https://a.b.tiles.example.com/1/0/0.pbf"));
        using Windows.Web.Http.HttpRequestMessage suffixOnly =
            new(Windows.Web.Http.HttpMethod.Get, new Uri(
                "https://tiles.example.com/1/0/0.pbf"));

        headers.Apply(allowed);
        headers.Apply(nested);
        headers.Apply(suffixOnly);

        Assert.IsTrue(allowed.Headers.ContainsKey("X-Test"));
        Assert.IsFalse(nested.Headers.ContainsKey("X-Test"));
        Assert.IsFalse(suffixOnly.Headers.ContainsKey("X-Test"));
    }

    [TestMethod]
    public async Task LocalStyleUriLoadsBoundedJsonWithoutAllowingFileTiles()
    {
        string path = Path.Combine(Path.GetTempPath(), $"map style {Guid.NewGuid():N}.json");
        string url = new Uri(path).AbsoluteUri;
        TileLayer.ValidateStyleUrl(url);
        Assert.Throws<ArgumentException>(() => TileLayer.ValidateTileUrl(url));
        Assert.Throws<ArgumentException>(() => TileLayer.ValidateStyleUrl(path));
        Assert.Throws<ArgumentException>(() => TileLayer.ValidateStyleUrl("file://server/share/style.json"));
        var headers = new CustomRequestHeaders(new Dictionary<string, string>(), url);
        try
        {
            await File.WriteAllTextAsync(path, """
                {"version":8,"layers":[{"id":"water","type":"fill","source-layer":"water","paint":{"fill-color":"#2277bb"}}]}
                """, Encoding.UTF8);
            var assets = await new CustomVectorStyleProvider(url, headers).GetAssetsAsync(default);
            Assert.IsNotNull(assets);
            using (var file = File.OpenWrite(path))
                file.SetLength(4 * 1024 * 1024 + 1);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                new CustomVectorStyleProvider(url, headers).GetAssetsAsync(default));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void RemoteStylesCannotReadFilesAndLocalStylesCannotSelectNetworkShares()
    {
        Assert.Throws<InvalidDataException>(() => CustomVectorStyleProvider.GetResourceUrls(
            """{"sprite":"file:///C:/icons"}"""u8.ToArray(), new Uri("https://example.com/style.json")));
        Assert.Throws<InvalidDataException>(() => CustomVectorStyleProvider.GetResourceUrls(
            """{"glyphs":"file:///C:/fonts/{range}.pbf"}"""u8.ToArray(), new Uri("https://example.com/style.json")));
        Assert.Throws<InvalidDataException>(() => CustomVectorStyleProvider.GetResourceUrls(
            """{"glyphs":"file://server/share/{range}.pbf"}"""u8.ToArray(), new Uri("file:///C:/style.json")));
    }

    [TestMethod]
    public void CustomVectorStyleResolvesRelativeSpriteAndGlyphUrls()
    {
        byte[] styleJson = Encoding.UTF8.GetBytes(
            """
            {
              "version": 8,
              "sprite": "../sprites/sprite",
              "glyphs": "../fonts/{fontstack}/{range}.pbf",
              "sources": {},
              "layers": []
            }
            """);

        CustomVectorStyleResourceUrls resources =
            CustomVectorStyleProvider.GetResourceUrls(
                styleJson,
                new Uri("https://example.com/resources/styles"));

        Assert.AreEqual(
            "https://example.com/resources/sprites/sprite",
            resources.SpriteBaseUri!.AbsoluteUri);
        Assert.AreEqual(
            "https://example.com/resources/fonts/{fontstack}/{range}.pbf",
            resources.GlyphTemplate);
    }

    [TestMethod]
    public void CustomVectorSpriteSuffixPreservesQueryAndFragment()
    {
        Uri result = CustomVectorStyleProvider.AppendPathSuffix(
            new Uri("https://example.com/sprite?version=2#metadata"),
            ".json");

        Assert.AreEqual(
            "https://example.com/sprite.json?version=2#metadata",
            result.AbsoluteUri);
    }

    [TestMethod]
    public void CustomVectorStyleAcceptsOneNonAzureVectorSource()
    {
        VectorStyle style = VectorStyle.ParseCustom(
            Encoding.UTF8.GetBytes(
                """
                {
                  "version": 8,
                  "sources": {
                    "esri": {
                      "type": "vector",
                      "url": "https://example.com/VectorTileServer"
                    }
                  },
                  "layers": [{
                    "id": "land",
                    "type": "fill",
                    "source": "esri",
                    "source-layer": "land",
                    "paint": {
                      "fill-color": "#ffffff"
                    }
                  }]
                }
                """));

        Assert.AreEqual(1, style.LayerCount);
    }

    [TestMethod]
    public void CustomVectorStyleRejectsMultipleVectorSources()
    {
        byte[] style = Encoding.UTF8.GetBytes(
            """
            {
              "version": 8,
              "sources": {
                "first": { "type": "vector" },
                "second": { "type": "vector" }
              },
              "layers": []
            }
            """);

        Assert.ThrowsExactly<InvalidDataException>(
            () => VectorStyle.ParseCustom(style));
    }

    [TestMethod]
    public void CustomVectorSourceIdentityIncludesStyleAndHeaders()
    {
        CustomVectorTileAcquisitionSession first = CreateVectorAcquisition(
            "https://styles.example/default.json",
            new Dictionary<string, string>());
        CustomVectorTileAcquisitionSession changedStyle = CreateVectorAcquisition(
            "https://styles.example/night.json",
            new Dictionary<string, string>());
        CustomVectorTileAcquisitionSession changedHeader = CreateVectorAcquisition(
            "https://styles.example/default.json",
            new Dictionary<string, string> { ["X-Test"] = "value" });

        Assert.AreEqual(LayerRenderKind.VectorPoints, first.RenderKind);
        Assert.AreNotEqual(first.SourceKey, changedStyle.SourceKey);
        Assert.AreNotEqual(first.SourceKey, changedHeader.SourceKey);
        Assert.AreEqual(first.VectorDataKey, changedStyle.VectorDataKey);
        Assert.AreNotEqual(first.VectorDataKey, changedHeader.VectorDataKey);
        Assert.DoesNotContain(
            "https://",
            first.SourceKey.ToString()!,
            StringComparison.OrdinalIgnoreCase);
    }

    [TestMethod]
    public void AzureVectorStylesDoNotShareDecodedTiles()
    {
        var light = new AzureTileAcquisitionSession(MapStyle.GrayscaleLight, "test", "en");
        var dark = new AzureTileAcquisitionSession(MapStyle.GrayscaleDark, "test", "en");
        Assert.AreNotEqual(light.SourceKey, dark.SourceKey);
        Assert.IsNull(light.VectorDataKey);
        Assert.IsNull(dark.VectorDataKey);
    }

    [TestMethod]
    public async Task EncodedTileReadRejectsDeclaredOversizeContent()
    {
        using HttpBufferContent content = new(new byte[17].AsBuffer());

        await Assert.ThrowsExactlyAsync<InvalidDataException>(
            () => WinRtHttpContentReader.ReadBoundedAsync(
                content,
                16,
                CancellationToken.None));
    }

    [TestMethod]
    public async Task EncodedTileReadAcceptsContentAtLimit()
    {
        byte[] expected = Enumerable.Range(0, 16).Select(value => (byte)value).ToArray();
        using HttpBufferContent content = new(expected.AsBuffer());

        PooledByteBuffer actual = await WinRtHttpContentReader.ReadBoundedAsync(
            content,
            expected.Length,
            CancellationToken.None);

        using (actual)
        {
            Assert.AreEqual(expected.Length, actual.Length);
            Assert.AreSequenceEqual(expected, actual.Memory.ToArray());
        }
        Assert.ThrowsExactly<ObjectDisposedException>(
            () => actual.CreateReadStream());
    }

    [TestMethod]
    public async Task EncodedTileReadRejectsUndeclaredOversizeContent()
    {
        using MemoryStream stream = new(new byte[17]);
        using HttpStreamContent content = new(stream.AsInputStream());

        await Assert.ThrowsExactlyAsync<InvalidDataException>(
            () => WinRtHttpContentReader.ReadBoundedAsync(
                content,
                16,
                CancellationToken.None));
    }

    private static TileLayerSnapshot Snapshot(
        string template,
        bool isTms,
        string[]? subdomains = null,
        int tileSize = 256) =>
        new(
            1,
            0,
            new CustomRasterTileAcquisitionSession(
                template,
                TileLayerBounds.World,
                isTms,
                22,
                0,
                subdomains ?? [],
                tileSize),
            0,
            24,
            true,
            1,
            TimeSpan.FromMilliseconds(300));

    private static CustomRasterTileAcquisitionSession CustomAcquisition(
        TileLayerSnapshot snapshot) =>
        Assert.IsInstanceOfType<CustomRasterTileAcquisitionSession>(snapshot.Acquisition);

    private static CustomVectorTileAcquisitionSession CreateVectorAcquisition(
        string styleUrl,
        IReadOnlyDictionary<string, string> requestHeaders) =>
        new(
            "https://tiles.example/{z}/{x}/{y}.pbf",
            styleUrl,
            TileLayerBounds.World,
            false,
            22,
            0,
            [],
            512,
            requestHeaders);

    private static void AssertDependencyProperty(FieldInfo? field)
    {
        Assert.IsNotNull(field);
        Assert.IsTrue(field.IsStatic);
        Assert.AreEqual(typeof(DependencyProperty), field.FieldType);
        Assert.IsTrue(field.IsInitOnly);
    }
}
