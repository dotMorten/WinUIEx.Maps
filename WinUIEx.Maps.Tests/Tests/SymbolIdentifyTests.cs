using System.Numerics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using WinUIEx.Maps.Rendering;

namespace WinUIEx.Maps.Tests;

[TestClass]
public sealed class SymbolIdentifyTests
{
    [TestMethod]
    public void ProjectionAndTextureBatchingKeepFeatureIdentityForCoincidentSymbols()
    {
        VectorTileFeature first = Feature("poi"), second = Feature("poi");
        List<VectorTileFeature?> owners = [];
        VisibleTile tile = new(new TileId(2, 1, 1), 1, 0, 0, 256);
        var symbols = MapRenderer.IdentifySymbolOwners(
            [new(3, 0.5, 0.5, -10, 16, 16, 0, 0, SymbolGroupId: VectorStyleAssets.CreateSymbolGroupId(3, first)),
             new(3, 0.5, 0.5, -10, 16, 16, 0, 0, SymbolGroupId: VectorStyleAssets.CreateSymbolGroupId(3, second))],
            [second, first], owners, CancellationToken.None);
        var placements = MapRenderer.ProjectVectorSymbols(symbols, tile, 256, 256, 0, 0);
        var batch = Assert.ContainsSingle(MapRenderer.BatchVectorSymbolsByTexture(placements));
        Assert.AreSame(first, owners[(int)batch.Placements[0].SymbolGroupId]);
        Assert.AreSame(second, owners[(int)batch.Placements[1].SymbolGroupId]);
    }

    [TestMethod]
    public void WorkerPreservesLineGroupsAndKeepsPatternsOutsideCollision()
    {
        VectorTilePoint[] path = [new(0, 0), new(1, 1)];
        VectorTileFeature road = new("roads", VectorTileGeometryType.LineString, [], [], [new(path)], []);
        long group = VectorStyleAssets.CreateSymbolGroupId(3, path);
        VectorTileSymbol line = new(3, 0, 0, -10, 16, 16, 0, 0, LinePoints: path, SymbolGroupId: group);
        List<VectorTileFeature?> owners = [];
        var copies = MapRenderer.IdentifySymbolOwners(
            [line, line, new(4, 0, 0, -11, 16, 16, 0, 0, LinePoints: path, ContinuousLinePlacement: true)],
            [road], owners, CancellationToken.None);
        Assert.AreEqual(copies[0].SymbolGroupId, copies[1].SymbolGroupId);
        Assert.AreSame(road, owners[(int)copies[0].SymbolGroupId]);
        Assert.IsTrue(copies[2].SymbolGroupId < 0);
        Assert.AreSame(road, owners[(int)~copies[2].SymbolGroupId]);
        Assert.AreEqual(group, line.SymbolGroupId);
    }

    [TestMethod]
    public void AnnotationTextAndHaloPassThroughToUnderlyingFeatureRegardlessOfIconOrder()
    {
        var poi = Feature("poi");
        var underneath = Feature("underneath");
        List<VectorTileFeature?> owners = [underneath, poi, poi];
        MapIconPixelData pixels = new(1, 1, [0, 0, 255, 255], 1, 1);
        VectorSymbolPlacement icon = new(1, 1, 0, 0, 12, 12, IconPaint: VectorIconPaint.Default, SymbolGroupId: 0);
        VectorSymbolPlacement label = new(2, 1, 0, 0, 20, 12, VectorSymbolKind.Text,
            new(Vector4.One, Vector4.One, 0.1), SymbolGroupId: 1);
        List<VectorSymbolPlacement> placements = [icon, label, icon with { Left = 30, SymbolGroupId = 2 }];
        RenderSurfaceSize surface = new(60, 20, 1, 1);
        MapRenderer.ExcludeAnnotationLabels(placements, owners, new(), new() { [1] = pixels }, surface, default);
        var source = new MapRenderer.SymbolIdentifySource(surface);
        foreach (var (draw, halo) in MapRenderer.IdentifySymbolDrawOrder(placements, default))
            source.Add(owners[(int)draw.SymbolGroupId]!, draw, pixels, halo);

        Assert.AreSame(underneath, Top(source, 5, 5));
        Assert.IsNull(Top(source, 16, 5));
        Assert.AreSame(poi, Top(source, 35, 5));
        IdentifyQuery all = new(false);
        source.Query(5, 5, ref all);
        Assert.AreSame(underneath, Assert.ContainsSingle(all.Hits!).Feature);
    }

