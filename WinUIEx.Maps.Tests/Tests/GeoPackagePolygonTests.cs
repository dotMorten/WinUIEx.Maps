using Microsoft.Data.Sqlite;
using Windows.Devices.Geolocation;
using WinUIEx.Maps.Extras;
using WinUIEx.Maps.Rendering;

namespace WinUIEx.Maps.Tests;

[TestClass]
public sealed class GeoPackagePolygonTests
{
    internal const string Style = """
        {"version":8,"layers":[{"id":"land","type":"fill","source-layer":"land",
        "paint":{"fill-color":"#ff0000","fill-outline-color":"#000000"}}]}
        """;

    [TestMethod]
    [DataRow(4326, false)]
    [DataRow(3857, false)]
    [DataRow(4326, true)]
    public async Task NeighborTilesPreserveOriginalFeatureAndHoles(int srs, bool hole)
    {
        string path = CreatePackage(srs, hole);
        try
        {
            var source = GeoPackageSource.Open(path, layers: [new("land", Attributes: ["kind"])]);
            var mosaic = new VectorFeatureMosaic([source]);
            var session = new HandlerTileAcquisitionSession(
                (request, token) => mosaic.ReadTile(request, token, GeoPackageLayer.GetPolygonRules(Style)),
                Style, mosaic.Bounds, 512, 0, 20, mosaic.ReadFeatures);
            var tiles = await Task.WhenAll(new[] { 31, 32 }.Select(x => Task.Run(() =>
                session.GetVectorTileAsync(new(6, x, 32), default))));
            foreach (var tile in tiles)
            {
                var feature = Assert.ContainsSingle(tile.Features.Features);
                var polygon = Assert.ContainsSingle(feature.Polygons);
                Assert.HasCount(hole ? 2 : 1, polygon.Rings);
                var exterior = polygon.Rings[0].Points;
                Assert.HasCount(hole ? 256 : 4, exterior);
                if (!hole)
                {
                    Assert.AreEqual(-0.25, exterior.Min(p => p.X), 1e-9);
                    Assert.AreEqual(1.25, exterior.Max(p => p.X), 1e-9);
                }
                var original = await new MapIdentifyResult(null!, null, feature).GetFeatureAsync();
                Assert.IsNotNull(original);
                Assert.AreEqual("park", original.Attributes["kind"]);
                var shape = Assert.IsInstanceOfType<MapPolygonGeometry>(original.Geometry);
                var part = Assert.ContainsSingle(shape.Parts);
                Assert.HasCount(257, part.ExteriorRing.Positions);
                Assert.AreEqual(-12, part.ExteriorRing.Positions[0].Longitude, 1e-9);
                Assert.HasCount(hole ? 1 : 0, part.InteriorRings);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void MixedFillsPreservePotentialExtrusionsWithoutTessellatingUnstyledPolygons()
    {
        var rules = GeoPackageLayer.GetPolygonRules("""
            {"layers":[
                {"type":"fill","source-layer":"land","filter":["in","kind","park"]},
                {"type":"fill-extrusion","source-layer":"land","filter":["!in","building","","no"]}
            ]}
            """);
        Assert.AreEqual(GeoPackageLayer.PolygonAction.Skip, rules("land", [new("kind", "boundary"), new("building", "")]));
        Assert.AreEqual(GeoPackageLayer.PolygonAction.Prepare, rules("land", [new("kind", "park"), new("building", "no")]));
        Assert.AreEqual(GeoPackageLayer.PolygonAction.Original, rules("land", [new("kind", "park"), new("building", "yes")]));
        Assert.AreEqual(GeoPackageLayer.PolygonAction.Original, rules("land", [new("kind", "boundary")]));
    }

    [TestMethod]
    public async Task OnlyDiscardPolygonsExcludedByEveryLiteralFillFilter()
    {
        string path = CreatePackage(4326, false);
        try
        {
            var source = GeoPackageSource.Open(path, layers: [new("land", Attributes: ["kind"])]);
            var mosaic = new VectorFeatureMosaic([source]);
            const string forest = """{"type":"fill","source-layer":"land","filter":["in","kind","forest"]}""";
            Assert.AreEqual(0, await Count(forest));
            Assert.AreEqual(1, await Count(forest + """,{"type":"fill","source-layer":"land","filter":["!in","kind","forest",""]}"""));
            Assert.AreEqual(1, await Count(forest + """,{"type":"fill","source-layer":"land","filter":["==",["get","kind"],"park"]}"""));
            Assert.AreEqual(1, await Count(forest + """,{"type":"line","source-layer":"land"}"""));

            async Task<int> Count(string layers)
            {
                var request = new TileRequest(new(6, 32, 32), 512, true, default);
                var rules = GeoPackageLayer.GetPolygonRules($$"""{"version":8,"layers":[{{layers}}]}""");
                await mosaic.ReadTile(request, default, rules);
                return request.Builder!.Build().Features.Length;
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void DisjointPartsAreOmittedButWrappedAndOpenRingsAreNotModified()
    {
        var request = new TileRequest(new(6, 32, 32), 512, true, default);
        var ring = Densify([(20, -1), (21, -1), (21, -2), (20, -2)]);
        Assert.IsTrue(GeoPackagePolygon.Prepare(ring, request, default).IsEmpty);
        ring[1].Longitude = -179;
        Assert.AreEqual<ReadOnlyMemory<BasicGeoposition>>(ring, GeoPackagePolygon.Prepare(ring, request, default));
        ring[1].Longitude = 20;
        ring[^1].Latitude = 0;
        Assert.AreEqual<ReadOnlyMemory<BasicGeoposition>>(ring, GeoPackagePolygon.Prepare(ring, request, default));
    }

    [TestMethod]
    public void SplitClipKeepsTheChannelAndCancellationIsObserved()
    {
        // The two lobes are connected only beyond the right edge of the buffered tile.
        var ring = Densify([(1, -1), (10, -1), (10, -5), (1, -5), (1, -3), (9, -3),
            (9, -2.99), (1, -2.99)]);
        var request = new TileRequest(new(6, 32, 32), 512, true, default);
        var reduced = GeoPackagePolygon.Prepare(ring, request, default).ToArray();
        Assert.AreEqual(10d, reduced.Max(p => p.Longitude));
        Assert.IsTrue(reduced.Any(p => p.Longitude == 9 && p.Latitude == -2.99));
        Assert.IsTrue(reduced.Any(p => p.Longitude == 9 && p.Latitude == -3));
        Assert.Throws<OperationCanceledException>(() => GeoPackagePolygon.Prepare(ring, request, new(true)));
    }

    private static BasicGeoposition[] Densify((double X, double Y)[] corners)
    {
        var result = new BasicGeoposition[corners.Length * 64 + 1];
        for (int i = 0; i < result.Length - 1; i++)
        {
            var a = corners[i / 64];
            var b = corners[(i / 64 + 1) % corners.Length];
            double t = (i % 64) / 64d;
            result[i] = new() { Longitude = a.X + (b.X - a.X) * t, Latitude = a.Y + (b.Y - a.Y) * t };
        }
        result[^1] = result[0];
        return result;
    }

    internal static string CreatePackage(int srs, bool hole)
    {
        string path = Path.GetTempFileName();
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            CREATE TABLE gpkg_contents(table_name, data_type);
            INSERT INTO gpkg_contents VALUES ('land','features');
            CREATE TABLE gpkg_geometry_columns(table_name,column_name,srs_id,geometry_type_name);
            INSERT INTO gpkg_geometry_columns VALUES ('land','shape',$srs,'POLYGON');
            CREATE TABLE land(shape BLOB, kind TEXT);
            INSERT INTO land VALUES ($shape,'park');
            """;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("GP"u8);
        writer.Write((byte)0);
        writer.Write((byte)1);
        writer.Write(srs);
        writer.Write((byte)1);
        writer.Write(3);
        writer.Write(hole ? 2 : 1);
        WriteRing(Densify([(-12, -9), (12, -9), (12, 3), (-12, 3)]));
        if (hole)
            WriteRing(Densify([(-1, -4), (-1, -2), (1, -2), (1, -4)]));
        command.Parameters.AddWithValue("$srs", srs);
        command.Parameters.AddWithValue("$shape", stream.ToArray());
        command.ExecuteNonQuery();
        return path;

        void WriteRing(BasicGeoposition[] positions)
        {
            writer.Write(positions.Length);
            foreach (var p in positions)
            {
                writer.Write(srs == 3857 ? 6378137 * p.Longitude * Math.PI / 180 : p.Longitude);
                writer.Write(srs == 3857 ? 6378137 * Math.Asinh(Math.Tan(p.Latitude * Math.PI / 180)) : p.Latitude);
            }
        }
    }
}
