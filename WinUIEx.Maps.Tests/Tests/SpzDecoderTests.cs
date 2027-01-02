using System.IO.Compression;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Numerics;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using WinUIEx.Maps.Rendering.Gltf;

namespace WinUIEx.Maps.Tests;

[TestClass]
public sealed class SpzDecoderTests
{
    [TestMethod]
    public void BothDecodersDistinguishGlbContainerVersionFromGltfAssetVersion()
    {
        byte[] glb = SpzFixture.Glb();
        glb[4] = 7;
        foreach (var error in new[]
        {
            Assert.ThrowsExactly<InvalidDataException>(() => MeshDecoder.Decode(glb, default)),
            Assert.ThrowsExactly<InvalidDataException>(() => SpzDecoder.Decode(glb, default)),
        })
        {
            StringAssert.Contains(error.Message, "GLB version 7");
            StringAssert.Contains(error.Message, "version 2");
        }
    }

    [TestMethod]
    public void LegacyBindingMatchesReferenceAndConvertsAxesOnce()
    {
        var cloud = SpzDecoder.Decode(SpzFixture.Glb(), default);
        Assert.AreEqual(2, cloud.Points.Length);
        Assert.IsTrue(cloud.Antialiased);
        Assert.IsFalse(cloud.LinearColor);
        SpzPoint first = cloud.Points[0];
        Assert.AreEqual(new Vector3(1.25f, -2.5f, 0.125f), first.Position);
        Assert.IsLessThan(1e-6f, Vector3.Distance(new(1, 0.36787944f, 0.13533528f), first.Scale));
        Quaternion expected = new(0.82924348f, -0.20756559f, 0.31134841f, 0.41513118f);
        Assert.IsLessThan(1e-6f, (first.Rotation - expected).Length());
        Assert.IsLessThan(1e-6f, Vector4.Distance(new(0.78393856f, 0.21606147f, 0.50368757f, 0.72941176f), first.Color));
        Assert.AreEqual(Quaternion.Identity, cloud.Points[1].Rotation);
        Assert.AreEqual(new Vector3(1.375f, -2.5f, 0.25f), cloud.Points[1].Position);
    }

    [TestMethod]
    public void ExplicitSrgbIsDistinctFromLegacyDefaultWithoutChangingDecodedColors()
    {
        var legacy = SpzDecoder.Decode(SpzFixture.Glb(), default);
        var srgb = SpzDecoder.Decode(SpzFixture.Glb(edit: json => json.Replace(
            SpzFixture.Binding, "\"colorSpace\":\"srgb_rec709_display\"," + SpzFixture.Binding)), default);

        Assert.IsFalse(legacy.HasExplicitColorSpace);
        Assert.IsTrue(srgb.HasExplicitColorSpace);
        Assert.IsFalse(srgb.LinearColor);
        Assert.AreEqual(legacy.Points[0].Color, srgb.Points[0].Color);
    }

    [TestMethod]
    public void DegreeThreeUsesModelDirectionAndAllBandsUnderNestedTransforms()
    {
        byte[] glb = SpzFixture.Glb(SpzFixture.DegreeThree, json => json
            .Replace(SpzFixture.Node, """{"children":[1],"translation":[1,2,3]},{"mesh":0,"scale":[2,2,2]}""")
            .Replace(SpzFixture.Binding, """
                "kernel":"ellipse","projection":"perspective","sortingMethod":"cameraDistance",
                "colorSpace":"lin_rec709_display",
                """ + SpzFixture.Binding));
        var cloud = SpzDecoder.Decode(glb, default);
        Assert.IsTrue(cloud.LinearColor);
        Assert.IsTrue(cloud.HasExplicitColorSpace);
        Assert.AreEqual(new Vector3(3.5f, -3.25f, -3), cloud.Points[0].Position);
        Assert.AreEqual(2f, cloud.Points[0].Scale.X);
        Assert.AreEqual(90L, cloud.ByteSize - SpzDecoder.Decode(SpzFixture.Glb(), default).ByteSize);
        Vector4 dc = cloud.Points[0].Color;
        Vector4 delta = new(0.125f * 0.74635266f, -0.25f * 0.63078313f, 0.5f * 0.48860251f, 0);
        Assert.IsLessThan(1e-6f, Vector4.Distance(dc + delta, cloud.GetColor(0, -4 * Vector3.UnitY)));
        Assert.AreEqual(cloud.Points[1].Color, cloud.GetColor(1, Vector3.UnitY));
    }

