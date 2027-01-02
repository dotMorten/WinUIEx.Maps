using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Numerics;
using WinUIEx.Maps.Rendering;

namespace WinUIEx.Maps.Tests;

[TestClass]
public sealed class Ogc3DTileSelectionTests
{
    [TestMethod]
    public void NearPlaneRejectsEllipsoidsWhoseTailsCrossTheEye()
    {
        Assert.IsFalse(SplatCamera.InFrontOfNearPlane(15, new Vector3(3, 4, 0)));
        Assert.IsTrue(SplatCamera.InFrontOfNearPlane(17, new Vector3(3, 4, 0)));
        Assert.IsFalse(SplatCamera.InFrontOfNearPlane(-10, Vector3.Zero));
    }

    [TestMethod]
    public void RecreatedSceneDoesNotStartAnotherSort()
    {
        var scene = MapCamera.CreateScene(8.53, 47.37, 18d, 800d, 600d, 45, 55);
        var same = MapCamera.CreateScene(8.53, 47.37, 18d, 800d, 600d, 45, 55);
        Assert.IsTrue(SplatCamera.SameView(scene, same));
        Assert.IsFalse(SplatCamera.SameView(scene, MapCamera.CreateScene(8.53, 47.37, 18d, 800d, 600d, 45, 54)));
    }

    [TestMethod]
    public void RetainedSplatsFollowPitchedCameraAcrossTheAntimeridian()
    {
        var oldScene = MapCamera.CreateScene(179.999, 40, 16d, 800d, 600d, 23, 41);
        var next = MapCamera.CreateScene(-179.999, 40.001, 16.5, 900d, 500d, 65, 53);
        var camera = new SplatCamera(oldScene, 0);
        float depth = (float)MapCamera.GetPerspectiveDistance(600);
        Vector4 projected = Vector4.Transform(new Vector4(400 * depth, 300 * depth, depth, 1),
            camera.ReprojectTo(next));
        Assert.IsTrue(MapCamera.TryProjectLocation(oldScene.Longitude, oldScene.Latitude, next.Longitude,
            next.Latitude, next.Zoom, next.ViewportWidth, next.ViewportHeight, next.Heading, next.Pitch, out var expected));
        Assert.AreEqual(expected.X, projected.X / projected.Z, .01);
        Assert.AreEqual(expected.Y, projected.Y / projected.Z, .01);
    }

    [TestMethod]
    public void LayerExposesManifestRatherThanProviderOptions()
    {
        Assert.AreEqual(typeof(MapLayer), typeof(Ogc3DTilesLayer).BaseType);
        Assert.AreEqual(typeof(Uri), typeof(Ogc3DTilesLayer).GetProperty("Source")!.PropertyType);
        Assert.IsNotNull(typeof(Ogc3DTilesLayer).GetField("SourceProperty"));
        Assert.IsNull(typeof(Ogc3DTilesLayer).GetProperty("RequestQuery"));
        Assert.IsNull(typeof(Ogc3DTilesLayer).GetField("RequestQueryProperty"));
        Assert.AreEqual(typeof(Action<Windows.Web.Http.HttpRequestMessage>),
            typeof(Ogc3DTilesLayer).GetProperty("HttpRequestTransform")!.PropertyType);
        Assert.IsNull(typeof(Ogc3DTilesLayer).GetProperty("GroundElevation"));
        Assert.IsNull(typeof(Ogc3DTilesLayer).GetField("GroundElevationProperty"));
    }

    [TestMethod]
    public void ReservationsAllowAnActiveSetAboveTheSoftTargetWithoutOvercommitting()
    {
        const long mib = 1L << 20;
        long resident = 900 * mib;
        Assert.AreEqual(1, RasterTileManager.TilesetRequestSlots(resident, 100));
        Assert.AreEqual(0, RasterTileManager.TilesetRequestSlots(resident + Ogc3DTileTree.MaxDecodedTileBytes, 101));
        // A smaller completion releases the unused part of its reservation.
        Assert.AreEqual(1, RasterTileManager.TilesetRequestSlots(resident + 10 * mib, 101));
        Assert.AreEqual(8, RasterTileManager.TilesetRequestSlots(512 * mib, 100));
        Assert.AreEqual(1, RasterTileManager.TilesetRequestSlots(512 * mib, 4095));
    }

