using System.Numerics;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using WinUIEx.Maps.Rendering.Gltf;

namespace WinUIEx.Maps.Tests;

[TestClass]
public sealed class MeshDecoderTests
{
    [TestMethod]
    public void DecodesInterleavedTrianglesAndPreservesEarthCenteredTranslation()
    {
        var bytes = Glb();
        Assert.IsTrue(MeshDecoder.IsMesh(bytes));
        Assert.IsFalse(MeshDecoder.IsMesh(SpzFixture.Glb()));
        var tile = MeshDecoder.Decode(bytes, default);
        var part = tile.Parts.Single();
        Assert.AreEqual("Provider", tile.Copyright);
        Assert.AreEqual(3 * 20L + 3 * 4L + Png.Length, tile.ByteSize);
        CollectionAssert.AreEqual(Png, part.Image);
        CollectionAssert.AreEqual(new[] { 0, 2, 1 }, part.Indices);
        CollectionAssert.AreEqual(new[] { Vector2.Zero, Vector2.UnitX, new Vector2(32768f / 65535, 1) }, part.TexCoords);
        Assert.AreEqual(new Vector3(6378137, -3, 2), part.Translation);
        Assert.AreEqual(new Vector3(0.125f, 0, 0), part.Positions[0]);
        Assert.AreEqual(new Vector3(-1.875f, 0, 0), part.Positions[1]);
        Assert.AreEqual(new Vector3(0.125f, -4, -3), part.Positions[2]);
    }

    [TestMethod]
    public void RejectsRequiredDracoButUsesFallbackBuffersForOptionalDraco()
    {
        const string draco = "KHR_draco_mesh_compression";
        byte[] required = Glb(json => json.Replace("\"asset\":", $"\"extensionsRequired\":[\"{draco}\"],\"asset\":"));
        Assert.ThrowsExactly<NotSupportedException>(() => MeshDecoder.Decode(required, default));

        byte[] optional = Glb(json => json
            .Replace("\"asset\":", $"\"extensionsUsed\":[\"{draco}\"],\"asset\":")
            .Replace("\"material\":0", """
                "material":0,"extensions":{"KHR_draco_mesh_compression":{"bufferView":3,"attributes":{"POSITION":0,"TEXCOORD_0":1}}}
                """));
        var part = MeshDecoder.Decode(optional, default).Parts.Single();
        CollectionAssert.AreEqual(new[] { 0, 2, 1 }, part.Indices);
        Assert.AreEqual(new Vector3(-1.875f, 0, 0), part.Positions[1]);
    }

    [TestMethod]
    public void SupportsInstancedMeshAndUnindexedTriangles()
    {
        var bytes = Glb(json => json.Replace("\"indices\":2,", "").Replace("\"children\":[1]", "\"mesh\":0,\"children\":[1]"));
        var tile = MeshDecoder.Decode(bytes, default);
        Assert.AreEqual(2, tile.Parts.Length);
        CollectionAssert.AreEqual(new[] { 0, 1, 2 }, tile.Parts[0].Indices);
        Assert.AreEqual(new Vector3(1.125f, 0, 0), tile.Parts[0].Positions[1]);
        Assert.AreEqual(new Vector3(-1.875f, 0, 0), tile.Parts[1].Positions[1]);
    }

    [TestMethod]
    [DataRow("\"asset\":", "\"extensionsRequired\":[\"unknown\"],\"asset\":")]
    [DataRow("\"children\":[1]", "\"children\":[0]")]
    [DataRow("\"byteStride\":16", "\"byteStride\":8")]
    [DataRow("\"byteOffset\":12", "\"byteOffset\":2147483647")]
    [DataRow("\"byteLength\":48", "\"byteLength\":47")]
    [DataRow("\"count\":3", "\"count\":2147483647")]
    [DataRow("\"normalized\":true", "\"normalized\":false")]
    [DataRow("\"mimeType\":\"image/png\"", "\"mimeType\":\"image/jpeg\"")]
    [DataRow("\"bufferView\":2", "\"uri\":\"external.png\"")]
    [DataRow("\"mesh\":0", "\"mesh\":0,\"translation\":[1e100,0,0]")]
    public void RejectsInvalidOrUnsupportedContent(string from, string to)
    {
        var bytes = Glb(json => json.Replace(from, to));
        Assert.ThrowsExactly<InvalidDataException>(() => MeshDecoder.Decode(bytes, default));
    }