    [TestMethod]
    [DataRow("\"version\":\"2.0\"", "\"version\":\"1.0\"")]
    [DataRow("\"mode\":0", "\"mode\":4")]
    [DataRow("\"count\":2", "\"count\":3")]
    [DataRow("\"byteOffset\":4", "\"byteOffset\":2147483647")]
    [DataRow("\"bufferView\":0", "\"bufferView\":1")]
    [DataRow("\"mesh\":0", "\"children\":[0]")]
    [DataRow(SpzFixture.Node, "{\"mesh\":0,\"scale\":[2,3,4]}")]
    [DataRow(SpzFixture.Node, "{\"mesh\":0,\"rotation\":[0,0,0,0]}")]
    [DataRow("\"asset\":", "\"extensionsRequired\":[\"unknown\"],\"asset\":")]
    [DataRow(SpzFixture.Binding, "\"colorSpace\":\"unsupported\"," + SpzFixture.Binding)]
    [DataRow(SpzFixture.Binding, "\"kernel\":\"unsupported\"," + SpzFixture.Binding)]
    [DataRow(SpzFixture.Binding, "\"sortingMethod\":\"depth\"," + SpzFixture.Binding)]
    [DataRow(SpzFixture.Binding, "\"projection\":\"orthographic\"," + SpzFixture.Binding)]
    public void RejectsMalformedOrUnsupportedGlb(string from, string to)
    {
        byte[] glb = SpzFixture.Glb(edit: json => json.Replace(from, to));
        Assert.ThrowsExactly<InvalidDataException>(() => SpzDecoder.Decode(glb, default));
    }

    [TestMethod]
    public void RejectsBadChunksVersionsExpansionAndCancellation()
    {
        byte[] glb = SpzFixture.Glb();
        Assert.ThrowsExactly<OperationCanceledException>(() => SpzDecoder.Decode(glb, new(true)));
        Assert.ThrowsExactly<InvalidDataException>(() => SpzDecoder.Decode(glb[..^4], default));
        glb[16] = 0;
        Assert.ThrowsExactly<InvalidDataException>(() => SpzDecoder.Decode(glb, default));

        foreach (int field in new[] { 0, 4, 8, 12, 13, 14, 15 })
        {
            byte[] spz = SpzFixture.DegreeZero;
            spz[field] = 255;
            Assert.ThrowsExactly<InvalidDataException>(() => SpzDecoder.Decode(SpzFixture.Glb(spz), default));
        }
        byte[] shortBlock = SpzFixture.DegreeZero[..^1];
        byte[] largeBlock = [.. SpzFixture.DegreeZero, .. new byte[1024 * 1024]];
        Assert.ThrowsExactly<InvalidDataException>(() => SpzDecoder.Decode(SpzFixture.Glb(shortBlock), default));
        Assert.ThrowsExactly<InvalidDataException>(() => SpzDecoder.Decode(SpzFixture.Glb(largeBlock), default));
    }

