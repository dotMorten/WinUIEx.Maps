using System.IO.Compression;
using System.Numerics;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using WinUIEx.Maps.Rendering;

namespace WinUIEx.Maps.Tests;

[TestClass]
public sealed class Ogc3DTileTreeTests
{
    [TestMethod]
    public void UnsupportedVersionReportsObservedAndSupportedVersions()
    {
        byte[] json = Encoding.UTF8.GetBytes(Manifest.Replace("\"1.1\"", "\"2.4\""));
        var error = Assert.ThrowsExactly<InvalidDataException>(() =>
            Ogc3DTileTree.Parse(json, new Uri("https://example.org/tileset.json?key=private"), null));
        StringAssert.Contains(error.Message, "asset.version");
        StringAssert.Contains(error.Message, "2.4");
        StringAssert.Contains(error.Message, "1.0");
        StringAssert.Contains(error.Message, "1.1");
        Assert.IsFalse(error.Message.Contains("private"));
    }

    [TestMethod]
    public void InvalidVersionDoesNotEchoArbitraryPayloads()
    {
        byte[] json = Encoding.UTF8.GetBytes(Manifest.Replace("\"1.1\"", "\"https://example.org/?key=private\""));
        var error = Assert.ThrowsExactly<InvalidDataException>(() =>
            Ogc3DTileTree.Parse(json, new Uri("https://example.org/tileset.json"), null));
        StringAssert.Contains(error.Message, "asset.version");
        Assert.IsFalse(error.Message.Contains("private"));
    }

    private const string Manifest = """
        {
          "asset":{"version":"1.1"},
          "extensionsUsed":["optional_projection"],
          "geometricError":20,
          "root":{
            "refine":"REPLACE",
            "boundingVolume":{"box":[0,0,0,10,0,0,0,10,0,0,0,10]},
            "transform":[0,1,0,0,0,0,1,0,1,0,0,0,6378137.125,0,0,1],
            "extensions":{"optional_projection":{"transform":[0,0,0]}},
            "geometricError":10,
            "children":[{
              "boundingVolume":{"box":[0,0,0,5,0,0,0,5,0,0,0,5]},
              "content":{"uri":"branch/sub/tree.json"},
              "geometricError":5
            }]
          }
        }
        """;

    private const string External = """
        {
          "asset":{"version":"1.1"},
          "extensionsRequired":["3DTILES_content_gltf"],
          "extensions":{"3DTILES_content_gltf":{"extensionsRequired":["KHR_gaussian_splatting"]}},
          "geometricError":5,
          "root":{
            "refine":"REPLACE",
            "boundingVolume":{"box":[0,0,1,1,1,0,1,-1,0,0,0,1]},
            "transform":[0,2,0,0,-3,0,0,0,0,0,4,0,0,0,0.25,1],
            "geometricError":0.5,
            "content":{"uri":"../../mesh.glb"}
          }
        }
        """;

    [TestMethod]
    [DataRow("https://tiles.example.org/maps/tileset.json?revision=1")]
    [DataRow("http://localhost:8000/other/path/scene.json")]
    [DataRow("file:///C:/saved%20tiles/tileset.json")]
    public void ExternalRootComposesDoublePrecisionTransformsAndResolvesLocalLinks(string url)
    {
        Uri source = new(url);
        Ogc3DTileNode root = Ogc3DTileTree.Parse(Encoding.UTF8.GetBytes(Manifest), source, null);
        Assert.IsNull(root.Content);
        Ogc3DTileNode branch = Assert.ContainsSingle(root.Children);
        Assert.AreEqual(new Uri(source, "branch/sub/tree.json"), branch.Content);
        Assert.AreEqual(0.125, branch.Center.Height, 1e-8);

        Ogc3DTileNode tile = Ogc3DTileTree.Parse(Encoding.UTF8.GetBytes(External), branch.Content!, branch);
        Assert.AreEqual(new Uri(source, "mesh.glb"), tile.Content);
        Assert.AreEqual(2, tile.GeometricError, 1e-12);
        Assert.AreEqual(Math.Sqrt(52), tile.Radius, 1e-12);
        Assert.AreEqual(new Vector3(-3, 2, 0), tile.HalfAxisX);
        Assert.AreEqual(new Vector3(3, 2, 0), tile.HalfAxisY);
        Assert.AreEqual(new Vector3(0, 0, 4), tile.HalfAxisZ);
        Assert.AreEqual(4.375, tile.Center.Height, 1e-8);
        Assert.AreEqual(0.375, tile.Locate(Vector3.Zero).Height, 1e-8);
        Assert.AreEqual(tile.Center, tile.Locate(Vector3.UnitZ));
        Assert.AreEqual(new Vector3(-3, 2, 4), Vector3.TransformNormal(Vector3.One, tile.LocalToEnu));
        Assert.IsTrue(tile.Locate(Vector3.UnitX).Latitude > 0);
        Assert.IsTrue(tile.Locate(Vector3.UnitY).Longitude < 0);
    }