    [TestMethod]
    public void OnlyDrawnGeometrySuppressesLabelsAndUnavailableIconsDoNot()
    {
        var road = Feature("road") with { GeometryType = VectorTileGeometryType.LineString };
        var area = Feature("park") with { GeometryType = VectorTileGeometryType.Polygon };
        var textOnly = road with { };
        List<VectorTileFeature?> owners = [road, area, textOnly];
        MapRenderer.FeatureRuns runs = new();
        runs.Record(3, road);
        runs.Record(6, area);
        runs.Record(6, textOnly);
        MapRenderer.NonTextFeatures drawn = new();
        runs.CollectOwners(drawn);
        VectorSymbolPlacement label = new(1, 1, 0, 0, 20, 12, VectorSymbolKind.Text,
            new(Vector4.One, Vector4.Zero, 0), SymbolGroupId: 2);
        VectorSymbolPlacement icon = new(1, 1, 0, 0, 12, 12, IconPaint: VectorIconPaint.Default, SymbolGroupId: 2);
        List<VectorSymbolPlacement> placements = [label with { SymbolGroupId = 0 }, label with { SymbolGroupId = 1 },
            label, icon with { Opacity = 0 }, icon with { Left = 80 }, icon with { TextureId = 2 }];
        MapRenderer.ExcludeAnnotationLabels(placements, owners, drawn,
            new() { [1] = new(1, 1, [0, 0, 255, 255], 1, 1) }, new(60, 20, 1, 1), default);
        Assert.AreEqual(label, Assert.ContainsSingle(placements.Where(p => p.Kind == VectorSymbolKind.Text)));
    }

    [TestMethod]
    public void LabelHalosStayBelowTheirFillsButAboveEarlierOverlappingLabels()
    {
        VectorTextPaint text = new(Vector4.One, Vector4.One, 0.1);
        VectorSymbolPlacement label = new(1, 5, 0, 0, 10, 10, VectorSymbolKind.Text, text,
            CollisionGroup: 1, AllowOverlap: true, SortKey: 1);
        List<VectorSymbolPlacement> placements =
        [
            label with { TextureId = 7, CollisionGroup = 2, SortKey = 2 },
            label,
            label with { TextureId = 6 },
        ];
        var draws = MapRenderer.IdentifySymbolDrawOrder(placements, CancellationToken.None)
            .Select(draw => draw.Halo ? -draw.Placement.TextureId : draw.Placement.TextureId).ToArray();
        CollectionAssert.AreEqual(new long[] { -5, -6, 5, 6, -7, 7 }, draws);
    }

    [TestMethod]
    public void RotatedSpriteHolesExposeLowerDrawsAtScaledPixelCenters()
    {
        var source = new MapRenderer.SymbolIdentifySource(new(100, 100, 2, 2));
        VectorTileFeature below = Feature("below"), above = Feature("above");
        VectorSymbolPlacement icon = new(1, 1, 30, 45, 40, 10, Rotation: Math.PI / 2,
            IconPaint: VectorIconPaint.Default);
        source.Add(below, icon, new(1, 1, [0, 0, 0, 255], 1, 1), false);
        source.Add(above, icon with { IconPaint = new(Vector4.One, true) },
            new(2, 1, [0, 0, 0, 0, 0, 0, 0, 255], 2, 1), false);
        source.Add(Feature("faded"), icon with { Opacity = 0 },
            new(3, 1, [0, 0, 0, 255], 1, 1), false);

        Assert.AreSame(below, Top(source, 50, 35));
        Assert.AreSame(above, Top(source, 50, 45));
        Assert.IsNull(Top(source, 58, 50));
        IdentifyQuery query = new(false);
        source.Query(50, 65, ref query);
        Assert.AreEqual(2, query.Hits!.Count);
        Assert.AreSame(above, query.Hits[0].Feature);
        Assert.AreSame(below, query.Hits[1].Feature);
    }

    [TestMethod]
    public void GlyphUsesRedDistanceAndHaloDoesNotPaintInsideTransparentFill()
    {
        var source = new MapRenderer.SymbolIdentifySource(new(60, 20, 1, 1));
        VectorTileFeature label = Feature("text");
        MapIconPixelData pixels = new(1, 1, [255, 0, 0, 255, 0, 0, 155, 255, 0, 0, 255, 255], 3, 1);
        VectorTextPaint paint = new(Vector4.Zero, Vector4.One, 0.1, 0.06);
        VectorSymbolPlacement glyph = new(1, 1, 0, 0, 60, 20, VectorSymbolKind.Text, paint);
        source.Add(label, glyph, pixels, true);
        source.Add(label, glyph, pixels, false);

        Assert.IsNull(Top(source, 5, 10));
        Assert.AreSame(label, Top(source, 30, 10));
        Assert.IsNull(Top(source, 55, 10));
    }

    [TestMethod]
    public void WrappedSamplerInterpolatesAcrossBothTextureSeams()
    {
        byte[] pixels = [0, 0, 0, 255, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        Assert.AreEqual(0.25f, IdentifyTexture.Sample(pixels, 2, 2, -1, 1, wrap: true));
        Assert.AreEqual(1f, IdentifyTexture.Sample(pixels, 2, 2, 0, 0));
    }

    private static VectorTileFeature Feature(string name) =>
        new(name, VectorTileGeometryType.Point, [new(0.5, 0.5)], [], [], []);

    private static VectorTileFeature? Top(MapRenderer.SymbolIdentifySource source, double x, double y)
    {
        IdentifyQuery query = new(true);
        source.Query(x, y, ref query);
        return query.First?.Feature;
    }
}
