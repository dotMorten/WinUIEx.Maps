using System.Collections.Immutable;
using System.Numerics;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using WinUIEx.Maps.Rendering;

namespace WinUIEx.Maps.Tests;

[TestClass]
public sealed class VectorTileDecoderTests
{
    [TestMethod]
    public void DecoderPreservesSourceLayerTagsAndAllSupportedValueTypes()
    {
        string[] keys = ["name", "float", "double", "int", "uint", "sint", "bool"];
        byte[][] values =
        [
            StringValue("station"),
            FloatValue(1.25f),
            DoubleValue(2.5),
            IntValue(-5),
            UIntValue(6),
            SIntValue(-7),
            BoolValue(true),
        ];
        uint[] tags = Enumerable.Range(0, keys.Length)
            .SelectMany(index => new[] { (uint)index, (uint)index })
            .ToArray();
        byte[] tile = Tile(
            Layer(
                "transit",
                4096,
                keys,
                values,
                Feature(tags, 1, MoveTo((1024, 2048), (2048, 1024)))),
            Layer(
                "roads",
                4096,
                [],
                [],
                Feature(
                    [],
                    2,
                    LineGeometry((1024, 1024), (2048, 1024)))));

        VectorTileFeatureCollection decoded = VectorTileDecoder.Decode(tile);
        VectorTileFeature feature = Assert.ContainsSingle(
            decoded.Features.Where(item => item.Points.Length != 0));
        VectorTileFeature line = Assert.ContainsSingle(
            decoded.Features.Where(item => item.Lines.Length != 0));

        Assert.AreEqual("transit", feature.SourceLayer);
        Assert.AreEqual(VectorTileGeometryType.MultiPoint, feature.GeometryType);
        Assert.AreSequenceEqual(
            new[] { new VectorTilePoint(0.25, 0.5), new VectorTilePoint(0.5, 0.25) },
            feature.Points);
        AssertProperty(feature, "name", VectorTileValueKind.String, "station");
        AssertProperty(feature, "float", VectorTileValueKind.Float, 1.25);
        AssertProperty(feature, "double", VectorTileValueKind.Double, 2.5);
        AssertProperty(feature, "int", VectorTileValueKind.Int, -5L);
        AssertProperty(feature, "uint", VectorTileValueKind.UInt, 6UL);
        AssertProperty(feature, "sint", VectorTileValueKind.SInt, -7L);
        AssertProperty(feature, "bool", VectorTileValueKind.Bool, true);
        Assert.AreEqual(VectorTileGeometryType.LineString, line.GeometryType);
        Assert.AreSequenceEqual(
            new[] {
                new VectorTilePoint(0.25, 0.25),
                new VectorTilePoint(0.5, 0.25),
            },
            Assert.ContainsSingle(line.Lines).Points);
        Assert.AreEqual(1, decoded.LineCount);
        Assert.AreEqual(2, decoded.LinePointCount);
    }

    [TestMethod]
    public void DecoderPreservesMultipleLineStrings()
    {
        byte[] tile = Tile(Layer(
            "roads",
            4096,
            [],
            [],
            Feature(
                [],
                2,
                MultiLineGeometry(
                    [(100, 200), (300, 400)],
                    [(500, 600), (700, 800), (900, 1000)]))));

        VectorTileFeature feature = Assert.ContainsSingle(
            VectorTileDecoder.Decode(tile).Features);

        Assert.AreEqual(VectorTileGeometryType.MultiLineString, feature.GeometryType);
        Assert.HasCount(2, feature.Lines);
        Assert.AreSequenceEqual(
            new[] { new VectorTilePoint(100d / 4096, 200d / 4096),
             new VectorTilePoint(300d / 4096, 400d / 4096) },
            feature.Lines[0].Points);
        Assert.AreSequenceEqual(
            new[] { new VectorTilePoint(500d / 4096, 600d / 4096),
             new VectorTilePoint(700d / 4096, 800d / 4096),
             new VectorTilePoint(900d / 4096, 1000d / 4096) },
            feature.Lines[1].Points);
    }

    [TestMethod]
    public void DecoderTessellatesPolygonWithHole()
    {
        byte[] tile = Tile(Layer(
            "land",
            100,
            [],
            [],
            Feature(
                [],
                3,
                PolygonGeometry(
                    [(0, 0), (100, 0), (100, 100), (0, 100)],
                    [(25, 25), (25, 75), (75, 75), (75, 25)]))));

        VectorTileFeatureCollection decoded = VectorTileDecoder.Decode(tile);
        VectorTileFeature feature = Assert.ContainsSingle(decoded.Features);
        VectorTilePolygon polygon = Assert.ContainsSingle(feature.Polygons);

        Assert.AreEqual(VectorTileGeometryType.Polygon, feature.GeometryType);
        Assert.HasCount(2, polygon.Rings);
        Assert.IsGreaterThan(0, polygon.FillTriangles.Length);
        Assert.AreEqual(0.75, TriangleArea(polygon.FillTriangles), 0.000001);
        Assert.AreEqual(1, decoded.PolygonCount);
        Assert.AreEqual(polygon.FillTriangles.Length / 3, decoded.PolygonTriangleCount);
    }

    [TestMethod]
    public void FootprintTriangulationPreservesConvexAndConcaveAreas()
    {
        // The second footprint's a-c diagonal is outside its interior.
        byte[] tile = Tile(Layer("land", 100, [], [], Feature([], 3, PolygonGeometry(
            [(0, 0), (40, 0), (40, 40), (0, 40)],
            [(50, 0), (60, 30), (90, 40), (50, 40)]))));
        var decoded = VectorTileDecoder.Decode(tile);
        var polygons = Assert.ContainsSingle(decoded.Features).Polygons;
        Assert.HasCount(2, polygons);
        Assert.AreEqual(0.16, TriangleArea(polygons[0].FillTriangles), 0.000001);
        Assert.AreEqual(0.04, TriangleArea(polygons[1].FillTriangles), 0.000001);
        Assert.AreEqual(4, decoded.PolygonTriangleCount);
    }

    [TestMethod]
    public void DecoderPreservesMultiplePolygons()
    {
        byte[] tile = Tile(Layer(
            "land",
            100,
            [],
            [],
            Feature(
                [],
                3,
                PolygonGeometry(
                    [(0, 0), (20, 0), (20, 20), (0, 20)],
                    [(50, 50), (80, 50), (80, 80), (50, 80)]))));

        VectorTileFeature feature = Assert.ContainsSingle(
            VectorTileDecoder.Decode(tile).Features);

        Assert.AreEqual(VectorTileGeometryType.MultiPolygon, feature.GeometryType);
        Assert.HasCount(2, feature.Polygons);
    }

    [TestMethod]
    public void DecoderGroupsRingsByRelativeWindingPerFeatureAndSkipsCollapsedHoles()
    {
        byte[] tile = Tile(Layer("land", 100, [], [],
            Feature([], 3, PolygonGeometry(
                [(0, 0), (0, 60), (60, 60), (60, 0)],
                [(10, 10), (30, 10), (30, 30), (10, 30)],
                [(70, 70), (70, 90), (90, 90), (90, 70)])),
            Feature([], 3, PolygonGeometry(
                [(0, 0), (100, 0), (100, 100), (0, 100)],
                [(10, 10), (20, 10), (30, 10)],
                [(25, 25), (25, 75), (75, 75), (75, 25)]))));

        var features = VectorTileDecoder.Decode(tile).Features;
        Assert.HasCount(2, features);
        Assert.HasCount(2, features[0].Polygons);
        Assert.AreEqual(0.32, TriangleArea(features[0].Polygons[0].FillTriangles), 0.000001);
        Assert.AreEqual(0.04, TriangleArea(features[0].Polygons[1].FillTriangles), 0.000001);
        var polygon = Assert.ContainsSingle(features[1].Polygons);
        Assert.HasCount(2, polygon.Rings);
        Assert.AreEqual(0.75, TriangleArea(polygon.FillTriangles), 0.000001);
    }