    [TestMethod]
    public void ContentlessEcefRootUsesBoxCenterForEnuAxes()
    {
        byte[] json = """
            {"asset":{"version":"1.1"},"geometricError":10,"root":{
              "refine":"REPLACE","geometricError":5,
              "boundingVolume":{"box":[0,6378137,0,2,0,0,0,3,0,0,0,4]}
            }}
            """u8.ToArray();
        Ogc3DTileNode tile = Ogc3DTileTree.Parse(json, new Uri("https://example.org/root.json"), null);
        Assert.IsNull(tile.Content);
        Assert.AreEqual(90, tile.Center.Longitude, 1e-10);
        Assert.IsTrue(Vector3.Distance(new(-2, 0, 0), tile.HalfAxisX) < 1e-6);
        Assert.IsTrue(Vector3.Distance(new(0, 0, 3), tile.HalfAxisY) < 1e-6);
        Assert.IsTrue(Vector3.Distance(new(0, 4, 0), tile.HalfAxisZ) < 1e-6);
    }

    [TestMethod]
    [DataRow("../other/mesh.glb")]
    [DataRow("%2e%2e/other/mesh.glb")]
    [DataRow("https://example.org/mesh.glb")]
    [DataRow("file:///C:/saved/mesh.glb")]
    [DataRow("//host/share/mesh.glb")]
    public void LocalContentMustStayInsideTheTileset(string link)
    {
        byte[] json = Encoding.UTF8.GetBytes(Manifest.Replace("branch/sub/tree.json", link));
        Assert.ThrowsExactly<InvalidDataException>(() =>
            Ogc3DTileTree.Parse(json, new Uri("file:///C:/saved/tileset.json"), null));
    }

    [TestMethod]
    [DataRow("directory")]
    [DataRow("tileset.json")]
    [DataRow("scan.3tz")]
    public async Task LocalResourcesResolveNestedManifestsAndBoundReads(string kind)
    {
        string folder = Directory.CreateTempSubdirectory("3d map ").FullName;
        try
        {
            string source = kind == "directory" ? folder : Path.Combine(folder, kind);
            var files = new Dictionary<string, string>
            {
                ["tileset.json"] = Manifest,
                ["branch/sub/tree.json"] = External,
                ["mesh.glb"] = "glTF",
            };
            if (kind == "scan.3tz")
            {
                using var archive = ZipFile.Open(source, ZipArchiveMode.Create);
                foreach (var file in files)
                {
                    using var stream = archive.CreateEntry(file.Key).Open();
                    stream.Write(Encoding.UTF8.GetBytes(file.Value));
                }
            }
            else
            {
                Directory.CreateDirectory(Path.Combine(folder, "branch", "sub"));
                foreach (var file in files)
                    File.WriteAllText(Path.Combine(folder, file.Key), file.Value);
            }

            using var local = new Ogc3DLocalTiles(new Uri(source));
            Task<byte[]> Read(Uri uri) => local.ReadAsync(uri, 4096, CancellationToken.None);
            var root = Ogc3DTileTree.Parse(await Read(local.Manifest), local.Manifest, null);
            var branch = root.Children[0];
            var child = Ogc3DTileTree.Parse(await Read(branch.Content!), branch.Content!, branch);
            Assert.AreEqual("glTF", Encoding.UTF8.GetString(await Read(child.Content!)));
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                local.ReadAsync(child.Content!, 3, CancellationToken.None));
            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                local.ReadAsync(child.Content!, 4, new CancellationToken(true)));
            var missing = new Uri(local.Manifest, "missing.glb");
            if (kind == "scan.3tz")
                await Assert.ThrowsExactlyAsync<InvalidDataException>(() => Read(missing));
            else
                await Assert.ThrowsExactlyAsync<FileNotFoundException>(() => Read(missing));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [TestMethod]
    public void ExternalCyclesArePathSpecific()
    {
        Uri source = new("https://example.org/tileset.json");
        byte[] json = Encoding.UTF8.GetBytes(Manifest);
        Ogc3DTileNode branch = Ogc3DTileTree.Parse(json, source, null).Children[0];
        Ogc3DTileNode other = Ogc3DTileTree.Parse(json, source, null).Children[0];
        Assert.AreNotSame(branch, other);
        Assert.ThrowsExactly<InvalidDataException>(() => Ogc3DTileTree.Parse(json, source, branch));
    }

    [TestMethod]
    [DataRow("REPLACE", "ADD")]
    [DataRow("extensionsUsed", "extensionsRequired")]
    [DataRow("branch/sub/tree.json", "file:///local.json")]
    [DataRow("6378137.125", "1e999")]
    [DataRow("6378137.125,0,0,1", "0,0,0")]
    public void UnsupportedOrMalformedManifestsFailClosed(string oldText, string newText)
    {
        byte[] json = Encoding.UTF8.GetBytes(Manifest.Replace(oldText, newText));
        Assert.ThrowsExactly<InvalidDataException>(() =>
            Ogc3DTileTree.Parse(json, new Uri("https://example.org/root.json"), null));
    }

    [TestMethod]
    public void Wgs84InverseRecoversNonEquatorialPositionAndEllipsoidHeight()
    {
        // WGS84 45° north, 90° east, 100 m above the ellipsoid.
        Ogc3DLocation location = new TileVector(0, 4517661.58952705, 4487419.11954404).ToGeodetic();
        Assert.AreEqual(45, location.Latitude, 1e-9);
        Assert.AreEqual(90, location.Longitude, 1e-9);
        Assert.AreEqual(100, location.Height, 1e-6);
    }
}
