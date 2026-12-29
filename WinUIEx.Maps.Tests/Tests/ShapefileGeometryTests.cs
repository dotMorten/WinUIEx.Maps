using WinUIEx.Maps.Extras;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using WinUIEx.Maps.Rendering;

namespace WinUIEx.Maps.Tests;

[TestClass]
public sealed class ShapefileGeometryTests
{
    [TestMethod]
    [DataRow(1)]
    [DataRow(11)]
    [DataRow(21)]
    [DataRow(8)]
    [DataRow(18)]
    [DataRow(28)]
    public void PointsUseOnlyXY(int type)
    {
        bool single = type % 10 == 1;
        var feature = Read(type, single ? [(45, 0)] : [(45, 0), (90, 0)]).Features.Single();
        Assert.AreEqual(single ? 1 : 2, feature.Points.Length);
        Assert.AreEqual(0.625, feature.Points[0].X, 1e-10);
        Assert.AreEqual(0.5, feature.Points[0].Y, 1e-10);
    }

    [TestMethod]
    [DataRow(3)]
    [DataRow(13)]
    [DataRow(23)]
    public void MultipartLinesStaySeparate(int type)
    {
        var feature = Read(type, [(-30, 5), (-10, 5), (10, 5), (30, 5)], [0, 2]).Features.Single();
        Assert.AreEqual(2, feature.Lines.Length);
        Assert.IsTrue(feature.Lines.All(line => line.Points.Length == 2));
    }

    [TestMethod]
    [DataRow(5)]
    [DataRow(15)]
    [DataRow(25)]
    public void OutOfOrderHoleBelongsToItsEnclosingShell(int type)
    {
        var polygons = Read(type, [
            (1, 1), (4, 1), (4, 4), (1, 4), (1, 1),
            (-5, -5), (-5, -1), (-1, -1), (-1, -5), (-5, -5),
            (0, 0), (0, 6), (6, 6), (6, 0), (0, 0)
        ], [0, 5, 10]).Features.Single().Polygons;
        Assert.AreEqual(2, polygons.Length);
        Assert.IsTrue(polygons.Single(p => p.Rings.Length == 2).Rings[0].Points.All(p => p.X >= 0.5));
    }

    [TestMethod]
    public void PointAndPolygonCarryStyleProperties()
    {
        var point = Assert.ContainsSingle(Read(1, [(1, 2)], styled: true).Features);
        var polygon = Assert.ContainsSingle(Read(5, [(0, 0), (0, 5), (5, 5), (5, 0), (0, 0)], [0], styled: true).Features);
        Assert.AreEqual("park", Assert.ContainsSingle(point.Properties).Value.StringValue);
        Assert.AreEqual("park", Assert.ContainsSingle(polygon.Properties).Value.StringValue);
    }

    [TestMethod]
    public void SkipsNullAndRejectsTruncatedArraysAndInvalidParts()
    {
        Assert.IsEmpty(Read(0, []).Features);
        Assert.Throws<InvalidDataException>(() => Read(13, [(1, 2), (3, 4)], [0], trim: 2));
        Assert.Throws<InvalidDataException>(() => Read(3, [(1, 2), (3, 4)], [1]));
        Assert.Throws<InvalidDataException>(() => Read(5, [(0, 0), (0, 1), (1, 1), (1, 0)], [0]));
        Assert.AreEqual(1, Read(11, [(2, 3)], trim: 8).Features.Length);
    }

    private static VectorTileFeatureCollection Read(int type, (double X, double Y)[] points, int[]? parts = null,
        int trim = 0, bool styled = false)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(type);
        bool single = type % 10 == 1;
        if (!single && type != 0)
        {
            writer.Write(-90d);
            writer.Write(-10d);
            writer.Write(90d);
            writer.Write(10d);
            if (parts is not null)
                writer.Write(parts.Length);
            writer.Write(points.Length);
            foreach (int part in parts ?? [])
                writer.Write(part);
        }
        foreach (var (x, y) in points)
        {
            writer.Write(x);
            writer.Write(y);
        }
        long xyEnd = stream.Position;
        int arrays = type >= 20 ? 1 : type >= 10 ? 2 : 0;
        for (int i = 0; i < arrays * (single ? 1 : points.Length + 2); i++)
            writer.Write(double.NaN);
        stream.SetLength(stream.Length - trim);
        stream.Position = 0;
        var builder = new VectorTileBuilder(new TileId(0, 0, 0), 256, default);
        ShapefileGeometry.Read(stream, (int)stream.Length, type, TileLayerBounds.World, new(builder, null), "shapes",
            styled ? [new("kind", "park")] : [], default);
        Assert.AreEqual(xyEnd, stream.Position);
        return builder.Build();
    }
}