    [TestMethod]
    public void RejectsTruncatedChunksAndOutOfRangeIndicesAndHonorsCancellation()
    {
        var bytes = Glb();
        Assert.ThrowsExactly<OperationCanceledException>(() => MeshDecoder.Decode(bytes, new(true)));
        Assert.IsFalse(MeshDecoder.IsMesh(bytes[..^4]));
        Assert.ThrowsExactly<InvalidDataException>(() => MeshDecoder.Decode(bytes[..^4], default));
        bytes[28 + BitConverter.ToInt32(bytes, 12) + 48] = 3;
        Assert.ThrowsExactly<InvalidDataException>(() => MeshDecoder.Decode(bytes, default));
    }

    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGP4z8DwHwAFAAH/iZk9HQAAAABJRU5ErkJggg==");

    // Opaque red, facing +Z in tile coordinates, with its centroid at the origin.
    internal static byte[] CenteredGlb() => Glb(centered: true);

    private static byte[] Glb(Func<string, string>? edit = null, bool centered = false)
    {
        string nodes = centered ? """{"mesh":0}""" : """
            {"matrix":[1,0,0,0,0,1,0,0,0,0,1,0,6378137.125,2,3,1],"children":[1]},
            {"mesh":0,"scale":[2,3,4],"rotation":[0,0,1,0]}
            """;
        string bounds = centered ? "\"min\":[-10,0,-10],\"max\":[10,0,5]" : "\"min\":[0,0,0],\"max\":[1,1,1]";
        string json = $$$"""
            {"asset":{"version":"2.0","copyright":"Provider"},"scenes":[{"nodes":[0]}],
             "nodes":[{{{nodes}}}],
             "meshes":[{"primitives":[{"attributes":{"POSITION":0,"TEXCOORD_0":1},"indices":2,"material":0}]}],
             "materials":[{"pbrMetallicRoughness":{"baseColorTexture":{"index":0} }}],
             "textures":[{"source":0}],"images":[{"bufferView":2,"mimeType":"image/png"}],
             "accessors":[{"bufferView":0,"componentType":5126,"type":"VEC3","count":3,{{{bounds}}}},
                          {"bufferView":0,"componentType":5123,"type":"VEC2","normalized":true,"byteOffset":12,"count":3},
                          {"bufferView":1,"componentType":5123,"type":"SCALAR","count":3}],
             "buffers":[{"byteLength":{{{56 + Png.Length}}}}],
             "bufferViews":[{"buffer":0,"byteStride":16,"byteLength":48},
                            {"buffer":0,"byteOffset":48,"byteLength":6},
                            {"buffer":0,"byteOffset":56,"byteLength":{{{Png.Length}}}}]}
            """;
        json = edit?.Invoke(json) ?? json;
        byte[] text = Encoding.UTF8.GetBytes(json.PadRight((json.Length + 3) & ~3));
        int bin = (56 + Png.Length + 3) & ~3;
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
        if (centered)
        {
            Vertex(-10, 0, 5, 0, 0);
            Vertex(0, 0, -10, 32768, 65535);
            Vertex(10, 0, 5, 65535, 0);
        }
        else
        {
            Vertex(0, 0, 0, 0, 0);
            Vertex(1, 0, 0, 65535, 0);
            Vertex(0, 1, 1, 32768, 65535);
        }
        writer.Write((ushort)0);
        writer.Write((ushort)2);
        writer.Write((ushort)1);
        writer.Write((ushort)0);
        writer.Write(Png);
        glb.SetLength(28 + text.Length + bin);
        return glb.ToArray();

        void Vertex(float x, float y, float z, ushort u, ushort v)
        {
            writer.Write(x);
            writer.Write(y);
            writer.Write(z);
            writer.Write(u);
            writer.Write(v);
        }
    }
}
