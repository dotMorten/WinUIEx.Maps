using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using WinUIEx.Maps.Rendering;
using WinUIEx.Maps.Tests.UITestHelpers;

namespace WinUIEx.Maps.Tests;

[TestClass]
public sealed class VectorGlyphRangeDecoderTests
{
    [TestMethod]
    public async Task LocalStyleLoadsRelativeSpriteAndFontStackWithSpaces()
    {
        string directory = Directory.CreateTempSubdirectory("map assets ").FullName;
        try
        {
            string style = Path.Combine(directory, "style.json");
            await File.WriteAllTextAsync(style, """
                {"version":8,"sprite":"icons/pin","glyphs":"fonts/{fontstack}/{range}.pbf",
                 "layers":[{"id":"water","type":"fill","source-layer":"water","paint":{"fill-color":"#2277bb"}}]}
                """);
            string sprite = Path.Combine(directory, "icons", "pin");
            await new MapRenderFrame(new byte[] { 0, 0, 255, 255 }, 1, 1).SavePngAsync(sprite + ".png");
            await File.WriteAllTextAsync(sprite + ".json", """
                {"marker":{"width":1,"height":1,"x":0,"y":0,"pixelRatio":1}}
                """, Encoding.UTF8);
            const string font = "Roboto Regular";
            string fonts = Directory.CreateDirectory(Path.Combine(directory, "fonts", font)).FullName;
            await File.WriteAllBytesAsync(Path.Combine(fonts, "0-255.pbf"),
                FontStack(font, "0-255", Glyph(32, [], 0, 0, 0, 0, 6)));
            string url = new Uri(style).AbsoluteUri;
            var provider = new CustomVectorStyleProvider(url, new CustomRequestHeaders(new Dictionary<string, string>(), url));
            var assets = await provider.GetAssetsAsync(default);
            VectorGlyphKey key = new(font, 32);
            await assets.GlyphAtlas.PrepareAsync(new[] { key }, default);
            Assert.IsTrue(assets.GlyphAtlas.TryGetOrCreateTexture(key, out var glyph, out _));
            Assert.AreEqual(6u, glyph.Advance);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public void DecodesMapboxGlyphMetricsAndBitmap()
    {
        byte[] encoded = FontStack(
            "Roboto-Regular",
            "0-255",
            Glyph(
                65,
                Enumerable.Range(0, 64).Select(value => (byte)value).ToArray(),
                2,
                2,
                -1,
                3,
                4));

        VectorGlyphRange range = VectorGlyphRangeDecoder.Decode(
            encoded,
            "Roboto-Regular",
            0);
        VectorGlyph glyph = range.Glyphs[65];

        Assert.AreEqual(-1, glyph.Left);
        Assert.AreEqual(3, glyph.Top);
        Assert.AreEqual(4u, glyph.Advance);
        Assert.HasCount(64, glyph.Bitmap);
    }

    [TestMethod]
    public void RejectsBitmapThatDoesNotMatchGlyphDimensions()
    {
        byte[] encoded = FontStack(
            "Roboto-Regular",
            "0-255",
            Glyph(65, [1, 2, 3], 2, 2, 0, 2, 4));

        Assert.ThrowsExactly<InvalidDataException>(() =>
            VectorGlyphRangeDecoder.Decode(encoded, "Roboto-Regular", 0));
    }

    [TestMethod]
    public void AcceptsAdvanceOnlyWhitespaceGlyph()
    {
        byte[] encoded = FontStack(
            "Roboto-Regular",
            "0-255",
            Glyph(32, [], 0, 0, 0, 0, 6));

        VectorGlyph glyph = VectorGlyphRangeDecoder.Decode(
            encoded,
            "Roboto-Regular",
            0).Glyphs[32];

        Assert.AreEqual(6u, glyph.Advance);
        Assert.IsEmpty(glyph.Bitmap);
        Assert.AreEqual(0u, glyph.TextureWidth);
    }

    [TestMethod]
    public void GlyphTextureIdentityIncludesFontAndCodePoint()
    {
        long first = VectorGlyphAtlas.CreateTextureId("road", "Roboto-Regular", 65);

        Assert.AreNotEqual(
            first,
            VectorGlyphAtlas.CreateTextureId("road", "Roboto-Medium", 65));
        Assert.AreNotEqual(
            first,
            VectorGlyphAtlas.CreateTextureId("road", "Roboto-Regular", 66));
    }

    [TestMethod]
    public void GlyphAtlasEvictsLeastRecentlyUsedDecodedRangesWithinByteBudget()
    {
        VectorGlyphAtlas atlas = new(
            "road",
            provider: null,
            maximumGlyphRangeBytes: 2_600);
        atlas.AddRangeForTest(CreateRange(0, 1_240));
        atlas.AddRangeForTest(CreateRange(256, 1_240));

        Assert.IsTrue(atlas.TryGetOrCreateTexture(
            new VectorGlyphKey("Test", 1),
            out _,
            out _));

        atlas.AddRangeForTest(CreateRange(512, 1_240));

        Assert.AreEqual(2, atlas.CachedRangeCountForTest);
        Assert.AreEqual(2_552L, atlas.CachedRangeBytesForTest);
        Assert.IsTrue(atlas.TryGetOrCreateTexture(
            new VectorGlyphKey("Test", 1),
            out _,
            out _));
        Assert.IsFalse(atlas.TryGetOrCreateTexture(
            new VectorGlyphKey("Test", 257),
            out _,
            out _));
        Assert.IsTrue(atlas.TryGetOrCreateTexture(
            new VectorGlyphKey("Test", 513),
            out _,
            out _));
    }

    private static VectorGlyphRange CreateRange(int rangeStart, int bitmapLength) =>
        new(
            "Test",
            rangeStart,
            new Dictionary<int, VectorGlyph>
            {
                [rangeStart + 1] = new(
                    rangeStart + 1,
                    new byte[bitmapLength],
                    25,
                    34,
                    0,
                    34,
                    25),
            });

    private static byte[] FontStack(
        string name,
        string range,
        byte[] glyph)
    {
        List<byte> stack = [];
        WriteBytes(stack, 1, Encoding.UTF8.GetBytes(name));
        WriteBytes(stack, 2, Encoding.UTF8.GetBytes(range));
        WriteBytes(stack, 3, glyph);
        List<byte> root = [];
        WriteBytes(root, 1, stack.ToArray());
        return root.ToArray();
    }

    private static byte[] Glyph(
        int id,
        byte[] bitmap,
        uint width,
        uint height,
        int left,
        int top,
        uint advance)
    {
        List<byte> glyph = [];
        WriteVarint(glyph, 1, unchecked((uint)id));
        WriteBytes(glyph, 2, bitmap);
        WriteVarint(glyph, 3, width);
        WriteVarint(glyph, 4, height);
        WriteVarint(glyph, 5, EncodeZigZag(left));
        WriteVarint(glyph, 6, EncodeZigZag(top));
        WriteVarint(glyph, 7, advance);
        return glyph.ToArray();
    }

    private static void WriteBytes(List<byte> destination, int field, byte[] value)
    {
        WriteRawVarint(destination, (ulong)((field << 3) | 2));
        WriteRawVarint(destination, (ulong)value.Length);
        destination.AddRange(value);
    }

    private static void WriteVarint(
        List<byte> destination,
        int field,
        uint value)
    {
        WriteRawVarint(destination, (ulong)(field << 3));
        WriteRawVarint(destination, value);
    }

    private static void WriteRawVarint(List<byte> destination, ulong value)
    {
        while (value >= 0x80)
        {
            destination.Add((byte)(value | 0x80));
            value >>= 7;
        }
        destination.Add((byte)value);
    }

    private static uint EncodeZigZag(int value) =>
        unchecked((uint)((value << 1) ^ (value >> 31)));
}
