using Microsoft.VisualStudio.TestTools.UnitTesting;
using WinUIEx.Maps.Rendering;

namespace WinUIEx.Maps.Tests;

[TestClass]
public sealed class MapElementIdentifyTests
{
    [TestMethod]
    public void NearbyHitsPreferDistanceThenLayerOrderAndDeduplicateSamples()
    {
        RenderSurfaceSize surface = new(100, 100, 2, 2);
        IdentifyFrame lower = Layer(0, 52), upper = Layer(1, 55);
        IdentifyQuery nearest = new(true);
        upper.Query(50, 50, 8, surface, ref nearest, default);
        lower.Query(50, 50, 8, surface, ref nearest, default);
        Assert.AreEqual(0, nearest.First?.LayerIndex);

        IdentifyQuery all = new(false);
        upper.Query(50, 50, 8, surface, ref all, default);
        lower.Query(50, 50, 8, surface, ref all, default);
        all.Finish();
        Assert.AreSequenceEqual(new[] { 0, 1 }, all.Hits!.Select(hit => hit.LayerIndex));
        IdentifyQuery tie = new(true);
        upper.Query(50, 50, 8, surface, ref tie, default);
        Layer(0, 55).Query(50, 50, 8, surface, ref tie, default);
        Assert.AreEqual(1, tie.First?.LayerIndex);

        static IdentifyFrame Layer(int index, int left)
        {
            IdentifyFrame frame = new(index);
            MapElementIdentifySource source = new(100, 100);
            source.AddIcon(new(1, 0, 0, 10, 10, ElementIndex: index), new(left, 45),
                new(1, 1, [0, 0, 0, 255], 1, 1));
            frame.Add(source);
            return frame;
        }
    }

    [TestMethod]
    public void IconCopyKeepsDrawOrderAndDoesNotAliasUpdatesOrRenderScratch()
    {
        MapIconSpatialIndex index = new();
        MapIconSnapshot first = new(1, 0, 0, 20, 20, OrderIndex: 1);
        MapIconSnapshot second = first with { TextureId = 2, OrderIndex = 2 };
        index.Rebuild([first, second]);
        ReadOnlySpan<MapIconSnapshot> rendered = index.GetVisibleForRender(0, 0, 0, 512, 512, 0, 0);
        MapIconSnapshot moved = first with { OrderIndex = 3 };
        index.Update(new MapIconSnapshotUpdate[] { new(0, moved) });
        MapIconSnapshot[] copy = index.CopyForIdentify();
        index.Update(new MapIconSnapshotUpdate[] { new(0, first) });

        Assert.AreSequenceEqual(new[] { second, moved }, copy);
        Assert.AreSequenceEqual(new[] { first, second }, rendered.ToArray());
    }

    [TestMethod]
    public void FilteredIconAlphaAndTriangleCoveragePreserveDrawOrder()
    {
        MapElementIdentifySource source = new(1024, 1024);
        MapGeometrySnapshot polygon = new() { IsEnabled = true, ElementIndex = 8 };
        source.AddTriangles(polygon, [new(0, 0), new(1024, 0), new(0, 1024)]);
        MapIconSnapshot icon = new(1, 0, 0, 40, 20, ElementIndex: 3);
        MapIconPixelData pixels = new(1, 1, [0, 0, 0, 0, 0, 0, 0, 255], 2, 1);
        source.AddIcon(icon, new(50, 20), pixels);
        source.AddTriangles(polygon with { ElementIndex = 2 },
            [new(70, 20), new(90, 20), new(70, 40)]);

        IdentifyQuery transparent = new(topOnly: true);
        source.Query(60, 25, ref transparent);
        Assert.AreEqual(8, transparent.First?.ElementIndex);

        IdentifyQuery filtered = new(topOnly: true);
        source.Query(65, 25, ref filtered);
        Assert.AreEqual(3, filtered.First?.ElementIndex);

        IdentifyQuery overlap = new(topOnly: false);
        source.Query(75, 25, ref overlap);
        Assert.AreSequenceEqual(new[] { 2, 3, 8 }, overlap.Hits!.Select(hit => hit.ElementIndex));

        IdentifyQuery outsideTriangle = new(topOnly: true);
        source.Query(85, 35, ref outsideTriangle);
        Assert.AreEqual(3, outsideTriangle.First?.ElementIndex);
    }

    [TestMethod]
    public void StrokeUsesPaintedTrianglesRatherThanSegmentBoundsOrEndTolerance()
    {
        MapElementIdentifySource source = new(256, 256);
        MapGeometrySnapshot line = new() { IsEnabled = true, ElementIndex = 1 };
        MapScreenPoint[] triangles = MapGeometryOperations.ExpandStrokeTriangles(
            new MapScreenSegment[] { new(new(10, 40), new(60, 40)), new(new(70, 40), new(120, 40)) }, 8);
        source.AddTriangles(line, triangles);
        source.AddTriangles(line with { IsEnabled = false, ElementIndex = 2 }, triangles);

        IdentifyQuery gap = new(topOnly: true);
        source.Query(61, 40, ref gap);
        Assert.IsNull(gap.First);

        IdentifyQuery stroke = new(topOnly: false);
        source.Query(95, 40, ref stroke);
        Assert.AreEqual(1, Assert.ContainsSingle(stroke.Hits!).ElementIndex);
    }
}