    [TestMethod]
    public void CoverageOnlyPassKeepsCoarseTilesAndSkipsOptionalChildRequests()
    {
        Uri uri = new("https://example.org/tile.glb");
        Ogc3DTileNode Node(Uri? content, params Ogc3DTileNode[] children) =>
            new(new(uri, null), 0, TileTransform.Identity, default, default, 10, 100, content, children);
        var detail = Node(uri);
        var coarse = Node(uri, detail);
        var uncovered = Node(uri);
        var root = Node(null, coarse, uncovered);
        static bool Visible(Ogc3DTileNode node, out double error)
        {
            error = node.GeometricError;
            return true;
        }
        var selection = new Ogc3DTileSelection();
        Ogc3DTileSelection.Content? Lookup(Ogc3DTileNode node) => node == coarse ? new(null, 1, 2) : null;
        selection.Update(root, Visible, Lookup, 100);
        Assert.AreEqual(1, selection.MissingCoverageCount);
        Assert.AreSequenceEqual(new[] { uncovered, detail }, selection.Missing);
        selection.Update(root, Visible, Lookup, 0);
        Assert.AreSame(uncovered, Assert.ContainsSingle(selection.Missing));
        Assert.AreSame(coarse, Assert.ContainsSingle(selection.Visible));
    }

    [TestMethod]
    public void CoarseCoverageIsNotDroppedWhenTheRootHasNoFallback()
    {
        var root = Ogc3DTileTree.Parse("""
            {"asset":{"version":"1.1"},"geometricError":10,"root":{
              "boundingVolume":{"box":[6378137,0,0,10,0,0,0,10,0,0,0,10]},
              "refine":"REPLACE","geometricError":10,
              "children":[
                {"boundingVolume":{"box":[6378137,0,0,5,0,0,0,5,0,0,0,5]},"geometricError":0,"content":{"uri":"a.glb"}},
                {"boundingVolume":{"box":[6378137,5,0,5,0,0,0,5,0,0,0,5]},"geometricError":0,"content":{"uri":"b.glb"}}
              ]}}
            """u8.ToArray(), new Uri("https://example.org/tileset.json"), null);
        var selection = new Ogc3DTileSelection();
        var camera = new SplatCamera(MapCamera.CreateScene(0, 0, 18d, 800d, 600d), 0);
        selection.Update(root, camera.Visible, _ => new(null, 1, 0), 1);
        Assert.IsTrue(selection.Visible.SetEquals(root.Children));
    }

    [TestMethod]
    public void ReplacementNeedsCompleteCoverageAndBudgetAcrossExternalRoots()
    {
        var root = Ogc3DTileTree.Parse("""
            {"asset":{"version":"1.1"},"geometricError":10,"root":{
              "boundingVolume":{"box":[6378137,0,0,10,0,0,0,10,0,0,0,10]},
              "refine":"REPLACE","geometricError":10,"content":{"uri":"parent.glb"},
              "children":[
                {"boundingVolume":{"box":[6378137,0,0,5,0,0,0,5,0,0,0,5]},"geometricError":0,"content":{"uri":"a.glb"}},
                {"boundingVolume":{"box":[6378137,5,0,5,0,0,0,5,0,0,0,5]},"geometricError":1,"content":{"uri":"other.json"}}
              ]}}
            """u8.ToArray(), new Uri("https://example.org/tileset.json"), null);
        var external = Ogc3DTileTree.Parse("""
            {"asset":{"version":"1.1"},"geometricError":1,"root":{
              "boundingVolume":{"box":[6378137,5,0,5,0,0,0,5,0,0,0,5]},
              "refine":"REPLACE","geometricError":0,"content":{"uri":"b.glb"}}}
            """u8.ToArray(), new Uri("https://example.org/other.json"), root.Children[1]);
        var selection = new Ogc3DTileSelection();
        bool ready = false;
        double screenError = 10;
        bool Intersects(Ogc3DTileNode node, out double error)
        {
            error = screenError;
            return true;
        }
        Ogc3DTileSelection.Content? Lookup(Ogc3DTileNode node) =>
            node == root.Children[1] ? new(external, 0, 0) :
            node == external && !ready ? null : new(null, 1, 0);

        selection.Update(root, Intersects, Lookup, 2);
        Assert.AreSame(root, Assert.ContainsSingle(selection.Visible));
        Assert.AreSame(external, Assert.ContainsSingle(selection.Missing));
        ready = true;
        selection.Update(root, Intersects, Lookup, 1);
        Assert.AreSame(root, Assert.ContainsSingle(selection.Visible));
        selection.Update(root, Intersects, Lookup, 2);
        Assert.IsTrue(selection.Visible.SetEquals(new[] { root.Children[0], external }));
        screenError = 6;
        selection.Update(root, Intersects, Lookup, 2);
        Assert.HasCount(2, selection.Visible);
        screenError = 4;
        selection.Update(root, Intersects, Lookup, 2);
        Assert.AreSame(root, Assert.ContainsSingle(selection.Visible));
    }
}