    [TestMethod]
    public void DecoderSkipsUnclosedPolygonRing()
    {
        byte[] tile = Tile(Layer(
            "land",
            100,
            [],
            [],
            Feature(
                [],
                3,
                MultiLineGeometry(
                    [(0, 0), (100, 0), (100, 100), (0, 100)]))));

        Assert.IsEmpty(VectorTileDecoder.Decode(tile).Features);
    }

    [TestMethod]
    public async Task TileLocalTessellationPreservesIndependentOutputsAcrossFeaturesAndWorkers()
    {
        uint[][] geometries =
        [
            PolygonGeometry(
                [(0, 0), (100, 0), (100, 100), (0, 100)],
                [(25, 25), (25, 75), (75, 75), (75, 25)]),
            PolygonGeometry([(0, 0), (100, 0), (50, 50), (100, 100), (0, 100)]),
            PolygonGeometry([(100, 0), (0, 80), (80, 80), (0, 0)]),
            PolygonGeometry(
                [(0, 0), (20, 0), (20, 20), (0, 20)],
                [(50, 50), (80, 50), (80, 80), (50, 80)]),
        ];
        byte[][] encoded = geometries.Select(geometry => Feature([], 3, geometry)).ToArray();
        VectorTileFeature[] reference = encoded.Select(feature =>
            VectorTileDecoder.Decode(Tile(Layer("land", 100, [], [], feature))).Features[0]).ToArray();
        byte[] tile = Tile(
            Layer("first", 100, [], [], encoded),
            Layer("second", 100, [], [], encoded));

        VectorTileFeatureCollection[] results = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ => Task.Run(() => VectorTileDecoder.Decode(tile))));
        foreach (VectorTileFeatureCollection result in results)
        {
            Assert.HasCount(reference.Length * 2, result.Features);
            for (int index = 0; index < result.Features.Length; index++)
            {
                VectorTileFeature expected = reference[index % reference.Length];
                VectorTileFeature actual = result.Features[index];
                Assert.HasCount(expected.Polygons.Length, actual.Polygons);
                for (int polygon = 0; polygon < expected.Polygons.Length; polygon++)
                {
                    Assert.AreSequenceEqual(expected.Polygons[polygon].FillTriangles,
                        actual.Polygons[polygon].FillTriangles);
                    Assert.HasCount(expected.Polygons[polygon].Rings.Length, actual.Polygons[polygon].Rings);
                    for (int ring = 0; ring < expected.Polygons[polygon].Rings.Length; ring++)
                        Assert.AreSequenceEqual(expected.Polygons[polygon].Rings[ring].Points,
                            actual.Polygons[polygon].Rings[ring].Points);
                }
            }
        }
    }

    [TestMethod]
    public void DecoderPreservesCounterclockwiseExteriorVertexOrder()
    {
        byte[] tile = Tile(Layer(
            "land",
            100,
            [],
            [],
            Feature(
                [],
                3,
                PolygonGeometry(
                    [(25, 25), (25, 75), (75, 75), (75, 25)]))));

        var feature = Assert.ContainsSingle(VectorTileDecoder.Decode(tile).Features);
        var ring = Assert.ContainsSingle(Assert.ContainsSingle(feature.Polygons).Rings);
        Assert.AreSequenceEqual(new VectorTilePoint[]
        {
            new(0.25, 0.25), new(0.25, 0.75), new(0.75, 0.75), new(0.75, 0.25)
        }, ring.Points);
    }

    [TestMethod]
    public void DecoderSkipsCollapsedPolygonWithoutLosingOtherFeatures()
    {
        byte[] tile = Tile(Layer(
            "land",
            100,
            [],
            [],
            Feature(
                [],
                3,
                PolygonGeometry(
                    [(0, 0), (25, 0), (50, 0)])),
            Feature([], 1, MoveTo((25, 75)))));

        var feature = Assert.ContainsSingle(VectorTileDecoder.Decode(tile).Features);
        Assert.AreEqual(new VectorTilePoint(0.25, 0.75), Assert.ContainsSingle(feature.Points));
    }

    [TestMethod]
    public void DecoderUsesLayerMetadataEvenWhenItFollowsFeatures()
    {
        byte[] feature = Feature([], 1, MoveTo((256, 768)));
        List<byte> layer = [];
        WriteMessage(layer, 2, feature);
        WriteString(layer, 1, "poi");
        WriteVarintField(layer, 5, 1024);

        VectorTileFeature decoded = Assert.ContainsSingle(
            VectorTileDecoder.Decode(Tile(layer.ToArray())).Features);

        Assert.AreEqual("poi", decoded.SourceLayer);
        Assert.AreEqual(new VectorTilePoint(0.25, 0.75), decoded.Points[0]);
    }

    [TestMethod]
    public void DecoderSkipsOutOfRangePropertyTags()
    {
        byte[] tile = Tile(Layer(
            "poi",
            4096,
            ["name"],
            [StringValue("value")],
            Feature([1, 0], 1, MoveTo((1, 1)))));

        Assert.IsEmpty(VectorTileDecoder.Decode(tile).Features);
    }

    [TestMethod]
    public void DecoderDoesNotRecoverFromPropertyBudgetViolations()
    {
        byte[] tile = Tile(Layer("poi", 4096, ["key"], [StringValue("value")],
            Feature(new uint[2050], 1, MoveTo((1, 1))), Feature([], 1, MoveTo((2, 2)))));
        Assert.ThrowsExactly<InvalidDataException>(() => VectorTileDecoder.Decode(tile));
    }

    [TestMethod]
    public void DecoderRejectsTruncatedPayload()
    {
        Assert.ThrowsExactly<InvalidDataException>(
            () => VectorTileDecoder.Decode([0x1a, 0x05, 0x0a]));
    }

    [TestMethod]
    public void DecoderObservesCancellation()
    {
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();

        Assert.ThrowsExactly<OperationCanceledException>(
            () => VectorTileDecoder.Decode(
                Tile(Layer(
                    "poi",
                    4096,
                    [],
                    [],
                    Feature([], 1, MoveTo((1, 1))))),
                cancellation.Token));
    }

    [TestMethod]
    public void SymbolsAreProjectedWithDisplayDimensionsAndOffset()
    {
        VisibleTile tile = new(
            new TileId(2, 1, 1),
            1,
            100,
            50,
            256);
        VectorTileSymbol symbol = new(
            3,
            0.5,
            0.25,
            -10,
            20,
            10,
            3,
            -2);

        VectorSymbolPlacement placement = Assert.ContainsSingle(
            MapRenderer.ProjectVectorSymbols(
                new[] { symbol },
                tile,
                640,
                480,
                0,
                0));

        Assert.AreEqual(
            new VectorSymbolPlacement(3, -10, 221, 107, 20, 10),
            placement);
    }

    [TestMethod]
    public void ProjectedSymbolsCullOutsideViewport()
    {
        VisibleTile tile = new(
            new TileId(2, 1, 1),
            1,
            1000,
            1000,
            256);

        Assert.IsEmpty(MapRenderer.ProjectVectorSymbols(
            new[] { new VectorTileSymbol(0, 0.5, 0.5, -1, 16, 16, 0, 0) },
            tile,
            640,
            480,
            0,
            0));
    }

    [TestMethod]
    [DataRow(0d)]
    [DataRow(60d)]
    public void CachedLineSymbolGroupsReuseProjectionScratch(double pitch)
    {
        VectorTilePoint[] path = [new(0.1, 0.5), new(0.9, 0.5)];
        VectorTileSymbol first = new(3, 0, 0, -1, 20, 10, 0, 0,
            VectorSymbolKind.Text, default, 7, path, 100);
        VectorTileSymbol[] symbols =
        [
            first with { OffsetX = -10 },
            first with { LabelId = 8, Layout = first.Layout with { StyleLayerOrder = 4 } },
            first with { OffsetX = 10 },
        ];
        MapRenderer.VectorSymbolProjectionData data = new(symbols);
        Assert.AreSame(symbols, data.Symbols);
        Assert.HasCount(2, data.LineGroups);
        Assert.AreSequenceEqual(new[] { 0, 2 }, data.LineGroups[0]);
        Assert.AreSequenceEqual(new[] { 1 }, data.LineGroups[1]);

        VisibleTile tile = new(new TileId(2, 1, 1), 1, 100, 50, 256);
        MapRenderer.VectorSymbolProjectionWorkspace workspace = new();
        List<VectorSymbolPlacement> placements = [];
        VectorSymbolPlacement[] expected =
            MapRenderer.ProjectVectorSymbols(symbols, tile, 640, 480, 0, pitch);
        Assert.IsNotEmpty(expected);
        for (int index = 0; index < 20; index++)
        {
            placements.Clear();
            MapRenderer.ProjectVectorSymbols(data, tile, 640, 480, 0, pitch, placements, workspace);
        }
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < 100; index++)
        {
            placements.Clear();
            MapRenderer.ProjectVectorSymbols(data, tile, 640, 480, 0, pitch, placements, workspace);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.AreSequenceEqual(expected, placements);
        Assert.IsLessThan(1024L, allocated, "Warmed projection must not rebuild per-group symbol or placement lists.");
        workspace.ReleaseRetainedMemory();
        Assert.AreEqual(0, workspace.Candidate.Capacity);
        Assert.IsEmpty(workspace.VisiblePointGroups);
    }

    [TestMethod]
    public void LineSymbolsRepeatAlongPathAndRemainUpright()
    {
        VisibleTile tile = new(
            new TileId(2, 1, 1),
            1,
            100,
            50,
            256);
        VectorTilePoint[] forward =
        [
            new VectorTilePoint(0.1, 0.5),
            new VectorTilePoint(0.9, 0.5),
        ];
        VectorSymbolPlacement[] repeated = MapRenderer.ProjectVectorSymbols(
            new VectorTileSymbol[] { new VectorTileSymbol(
                3,
                0,
                0,
                -1,
                20,
                10,
                0,
                0,
                VectorSymbolKind.Text,
                default,
                7,
                forward,
                100) },
            tile,
            640,
            480,
            0,
            0);
        VectorSymbolPlacement reversed = Assert.ContainsSingle(
            MapRenderer.ProjectVectorSymbols(
                new VectorTileSymbol[] { new VectorTileSymbol(
                    3,
                    0,
                    0,
                    -1,
                    20,
                    10,
                    0,
                    0,
                    VectorSymbolKind.Text,
                    default,
                    8,
                    forward.Reverse().ToArray(),
                    500) },
                tile,
                640,
                480,
                0,
                0));

        Assert.HasCount(2, repeated);
        Assert.AreEqual(0, repeated[0].PlacementIndex);
        Assert.AreEqual(1, repeated[1].PlacementIndex);
        Assert.AreEqual(0, repeated[0].Rotation, 0.000001);
        Assert.AreEqual(0, reversed.Rotation, 0.000001);
    }

    [TestMethod]
    public void CombinedLineIconAndTextShareEveryPlacementCenter()
    {
        VisibleTile tile = new(
            new TileId(2, 1, 1),
            1,
            100,
            50,
            256);
        VectorTilePoint[] path =
        [
            new VectorTilePoint(0.1, 0.5),
            new VectorTilePoint(0.9, 0.5),
        ];
        VectorSymbolPlacement[] placements = MapRenderer.ProjectVectorSymbols(
            new[] {
                new VectorTileSymbol(
                    3, 0, 0, -1, 100, 20, 0, 0,
                    LinePoints: path,
                    LineSpacing: 100,
                    SymbolGroupId: 42),
                new VectorTileSymbol(
                    3, 0, 0, -2, 8, 10, -4, 0,
                    VectorSymbolKind.Text,
                    LabelId: 7,
                    LinePoints: path,
                    LineSpacing: 100,
                    SymbolGroupId: 42),
                new VectorTileSymbol(
                    3, 0, 0, -3, 8, 10, 4, 0,
                    VectorSymbolKind.Text,
                    LabelId: 7,
                    LinePoints: path,
                    LineSpacing: 100,
                    SymbolGroupId: 42),
            },
            tile,
            640,
            480,
            0,
            0);

        Assert.HasCount(3, placements);
        Assert.IsTrue(placements.All(placement =>
            placement.PlacementIndex == placements[0].PlacementIndex));
        Assert.AreEqual(
            placements[0].Left + (placements[0].Width / 2),
            (placements[1].Left + (placements[1].Width / 2) +
             placements[2].Left + (placements[2].Width / 2)) / 2,
            0.000001);
    }

    [TestMethod]
    public void ViewportAlignedLineSymbolStaysRigidAtPathCenter()
    {
        VisibleTile tile = new(
            new TileId(2, 1, 1),
            1,
            100,
            50,
            256);
        VectorTilePoint[] path =
        [
            new VectorTilePoint(0.5, 0.1),
            new VectorTilePoint(0.5, 0.9),
        ];
        VectorSymbolPlacement[] placements = MapRenderer.ProjectVectorSymbols(
            new[] {
                new VectorTileSymbol(
                    3, 0, 0, -1, 40, 20, 0, 0,
                    LinePoints: path,
                    LineSpacing: 500,
                    SymbolGroupId: 42,
                    ViewportAligned: true),
                new VectorTileSymbol(
                    3, 0, 0, -2, 8, 10, -4, 0,
                    VectorSymbolKind.Text,
                    LabelId: 7,
                    LinePoints: path,
                    LineSpacing: 500,
                    SymbolGroupId: 42,
                    ViewportAligned: true),
                new VectorTileSymbol(
                    3, 0, 0, -3, 8, 10, 4, 0,
                    VectorSymbolKind.Text,
                    LabelId: 7,
                    LinePoints: path,
                    LineSpacing: 500,
                    SymbolGroupId: 42,
                    ViewportAligned: true),
            },
            tile,
            640,
            480,
            0,
            0);

        Assert.HasCount(3, placements);
        Assert.IsTrue(placements.All(placement =>
            placement.Rotation == 0));
        double iconCenterX = placements[0].Left +
            (placements[0].Width / 2);
        Assert.AreEqual(
            iconCenterX - 4,
            placements[1].Left + (placements[1].Width / 2),
            0.000001);
        Assert.AreEqual(
            iconCenterX + 4,
            placements[2].Left + (placements[2].Width / 2),
            0.000001);
    }

    [TestMethod]
    public void ContinuousLinePatternsPlaceTouchingSpriteInstances()
    {
        VisibleTile tile = new(
            new TileId(2, 1, 1),
            1,
            100,
            50,
            256);
        VectorSymbolPlacement[] placements = MapRenderer.ProjectVectorSymbols(
            new[] { new VectorTileSymbol(
                3,
                0,
                0,
                -1,
                20,
                8,
                0,
                0,
                LinePoints:
                [
                    new VectorTilePoint(0.1, 0.5),
                    new VectorTilePoint(0.9, 0.5),
                ],
                LineSpacing: 20,
                ContinuousLinePlacement: true) },
            tile,
            640,
            480,
            0,
            0);
        VectorSymbolPlacement reversed = MapRenderer.ProjectVectorSymbols(
            new[] { new VectorTileSymbol(
                3,
                0,
                0,
                -1,
                20,
                8,
                0,
                0,
                LinePoints:
                [
                    new VectorTilePoint(0.9, 0.5),
                    new VectorTilePoint(0.1, 0.5),
                ],
                LineSpacing: 20,
                ContinuousLinePlacement: true) },
            tile,
            640,
            480,
            0,
            0)[0];

        Assert.HasCount(10, placements);
        Assert.IsTrue(placements.All(placement =>
            placement.IsContinuousLinePlacement));
        for (int index = 1; index < placements.Length; index++)
        {
            Assert.AreEqual(
                placements[index - 1].Left + placements[index - 1].Width,
                placements[index].Left,
                0.000001);
        }
        Assert.AreEqual(Math.PI, Math.Abs(reversed.Rotation), 0.000001);
    }

    [TestMethod]
    public void LineSymbolsFollowGentleCurvesButRejectDistortedBends()
    {
        VisibleTile tile = new(
            new TileId(2, 1, 1),
            1,
            100,
            50,
            256);
        VectorTileSymbol[] gentleSymbols = CreateLineGlyphs(
            [
                new VectorTilePoint(0.1, 0.55),
                new VectorTilePoint(0.3, 0.5),
                new VectorTilePoint(0.5, 0.48),
                new VectorTilePoint(0.7, 0.5),
                new VectorTilePoint(0.9, 0.55),
            ]);
        VectorTileSymbol[] sharpSymbols = CreateLineGlyphs(
            [
                new VectorTilePoint(0.1, 0.2),
                new VectorTilePoint(0.5, 0.2),
                new VectorTilePoint(0.5, 0.8),
            ]);

        VectorSymbolPlacement[] gentle = MapRenderer.ProjectVectorSymbols(
            gentleSymbols,
            tile,
            640,
            480,
            0,
            0);
        VectorSymbolPlacement[] sharp = MapRenderer.ProjectVectorSymbols(
            sharpSymbols,
            tile,
            640,
            480,
            0,
            0);

        Assert.HasCount(4, gentle);
        Assert.IsTrue(gentle.Any(
            placement => Math.Abs(placement.Rotation) > 0.01));
        Assert.IsEmpty(sharp);
    }

    [TestMethod]
    public void LineTextHonorsKeepUprightAndMaximumAngle()
    {
        VisibleTile tile = new(
            new TileId(2, 1, 1),
            1,
            100,
            50,
            256);
        VectorTilePoint[] reversedPath =
        [
            new VectorTilePoint(0.9, 0.5),
            new VectorTilePoint(0.1, 0.5),
        ];
        VectorSymbolPlacement reversed = Assert.ContainsSingle(
            MapRenderer.ProjectVectorSymbols(
                new[] { new VectorTileSymbol(
                    3,
                    0,
                    0,
                    -1,
                    20,
                    10,
                    0,
                    0,
                    VectorSymbolKind.Text,
                    LinePoints: reversedPath,
                    LineSpacing: 500,
                    KeepUpright: false) },
                tile,
                640,
                480,
                0,
                0));
        VectorTilePoint[] sharpPath =
        [
            new VectorTilePoint(0.1, 0.2),
            new VectorTilePoint(0.5, 0.2),
            new VectorTilePoint(0.5, 0.8),
        ];
        VectorTileSymbol[] permissive = CreateLineGlyphs(sharpPath)
            .Select(symbol => symbol with
            {
                Layout = symbol.Layout with { MaximumAngle = Math.PI },
            })
            .ToArray();

        Assert.AreEqual(Math.PI, Math.Abs(reversed.Rotation), 0.000001);
        Assert.IsNotEmpty(MapRenderer.ProjectVectorSymbols(
            permissive,
            tile,
            640,
            480,
            0,
            0));
    }

    [TestMethod]
    public void SymbolsCrossTileEdgesWithViewportWideCollisionHandling()
    {
        VisibleTile tile = new(
            new TileId(2, 1, 1),
            1,
            100,
            50,
            256);
        VectorTileSymbol crossing = new(
            3,
            0.01,
            0.5,
            -1,
            20,
            10,
            0,
            0);

        Assert.ContainsSingle(MapRenderer.ProjectVectorSymbols(
            new[] { crossing },
            tile,
            640,
            480,
            0,
            0));
        Assert.ContainsSingle(MapRenderer.ProjectVectorSymbols(
            new[] { crossing with { Layout = crossing.Layout with { AvoidEdges = true } } },
            tile,
            640,
            480,
            0,
            0));
    }

    [TestMethod]
    [DataRow(false, 128d, 0d, 0d)]
    [DataRow(false, 256d, 45d, 0d)]
    [DataRow(false, 512d, 90d, 40d)]
    [DataRow(true, 128d, 0d, 0d)]
    [DataRow(true, 256d, 45d, 0d)]
    [DataRow(true, 512d, 90d, 40d)]
    public void CompleteLabelsCrossTileEdgesAtDifferentScalesAndRotations(
        bool linePlacement, double tileSize, double heading, double pitch)
    {
        VisibleTile tile = new(
            new TileId(2, 1, 1), 1,
            640 - tileSize / 2, 480 - tileSize / 2, tileSize);
        VectorTilePoint[]? path = linePlacement
            ? [new(0.02, 0.05), new(0.02, 0.95)]
            : null;
        VectorTileSymbol[] glyphs = Enumerable.Range(0, 7)
            .Select(index => new VectorTileSymbol(
                3, 0.02, 0.5, -index - 1, 12, 20,
                (index - 3) * 12, 0,
                Kind: VectorSymbolKind.Text,
                LabelId: 1,
                LinePoints: path,
                LineSpacing: 1000,
                SymbolGroupId: 1,
                ViewportAligned: true,
                AvoidEdges: true))
            .ToArray();

        VectorSymbolPlacement[] projected = MapRenderer.ProjectVectorSymbols(
            glyphs, tile, 1280, 960, heading, pitch);

        Assert.AreEqual(glyphs.Length, projected.Length);
        CollectionAssert.AreEqual(
            glyphs.Select(glyph => glyph.TextureId).ToArray(),
            projected.Select(glyph => glyph.TextureId).ToArray());
    }

    [TestMethod]
    public void TileEdgeLabelsStillCollideAcrossNeighboringTiles()
    {
        VisibleTile left = new(new TileId(2, 1, 1), 1, 100, 100, 256);
        VisibleTile right = new(new TileId(2, 2, 1), 2, 356, 100, 256);
        VectorTileSymbol[] CreateGlyphs(double x) =>
            Enumerable.Range(0, 7)
                .Select(index => new VectorTileSymbol(
                    3, x, 0.5, -index - 1, 12, 20, (index - 3) * 12, 0,
                    Kind: VectorSymbolKind.Text,
                    LabelId: 1,
                    SymbolGroupId: 1,
                    AvoidEdges: true))
                .ToArray();
        VectorSymbolPlacement[] leftLabel = MapRenderer.ProjectVectorSymbols(
            CreateGlyphs(0.98), left, 800, 600, 0, 0);
        VectorSymbolPlacement[] rightLabel = MapRenderer.ProjectVectorSymbols(
            CreateGlyphs(0.02), right, 800, 600, 0, 0);
        long nextGroup = 0;
        MapRenderer.AssignSymbolCollisionGroups(leftLabel, ref nextGroup);
        MapRenderer.AssignSymbolCollisionGroups(rightLabel, ref nextGroup);

        MapRenderer.LabelCollisionResult result = MapRenderer.ResolveLabelCollisions(
            leftLabel.Concat(rightLabel).ToArray());

        Assert.AreEqual(7, leftLabel.Length);
        Assert.AreEqual(7, rightLabel.Length);
        Assert.AreEqual(1, result.SuppressedLabelCount);
        Assert.AreEqual(7, result.SuppressedGlyphCount);
    }

    [TestMethod]
    public void CollisionUsesPerSymbolPadding()
    {
        MapRenderer.LabelCollisionResult withoutPadding =
            MapRenderer.ResolveLabelCollisions(
            new VectorSymbolPlacement[] {
                new(
                    2, -1, 0, 0, 10, 10,
                    CollisionGroup: 1,
                    CollisionPadding: 0),
                new(
                    2, -2, 12, 0, 10, 10,
                    CollisionGroup: 2,
                    CollisionPadding: 0),
            });
        MapRenderer.LabelCollisionResult withPadding =
            MapRenderer.ResolveLabelCollisions(
            new VectorSymbolPlacement[] {
                new(
                    2, -1, 0, 0, 10, 10,
                    CollisionGroup: 1,
                    CollisionPadding: 2),
                new(
                    2, -2, 12, 0, 10, 10,
                    CollisionGroup: 2,
                    CollisionPadding: 2),
            });

        Assert.AreEqual(0, withoutPadding.SuppressedLabelCount);
        Assert.AreEqual(1, withPadding.SuppressedLabelCount);
    }

    [TestMethod]
    public void FillTranslationHonorsMapAndViewportAnchors()
    {
        VisibleTile tile = new(
            new TileId(2, 1, 1),
            1,
            100,
            50,
            256);
        VectorTilePoint[] triangle =
        [
            new VectorTilePoint(0.5, 0.5),
            new VectorTilePoint(0.6, 0.5),
            new VectorTilePoint(0.5, 0.6),
        ];
        MapScreenPoint original = MapRenderer.ProjectVectorPolygonTriangles(
            triangle,
            tile,
            640,
            480,
            90,
            0)[0];
        MapScreenPoint mapTranslated =
            MapRenderer.ProjectVectorPolygonTriangles(
                triangle,
                tile,
                640,
                480,
                90,
                0,
                new VectorFillStyle(
                    Vector4.One,
                    TranslateX: 10,
                    TranslateAnchor: VectorTranslateAnchor.Map))[0];
        MapScreenPoint viewportTranslated =
            MapRenderer.ProjectVectorPolygonTriangles(
                triangle,
                tile,
                640,
                480,
                90,
                0,
                new VectorFillStyle(
                    Vector4.One,
                    TranslateX: 10,
                    TranslateAnchor: VectorTranslateAnchor.Viewport))[0];

        Assert.AreEqual(original.X, mapTranslated.X, 0.000001);
        Assert.AreEqual(original.Y - 10, mapTranslated.Y, 0.000001);
        Assert.AreEqual(original.X + 10, viewportTranslated.X, 0.000001);
        Assert.AreEqual(original.Y, viewportTranslated.Y, 0.000001);
    }

    [TestMethod]
    public void VectorLinesProjectAndExpandWithRoundCaps()
    {
        VisibleTile tile = new(
            new TileId(2, 1, 1),
            1,
            100,
            50,
            256);
        MapScreenPoint[] projected = MapRenderer.ProjectVectorLine(
            new[] { new VectorTilePoint(0.25, 0.5),
             new VectorTilePoint(0.75, 0.5) },
            tile,
            640,
            480,
            0,
            0);

        Assert.AreSequenceEqual(
            new[] { new MapScreenPoint(164, 178), new MapScreenPoint(292, 178) },
            projected);
        MapScreenPoint[] triangles = MapRenderer.ExpandVectorLineTriangles(
            projected,
            new VectorLineStyle(
                new(1, 0, 0, 1),
                4,
                VectorLineCap.Round,
                VectorLineJoin.Round),
            640,
            480);

        Assert.HasCount(54, triangles);
    }

    private static VectorTileSymbol[] CreateLineGlyphs(
        VectorTilePoint[] linePoints)
    {
        return new[] { -30d, -10d, 10d, 30d }
            .Select((offset, index) => new VectorTileSymbol(
                3,
                0,
                0,
                index,
                12,
                16,
                offset,
                0,
                VectorSymbolKind.Text,
                default,
                7,
                linePoints,
                500))
            .ToArray();
    }

    [TestMethod]
    public void SubpixelVectorLinesPreserveCoverageAtOnePixel()
    {
        VectorLineStyle style = new(
            new(0.4f, 0.2f, 0.1f, 0.5f),
            0.25,
            VectorLineCap.Butt,
            VectorLineJoin.Bevel);

        VectorLineStyle rasterStyle =
            MapRenderer.PrepareVectorLineForRasterization(style);

        Assert.AreEqual(1, rasterStyle.Width, 0.000001);
        Assert.AreEqual(0.1f, rasterStyle.Color.X, 0.000001);
        Assert.AreEqual(0.05f, rasterStyle.Color.Y, 0.000001);
        Assert.AreEqual(0.025f, rasterStyle.Color.Z, 0.000001);
        Assert.AreEqual(0.125f, rasterStyle.Color.W, 0.000001);
        Assert.AreEqual(
            style with { Width = 2 },
            MapRenderer.PrepareVectorLineForRasterization(
                style with { Width = 2 }));
    }

    [TestMethod]
    public void DashedVectorLinesPreservePhaseAcrossSourceSegments()
    {
        VectorLineStyle style = new(
            new(1, 0, 0, 1),
            2,
            VectorLineCap.Butt,
            VectorLineJoin.Bevel,
            [10, 5]);

        MapScreenPoint[] segmented = MapRenderer.ExpandVectorLineTriangles(
            new[] { new MapScreenPoint(0, 0),
             new MapScreenPoint(8, 0),
             new MapScreenPoint(20, 0) },
            style,
            100,
            100);
        Assert.AreSequenceEqual(
            new double[] { 0d, 8d, 10d, 15d, 20d },
            segmented.Select(point => point.X).Distinct().Order().ToArray());
    }

    [TestMethod]
    public void VectorLineOffsetMovesToTheRightOfPathDirection()
    {
        MapScreenPoint[] triangles = MapRenderer.ExpandVectorLineTriangles(
            new[] { new MapScreenPoint(0, 10), new MapScreenPoint(20, 10) },
            new VectorLineStyle(
                Vector4.One,
                2,
                VectorLineCap.Butt,
                VectorLineJoin.Bevel,
                Offset: 5),
            100,
            100);

        Assert.AreEqual(4, triangles.Min(point => point.Y), 0.000001);
        Assert.AreEqual(6, triangles.Max(point => point.Y), 0.000001);
    }

    [TestMethod]
    public void VectorLineGapWidthCreatesTwoCasingBands()
    {
        MapScreenPoint[] triangles = MapRenderer.ExpandVectorLineTriangles(
            new[] { new MapScreenPoint(0, 10), new MapScreenPoint(20, 10) },
            new VectorLineStyle(
                Vector4.One,
                2,
                VectorLineCap.Butt,
                VectorLineJoin.Bevel,
                GapWidth: 4),
            100,
            100);

        Assert.AreSequenceEqual(
            new double[] { 6d, 8d, 12d, 14d },
            triangles.Select(point => point.Y).Distinct().Order().ToArray());
    }

    [TestMethod]
    public void VectorLineMiterJoinUsesIntersectionWithinLimit()
    {
        MapScreenPoint join = new(10, 10);
        MapScreenPoint[] triangles = MapRenderer.ExpandVectorLineTriangles(
            new[] { new MapScreenPoint(0, 10),
             join,
             new MapScreenPoint(10, 20) },
            new VectorLineStyle(
                Vector4.One,
                4,
                VectorLineCap.Butt,
                VectorLineJoin.Miter,
                MiterLimit: 3),
            100,
            100);

        Assert.Contains(new MapScreenPoint(12, 8), triangles);
    }

    [TestMethod]
    public void VectorLineMiterLimitStillFallsBackToBevel()
    {
        MapScreenPoint[] triangles = MapRenderer.ExpandVectorLineTriangles(
            new MapScreenPoint[] { new(0, 10), new(10, 10), new(10, 20) },
            new(Vector4.One, 4, VectorLineCap.Butt, VectorLineJoin.Miter, MiterLimit: 1),
            100, 100);

        Assert.DoesNotContain(new MapScreenPoint(12, 8), triangles);
        Assert.Contains(new MapScreenPoint(10, 8), triangles);
        Assert.Contains(new MapScreenPoint(12, 10), triangles);
        Assert.HasCount(18, triangles);
    }

    [TestMethod]
    public void VectorLineGradientInterpolatesByProgress()
    {
        ImmutableArray<VectorLineGradientStop> gradient =
        [
            new(0, new Vector4(1, 0, 0, 1)),
            new(0.5, new Vector4(0, 1, 0, 1)),
            new(1, new Vector4(0, 0, 1, 1)),
        ];

        Assert.AreEqual(
            new Vector4(0.5f, 0.5f, 0, 1),
            MapRenderer.ResolveLineGradientColor(gradient, 0.25));
        Assert.AreEqual(
            new Vector4(0, 0.5f, 0.5f, 1),
            MapRenderer.ResolveLineGradientColor(gradient, 0.75));
    }

    [TestMethod]
    public void VectorLineGradientAndBlurCreateBoundedOrderedBatches()
    {
        MapRenderer.VectorLineStyleBatchMetrics metrics =
            MapRenderer.GetVectorLineStyleBatchMetrics(
                new[] { new MapScreenPoint(0, 20), new MapScreenPoint(256, 20) },
                new VectorLineStyle(
                    Vector4.One,
                    4,
                    VectorLineCap.Butt,
                    VectorLineJoin.Miter,
                    Blur: 3,
                    Gradient:
                    [
                        new(0, new Vector4(1, 0, 0, 1)),
                        new(1, new Vector4(0, 0, 1, 1)),
                    ]),
                300,
                100);

        Assert.AreEqual(4, metrics.PassCount);
        Assert.IsGreaterThan(4, metrics.BatchCount);
        Assert.IsLessThanOrEqualTo(132, metrics.BatchCount);
        Assert.IsGreaterThan(32, metrics.TriangleCount);
    }

    [TestMethod]
    public void VectorGeometryFallbackRetainsCoarserLevelsAndLimitsFinerLevels()
    {
        Assert.AreEqual(
            1,
            MapRenderer.ComputeVectorGeometryFallbackOpacity(13, 12, 0),
            0.000001);
        Assert.AreEqual(
            1,
            MapRenderer.ComputeVectorGeometryFallbackOpacity(11.5, 10, 0),
            0.000001);
        Assert.AreEqual(
            0.5,
            MapRenderer.ComputeVectorGeometryFallbackOpacity(11.5, 10, 0.5),
            0.000001);
        Assert.AreEqual(
            1,
            MapRenderer.ComputeVectorGeometryFallbackOpacity(13, 10, 0),
            0.000001);
        Assert.AreEqual(0.5,
            MapRenderer.ComputeVectorGeometryFallbackOpacity(10.5, 12, 0));
        Assert.AreEqual(0,
            MapRenderer.ComputeVectorGeometryFallbackOpacity(10, 12, 0));
        Assert.AreEqual(1,
            MapRenderer.ComputeVectorGeometryFallbackOpacity(24, 0, -1));
        Assert.AreEqual(0,
            MapRenderer.ComputeVectorGeometryFallbackOpacity(24, 0, 2));
        Assert.AreEqual(1,
            MapRenderer.ComputeVectorGeometryFallbackOpacity(24, 0, double.NaN));
        Assert.AreEqual(0,
            MapRenderer.ComputeVectorGeometryFallbackOpacity(double.PositiveInfinity, 0, 0));
        Assert.AreEqual(0,
            MapRenderer.ComputeVectorGeometryFallbackOpacity(double.NegativeInfinity, 0, 0));
        Assert.AreEqual(
            0,
            MapRenderer.ComputeVectorGeometryFallbackOpacity(10.86, 10, 1),
            0.000001);
        Assert.AreEqual(
            0,
            MapRenderer.ComputeVectorGeometryFallbackOpacity(
                double.NaN,
                10,
                0),
            0.000001);
    }

    [TestMethod]
    public void VectorPolygonFallbackRetainsCoverageUntilReplacementIsOpaque()
    {
        Assert.AreEqual(
            1,
            MapRenderer.ComputeVectorPolygonFallbackOpacity(13, 12, 0.5),
            0.000001);
        Assert.AreEqual(
            1,
            MapRenderer.ComputeVectorPolygonFallbackOpacity(11.5, 10, 0.5),
            0.000001);
        Assert.AreEqual(
            1,
            MapRenderer.ComputeVectorPolygonFallbackOpacity(
                13,
                12,
                0.999),
            0.000001);
        Assert.AreEqual(
            0,
            MapRenderer.ComputeVectorPolygonFallbackOpacity(13, 12, 1),
            0.000001);
        Assert.AreEqual(1,
            MapRenderer.ComputeVectorPolygonFallbackOpacity(24, 0, 0.999));
        Assert.AreEqual(0,
            MapRenderer.ComputeVectorPolygonFallbackOpacity(24, 0, 1));
        Assert.AreEqual(0.5,
            MapRenderer.ComputeVectorPolygonFallbackOpacity(10.5, 12, 0));
    }

    [TestMethod]
    [DataRow(8d, 4, 256, 4d)]
    [DataRow(9d, 4, 512, 5d)]
    [DataRow(3.5d, 4, 256, 3.5d)]
    [DataRow(3d, 4, 128, 3d)]
    public void CoarseFallbackStyleUsesNativeDisplayZoom(
        double displayZoom, int tileZoom, int tileSize, double expected) =>
        Assert.AreEqual(expected,
            MapRenderer.GetVectorFallbackStyleZoom(displayZoom, tileZoom, tileSize));

    [TestMethod]
    public void VectorPolygonTrianglesProjectAndCullOutsideViewport()
    {
        VisibleTile tile = new(
            new TileId(2, 1, 1),
            1,
            100,
            50,
            256);

        MapScreenPoint[] projected = MapRenderer.ProjectVectorPolygonTriangles(
            new[] { new VectorTilePoint(0.25, 0.25),
             new VectorTilePoint(0.75, 0.25),
             new VectorTilePoint(0.5, 0.75) },
            tile,
            640,
            480,
            0,
            0);
        MapScreenPoint[] culled = MapRenderer.ProjectVectorPolygonTriangles(
            new[] { new VectorTilePoint(0, 0),
             new VectorTilePoint(1, 0),
             new VectorTilePoint(0, 1) },
            tile with { Left = 1000, Top = 1000 },
            640,
            480,
            0,
            0);

        Assert.AreSequenceEqual(
            new[] { new MapScreenPoint(164, 114),
             new MapScreenPoint(292, 114),
             new MapScreenPoint(228, 242) },
            projected);
        Assert.IsEmpty(culled);
    }

    [TestMethod]
    public void BufferedPolygonTrianglesAreClippedToSourceTile()
    {
        VisibleTile tile = new(
            new TileId(2, 1, 1),
            1,
            100,
            50,
            256);

        MapScreenPoint[] projected = MapRenderer.ProjectVectorPolygonTriangles(
            new[] {
                new VectorTilePoint(-2, -2),
                new VectorTilePoint(3, -2),
                new VectorTilePoint(0.5, 3),
            },
            tile,
            640,
            480,
            0,
            0);

        Assert.IsNotEmpty(projected);
        Assert.IsTrue(projected.All(point =>
            point.X >= tile.Left &&
            point.X <= tile.Left + tile.Size &&
            point.Y >= tile.Top &&
            point.Y <= tile.Top + tile.Size));
        Assert.AreEqual(tile.Left, projected.Min(point => point.X), 0.000001);
        Assert.AreEqual(
            tile.Left + tile.Size,
            projected.Max(point => point.X),
            0.000001);
        Assert.AreEqual(tile.Top, projected.Min(point => point.Y), 0.000001);
        Assert.AreEqual(
            tile.Top + tile.Size,
            projected.Max(point => point.Y),
            0.000001);
    }

    [TestMethod]
    public void PolygonOutlineExpandsDecodedRings()
    {
        VisibleTile tile = new(
            new TileId(2, 1, 1),
            1,
            100,
            50,
            256);
        MapScreenPoint[] triangles =
            MapRenderer.ExpandVectorPolygonOutlineTriangles(
            new[] { new VectorTileRing(
                [new VectorTilePoint(0.25, 0.25),
                 new VectorTilePoint(0.75, 0.25),
                 new VectorTilePoint(0.75, 0.75),
                 new VectorTilePoint(0.25, 0.75),
                 new VectorTilePoint(0.25, 0.25)]) },
            tile,
            640,
            480,
            0,
            0);

        Assert.IsNotEmpty(triangles);
        Assert.AreEqual(163.5, triangles.Min(point => point.X), 0.000001);
        Assert.AreEqual(292.5, triangles.Max(point => point.X), 0.000001);
    }

    [TestMethod]
    public void PolygonPatternPhaseContinuesAcrossTileBoundaries()
    {
        VisibleTile left = new(
            new TileId(2, 1, 1),
            1,
            100,
            50,
            256);
        VisibleTile right = left with
        {
            Id = new TileId(2, 2, 1),
            WorldX = 2,
            Left = 356,
        };

        Vector2 leftCoordinate =
            MapRenderer.GetVectorPolygonPatternTextureCoordinates(
                new[] { new VectorTilePoint(1, 0.5) },
                left,
                10,
                6)[0];
        Vector2 rightCoordinate =
            MapRenderer.GetVectorPolygonPatternTextureCoordinates(
                new[] { new VectorTilePoint(0, 0.5) },
                right,
                10,
                6)[0];

        Assert.AreEqual(
            leftCoordinate.X - MathF.Floor(leftCoordinate.X),
            rightCoordinate.X - MathF.Floor(rightCoordinate.X),
            0.000001);
        Assert.AreEqual(
            leftCoordinate.Y - MathF.Floor(leftCoordinate.Y),
            rightCoordinate.Y - MathF.Floor(rightCoordinate.Y),
            0.000001);
    }

    [TestMethod]
    public void SymbolBatchesPreserveConsecutiveSortOrder()
    {
        VectorSymbolBatch[] batches = MapRenderer.BatchVectorSymbolsByTexture(
        new VectorSymbolPlacement[] {
            new(5, -2, 30, 0, 10, 10),
            new(4, -2, 0, 0, 10, 10),
            new(4, -1, 10, 0, 10, 10),
            new(4, -2, 20, 0, 10, 10),
        });

        Assert.AreEqual(4, batches.Length);
        Assert.AreEqual(4, batches[0].StyleLayerOrder);
        Assert.AreEqual(-2, batches[0].TextureId);
        Assert.AreEqual(1, batches[0].Placements.Length);
        Assert.AreEqual(-1, batches[1].TextureId);
        Assert.AreEqual(1, batches[1].Placements.Length);
        Assert.AreEqual(-2, batches[2].TextureId);
        Assert.AreEqual(1, batches[2].Placements.Length);
        Assert.AreEqual(5, batches[3].StyleLayerOrder);
        Assert.AreEqual(-2, batches[3].TextureId);
        Assert.AreEqual(1, batches[3].Placements.Length);
    }

    [TestMethod]
    public void SymbolRotationPaintAndSortKeySurviveProjectionAndBatching()
    {
        VectorIconPaint paint = new(new Vector4(0.2f, 0.1f, 0.05f, 0.5f), true);
        VectorSymbolPlacement placement = Assert.ContainsSingle(
            MapRenderer.ProjectVectorSymbols(
                new[] { new VectorTileSymbol(
                    3, 0.5, 0.5, -10, 20, 10, 0, 0,
                    Rotation: Math.PI / 3,
                    IconPaint: paint,
                    SortKey: 4) },
                new VisibleTile(new TileId(2, 1, 1), 1, 100, 50, 256),
                640,
                480,
                0,
                0));
        VectorSymbolBatch batch = Assert.ContainsSingle(
            MapRenderer.BatchVectorSymbolsByTexture(new[] { placement }));

        Assert.AreEqual(Math.PI / 3, placement.Rotation, 0.000001);
        Assert.AreEqual(4, placement.SortKey);
        Assert.AreEqual(paint, batch.IconPaint);
    }

    [TestMethod]
    public void OptionalIconAndTextUseIndependentCollisionGroups()
    {
        VectorSymbolPlacement[] placements =
        [
            new(
                2, -1, 0, 0, 10, 10,
                SymbolGroupId: 7,
                Optional: true),
            new(
                2, -2, 0, 0, 10, 10,
                VectorSymbolKind.Text,
                SymbolGroupId: 7),
            new(
                2, -3, 20, 0, 10, 10,
                SymbolGroupId: 8),
            new(
                2, -4, 20, 0, 10, 10,
                VectorSymbolKind.Text,
                SymbolGroupId: 8),
        ];
        long nextGroup = 0;

        MapRenderer.AssignSymbolCollisionGroups(placements, ref nextGroup);

        Assert.AreNotEqual(
            placements[0].CollisionGroup,
            placements[1].CollisionGroup);
        Assert.AreEqual(
            placements[2].CollisionGroup,
            placements[3].CollisionGroup);
        Assert.AreEqual(3, nextGroup);
        MapRenderer.LabelCollisionResult collision =
            MapRenderer.ResolveLabelCollisions(placements);
        Assert.IsTrue(collision.AcceptedGroups.Contains(
            placements[0].CollisionGroup));
        Assert.IsTrue(collision.AcceptedGroups.Contains(
            placements[1].CollisionGroup));
    }

    [TestMethod]
    public void CollisionHonorsSortOverlapAndIgnorePlacement()
    {
        MapRenderer.LabelCollisionResult result =
            MapRenderer.ResolveLabelCollisions(
            new VectorSymbolPlacement[] {
                new(
                    2, -1, 0, 0, 20, 20,
                    CollisionGroup: 10,
                    SortKey: 10),
                new(
                    2, -2, 0, 0, 20, 20,
                    CollisionGroup: 20,
                    SortKey: 1),
                new(
                    2, -3, 0, 0, 20, 20,
                    CollisionGroup: 30,
                    SortKey: 20,
                    AllowOverlap: true,
                    IgnorePlacement: true),
            });

        Assert.IsFalse(result.AcceptedGroups.Contains(10));
        Assert.IsTrue(result.AcceptedGroups.Contains(20));
        Assert.IsTrue(result.AcceptedGroups.Contains(30));
    }

    [TestMethod]
    public void RequiredCombinedSymbolsWaitForEveryTexture()
    {
        VectorSymbolPlacement[] placements =
        [
            new(2, -1, 0, 0, 10, 10, CollisionGroup: 10),
            new(
                2, -2, 0, 0, 10, 10,
                VectorSymbolKind.Text,
                CollisionGroup: 10),
        ];

        HashSet<long> incomplete = MapRenderer.FindIncompleteLabelGroups(
            placements,
            textureId => textureId == -2,
            out int pendingGlyphCount);

        Assert.AreSequenceEqual(new long[] { 10L }, incomplete);
        Assert.AreEqual(1, pendingGlyphCount);
    }

    [TestMethod]
    public void LabelCollisionsPreferHigherStyleLayersAndKeepWholeLabels()
    {
        MapRenderer.LabelCollisionResult result =
            MapRenderer.ResolveLabelCollisions(
            new VectorSymbolPlacement[] {
                new(
                    2, -1, 0, 0, 8, 10, VectorSymbolKind.Text, default, 0, 10),
                new(
                    2, -2, 8, 0, 8, 10, VectorSymbolKind.Text, default, 0, 10),
                new(
                    5, -3, 4, 0, 8, 10, VectorSymbolKind.Text, default, 0, 20),
                new(
                    1, -4, 30, 0, 8, 10, VectorSymbolKind.Text, default, 0, 30),
                new(0, -5, 4, 0, 8, 10),
            });

        Assert.AreEqual(3, result.CandidateLabelCount);
        Assert.AreEqual(1, result.SuppressedLabelCount);
        Assert.AreEqual(2, result.SuppressedGlyphCount);
        Assert.IsFalse(result.AcceptedGroups.Contains(10));
        Assert.IsTrue(result.AcceptedGroups.Contains(20));
        Assert.IsTrue(result.AcceptedGroups.Contains(30));
    }

    [TestMethod]
    public void LabelsWaitUntilEveryGlyphTextureIsAvailable()
    {
        VectorSymbolPlacement[] placements =
        [
            new(
                2, -1, 0, 0, 8, 10, VectorSymbolKind.Text, default, 0, 10),
            new(
                2, -2, 8, 0, 8, 10, VectorSymbolKind.Text, default, 0, 10),
            new(
                2, -3, 20, 0, 8, 10, VectorSymbolKind.Text, default, 1, 20),
            new(0, -4, 30, 0, 8, 10),
        ];

        HashSet<long> incomplete = MapRenderer.FindIncompleteLabelGroups(
            placements,
            textureId => textureId is -1 or -3 or -4,
            out int pendingGlyphCount);

        Assert.AreSequenceEqual(new long[] { 10L }, incomplete);
        Assert.AreEqual(2, pendingGlyphCount);
    }

    [TestMethod]
    public void DecoderRejectsPropertyValuesWithMultipleTypes()
    {
        List<byte> value = [];
        WriteString(value, 1, "text");
        WriteVarintField(value, 5, 4);
        byte[] tile = Tile(Layer(
            "poi",
            4096,
            ["value"],
            [value.ToArray()],
            Feature([0, 0], 1, MoveTo((1, 1)))));

        Assert.ThrowsExactly<InvalidDataException>(
            () => VectorTileDecoder.Decode(tile));
    }

    [TestMethod]
    public void DecoderRejectsInvalidUtf8()
    {
        List<byte> layer = [];
        WriteMessage(layer, 1, [0xc3, 0x28]);
        WriteMessage(layer, 2, Feature([], 1, MoveTo((1, 1))));
        WriteVarintField(layer, 5, 4096);

        Assert.ThrowsExactly<InvalidDataException>(
            () => VectorTileDecoder.Decode(Tile(layer.ToArray())));
    }

    [TestMethod]
    public void DecoderSkipsPointFeaturesWithoutGeometry()
    {
        byte[] tile = Tile(Layer(
            "poi",
            4096,
            [],
            [],
            Feature([], 1)));

        Assert.IsEmpty(VectorTileDecoder.Decode(tile).Features);
    }

    [TestMethod]
    public void DecoderSkipsLineWithFewerThanTwoPoints()
    {
        byte[] tile = Tile(Layer(
            "roads",
            4096,
            [],
            [],
            Feature([], 2, MoveTo((1, 1)))));

        Assert.IsEmpty(VectorTileDecoder.Decode(tile).Features);
    }

    private static void AssertProperty(
        VectorTileFeature feature,
        string name,
        VectorTileValueKind kind,
        object expected)
    {
        Assert.IsTrue(feature.TryGetProperty(name, out VectorTileValue value));
        Assert.AreEqual(kind, value.Kind);
        object actual = kind switch
        {
            VectorTileValueKind.String => value.StringValue!,
            VectorTileValueKind.Float or VectorTileValueKind.Double =>
                value.FloatingValue,
            VectorTileValueKind.Int or VectorTileValueKind.SInt =>
                value.SignedValue,
            VectorTileValueKind.UInt => value.UnsignedValue,
            VectorTileValueKind.Bool => value.BoolValue,
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        Assert.AreEqual(expected, actual);
    }

    internal static byte[] Tile(params byte[][] layers)
    {
        List<byte> tile = [];
        foreach (byte[] layer in layers)
        {
            WriteMessage(tile, 3, layer);
        }
        return tile.ToArray();
    }

    internal static byte[] Layer(
        string name,
        uint extent,
        string[] keys,
        byte[][] values,
        params byte[][] features)
    {
        List<byte> layer = [];
        WriteString(layer, 1, name);
        foreach (byte[] feature in features)
        {
            WriteMessage(layer, 2, feature);
        }
        foreach (string key in keys)
        {
            WriteString(layer, 3, key);
        }
        foreach (byte[] value in values)
        {
            WriteMessage(layer, 4, value);
        }
        WriteVarintField(layer, 5, extent);
        WriteVarintField(layer, 15, 2);
        return layer.ToArray();
    }

    internal static byte[] Feature(
        uint[] tags,
        uint geometryType,
        params uint[] geometry)
    {
        List<byte> feature = [];
        if (tags.Length != 0)
        {
            List<byte> packedTags = [];
            foreach (uint tag in tags)
            {
                WriteVarint(packedTags, tag);
            }
            WriteMessage(feature, 2, packedTags.ToArray());
        }
        WriteVarintField(feature, 3, geometryType);
        List<byte> packedGeometry = [];
        foreach (uint value in geometry)
        {
            WriteVarint(packedGeometry, value);
        }
        WriteMessage(feature, 4, packedGeometry.ToArray());
        return feature.ToArray();
    }

    private static byte[] StringValue(string value)
    {
        List<byte> output = [];
        WriteString(output, 1, value);
        return output.ToArray();
    }

    private static byte[] FloatValue(float value)
    {
        List<byte> output = [(byte)((2 << 3) | 5)];
        output.AddRange(BitConverter.GetBytes(value));
        return output.ToArray();
    }

    private static byte[] DoubleValue(double value)
    {
        List<byte> output = [(byte)((3 << 3) | 1)];
        output.AddRange(BitConverter.GetBytes(value));
        return output.ToArray();
    }

    private static byte[] IntValue(long value)
    {
        List<byte> output = [];
        WriteVarintField(output, 4, unchecked((ulong)value));
        return output.ToArray();
    }

    private static byte[] UIntValue(ulong value)
    {
        List<byte> output = [];
        WriteVarintField(output, 5, value);
        return output.ToArray();
    }

    private static byte[] SIntValue(long value)
    {
        List<byte> output = [];
        WriteVarintField(
            output,
            6,
            unchecked((ulong)((value << 1) ^ (value >> 63))));
        return output.ToArray();
    }

    private static byte[] BoolValue(bool value)
    {
        List<byte> output = [];
        WriteVarintField(output, 7, value ? 1UL : 0);
        return output.ToArray();
    }

    private static uint[] MoveTo(params (int X, int Y)[] points)
    {
        List<uint> geometry = [(uint)((points.Length << 3) | 1)];
        int previousX = 0;
        int previousY = 0;
        foreach ((int x, int y) in points)
        {
            geometry.Add(EncodeZigZag(x - previousX));
            geometry.Add(EncodeZigZag(y - previousY));
            previousX = x;
            previousY = y;
        }
        return geometry.ToArray();
    }

    private static uint[] LineGeometry(params (int X, int Y)[] points) =>
        MultiLineGeometry(points);

    private static uint[] MultiLineGeometry(
        params (int X, int Y)[][] lines)
    {
        List<uint> geometry = [];
        int previousX = 0;
        int previousY = 0;
        foreach ((int X, int Y)[] line in lines)
        {
            if (line.Length == 0)
            {
                continue;
            }
            geometry.Add((1u << 3) | 1u);
            geometry.Add(EncodeZigZag(line[0].X - previousX));
            geometry.Add(EncodeZigZag(line[0].Y - previousY));
            previousX = line[0].X;
            previousY = line[0].Y;
            if (line.Length == 1)
            {
                continue;
            }
            geometry.Add((uint)(((line.Length - 1) << 3) | 2));
            for (int index = 1; index < line.Length; index++)
            {
                geometry.Add(EncodeZigZag(line[index].X - previousX));
                geometry.Add(EncodeZigZag(line[index].Y - previousY));
                previousX = line[index].X;
                previousY = line[index].Y;
            }
        }
        return geometry.ToArray();
    }

    private static uint[] PolygonGeometry(
        params (int X, int Y)[][] rings)
    {
        List<uint> geometry = [];
        int previousX = 0;
        int previousY = 0;
        foreach ((int X, int Y)[] ring in rings)
        {
            geometry.Add((1u << 3) | 1u);
            geometry.Add(EncodeZigZag(ring[0].X - previousX));
            geometry.Add(EncodeZigZag(ring[0].Y - previousY));
            previousX = ring[0].X;
            previousY = ring[0].Y;
            geometry.Add((uint)(((ring.Length - 1) << 3) | 2));
            for (int index = 1; index < ring.Length; index++)
            {
                geometry.Add(EncodeZigZag(ring[index].X - previousX));
                geometry.Add(EncodeZigZag(ring[index].Y - previousY));
                previousX = ring[index].X;
                previousY = ring[index].Y;
            }
            geometry.Add((1u << 3) | 7u);
        }
        return geometry.ToArray();
    }

    private static double TriangleArea(IReadOnlyList<VectorTilePoint> points)
    {
        double area = 0;
        for (int index = 0; index + 2 < points.Count; index += 3)
        {
            VectorTilePoint first = points[index];
            VectorTilePoint second = points[index + 1];
            VectorTilePoint third = points[index + 2];
            area += Math.Abs(
                ((second.X - first.X) * (third.Y - first.Y)) -
                ((second.Y - first.Y) * (third.X - first.X))) / 2;
        }
        return area;
    }

    private static uint EncodeZigZag(int value) =>
        (uint)((value << 1) ^ (value >> 31));

    private static void WriteString(
        List<byte> output,
        int fieldNumber,
        string value) =>
        WriteMessage(output, fieldNumber, Encoding.UTF8.GetBytes(value));

    private static void WriteMessage(
        List<byte> output,
        int fieldNumber,
        byte[] value)
    {
        WriteVarint(output, (ulong)((fieldNumber << 3) | 2));
        WriteVarint(output, (ulong)value.Length);
        output.AddRange(value);
    }

    private static void WriteVarintField(
        List<byte> output,
        int fieldNumber,
        ulong value)
    {
        WriteVarint(output, (ulong)(fieldNumber << 3));
        WriteVarint(output, value);
    }

    private static void WriteVarint(List<byte> output, ulong value)
    {
        do
        {
            byte current = (byte)(value & 0x7f);
            value >>= 7;
            if (value != 0)
            {
                current |= 0x80;
            }
            output.Add(current);
        }
        while (value != 0);
    }
}