    [TestMethod]
    public async Task OptInRemoteInteroperability()
    {
        if (Environment.GetEnvironmentVariable("WINUIEX_MAPS_TEST_SPZ") != "1")
            Assert.Inconclusive("Set WINUIEX_MAPS_TEST_SPZ=1 to check live GLB samples.");

        const string services = "https://tiles.arcgis.com/tiles/uujCiiEZAflDbdxE/arcgis/rest/services/";
        const string stadium = services + "Denver_Mile_High_Stadium_Drone_3D_Gaussian_Splat/3DTilesServer/";
        const string drone = services + "Zurich_Drone_3D_Gaussian_Splat/3DTilesServer/4647_52463/";
        const string tower = "https://raw.githubusercontent.com/CesiumGS/cesium/main/Specs/Data/Cesium3DTiles/GaussianSplats/tower/0/0.glb";
        using var client = new Windows.Web.Http.HttpClient();
        await Check(stadium + "L6/AJ/s_0_0_0_e_64_64_32.glb", 4753);
        await Check(drone + "L4/PB/s_64_0_0_e_128_128_32.glb", 4985);
        await Check(drone + "L0/PF/s_64_64_24_e_72_72_32.glb", 916);
        await Check(tower, 286868, degreeThree: true);

        async Task Check(string url, int count, bool degreeThree = false)
        {
            var cloud = SpzDecoder.Decode((await client.GetBufferAsync(new Uri(url))).ToArray(), default);
            Assert.AreEqual(count, cloud.Points.Length);
            Assert.AreEqual(!degreeThree, cloud.Antialiased);
            Assert.AreEqual(degreeThree, cloud.GetColor(0, Vector3.UnitX) != cloud.GetColor(0, Vector3.UnitZ));
        }
    }
}

internal static class SpzFixture
{
    // Original two-splat vectors generated and unpacked with Niantic Labs' MIT-licensed
    // spz v2.1.0 (2cf0be04d86b5f9632d9073ccbbe3b1e6a609f31), no coordinate conversion.
    internal static byte[] DegreeZero => Convert.FromHexString(
        "4E4753500300000002000000000C010000140000D8FF00020000160000D8" +
        "FF000400BA45A659805980A6A090809080982C856329000000C0");
    internal static byte[] DegreeThree => Convert.FromHexString(
        "4E4753500300000002000000030C010000140000D8FF00020000160000D8" +
        "FF000400BA45A659805980A6A090809080982C856329000000C080808080" +
        "80C080808080808080808080608080808080808080808080808080808090" +
        "808080808080808080808080808080808080808080808080808080808080" +
        "8080808080808080808080808080808080808080808080808080");

    internal const string Node = """{"mesh":0,"matrix":[1,0,0,0,0,0,-1,0,0,1,0,0,0,0,0,1]}""";
    internal const string Binding = """
        "extensions":{"KHR_gaussian_splatting_compression_spz_2":{"bufferView":0}}
        """;

    internal static byte[] Glb(byte[]? spz = null, Func<string, string>? edit = null)
    {
        using MemoryStream compressed = new();
        using (GZipStream stream = new(compressed, CompressionMode.Compress, leaveOpen: true))
            stream.Write(spz ?? DegreeZero);
        int length = (int)compressed.Length;
        string json = $$$"""
            {"asset":{"version":"2.0"},"scene":0,"scenes":[{"nodes":[0]}],"nodes":[{{{Node}}}],
             "meshes":[{"primitives":[{"mode":0,"attributes":{"POSITION":0,"COLOR_0":1,
                "KHR_gaussian_splatting:SCALE":2,"KHR_gaussian_splatting:ROTATION":3},
                "extensions":{"KHR_gaussian_splatting":{ {{{Binding}}} } } }]}],
             "accessors":[{"count":2,"componentType":5126,"type":"VEC3"},{"count":2,"componentType":5121,"type":"VEC4"},
                          {"count":2,"componentType":5126,"type":"VEC3"},{"count":2,"componentType":5126,"type":"VEC4"}],
             "buffers":[{"byteLength":{{{length + 4}}}}],
             "bufferViews":[{"buffer":0,"byteOffset":4,"byteLength":{{{length}}}}]}
            """;
        json = edit?.Invoke(json) ?? json;
        byte[] text = Encoding.UTF8.GetBytes(json.PadRight((json.Length + 3) & ~3));
        int bin = 4 + ((length + 3) & ~3);
        using MemoryStream glb = new();
        using BinaryWriter writer = new(glb);
        writer.Write("glTF"u8);
        writer.Write(2);
        writer.Write(28 + text.Length + bin);
        writer.Write(text.Length);
        writer.Write("JSON"u8);
        writer.Write(text);
        writer.Write(bin);
        writer.Write("BIN\0"u8);
        writer.Write(0);
        writer.Write(compressed.ToArray());
        glb.SetLength(28 + text.Length + bin);
        return glb.ToArray();
    }
}
