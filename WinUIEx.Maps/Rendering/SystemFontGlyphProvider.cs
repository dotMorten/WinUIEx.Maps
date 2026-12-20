using Windows.Win32;
using Windows.Win32.Graphics.Gdi;

namespace WinUIEx.Maps.Rendering;

// Inline styles have no glyph endpoint. Rasterize on workers into the same 24-pixel
// signed-distance format as downloaded glyph ranges, so collision and line layout are shared.
internal sealed class SystemFontGlyphProvider : IVectorGlyphProvider
{
    private readonly VectorGlyphRangeRequests _ranges = new((key, token) =>
        Task.Run(() => CreateRange(key), token));

    public Task<VectorGlyphRange> GetRangeAsync(string fontStack, int rangeStart, CancellationToken token) =>
        _ranges.GetAsync(new(fontStack, rangeStart), token);

    private static VectorGlyphRange CreateRange(VectorGlyphRangeKey key)
    {
        Dictionary<int, VectorGlyph> glyphs = [];
        if (key.RangeStart > char.MaxValue)
            return new(key.FontStack, key.RangeStart, glyphs);

        string family = key.FontStack.Split(',', 2)[0].Trim();
        LOGFONTW description = new()
        {
            lfHeight = -24,
            lfWeight = 600,
            lfCharSet = FONT_CHARSET.DEFAULT_CHARSET,
            lfOutPrecision = FONT_OUTPUT_PRECISION.OUT_TT_PRECIS,
            lfQuality = FONT_QUALITY.ANTIALIASED_QUALITY,
            lfFaceName = family.Length < 32 ? family : family[..31],
        };
        using var font = PInvoke.CreateFontIndirect(description);
        if (font.IsInvalid)
            throw new InvalidOperationException("Could not create the label font.");
        var dc = PInvoke.CreateCompatibleDC(default);
        if (dc.IsNull)
            throw new InvalidOperationException("Could not create the label font context.");
        try
        {
            var previous = PInvoke.SelectObject(dc, new HGDIOBJ(font.DangerousGetHandle()));
            if (previous.IsNull)
                throw new InvalidOperationException("Could not select the label font.");
            try
            {
                MAT2 identity = new() { eM11 = new() { value = 1 }, eM22 = new() { value = 1 } };
                Span<byte> coverage = stackalloc byte[64 * 64];
                for (int id = key.RangeStart; id < key.RangeStart + 256; id++)
                {
                    if (char.IsControl((char)id) || char.IsSurrogate((char)id))
                        continue;
                    uint bytes = PInvoke.GetGlyphOutline(dc, (uint)id, GET_GLYPH_OUTLINE_FORMAT.GGO_GRAY8_BITMAP,
                        out var m, coverage, identity);
                    if (bytes == uint.MaxValue || m.gmCellIncX < 0)
                        continue;
                    uint width = m.gmBlackBoxX, height = m.gmBlackBoxY;
                    byte[] bitmap = bytes == 0 ? [] : CreateDistanceField(coverage[..(int)bytes], (int)width, (int)height);
                    glyphs.Add(id, new(id, bitmap, width, height,
                        m.gmptGlyphOrigin.X, m.gmptGlyphOrigin.Y, (uint)m.gmCellIncX));
                }
            }
            finally
            {
                PInvoke.SelectObject(dc, previous);
            }
        }
        finally
        {
            PInvoke.DeleteDC(dc);
        }
        return new(key.FontStack, key.RangeStart, glyphs);
    }

    private static byte[] CreateDistanceField(ReadOnlySpan<byte> coverage, int width, int height)
    {
        const int pad = (int)VectorGlyph.SdfBuffer;
        int stride = (width + 3) & ~3;
        int pitch = width + 2 * pad;
        byte[] result = new byte[pitch * (height + 2 * pad)];
        // GDI gray coverage ranges from 0 to 64. Propagate the nearest ink edge
        // into the halo; the shader places the outline at 0.75 with an 8 px spread.
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int alpha = coverage[y * stride + x];
            if (alpha == 0)
                continue;
            int center = (y + pad) * pitch + x + pad;
            for (int dy = -pad; dy <= pad; dy++)
            for (int dx = -pad; dx <= pad; dx++)
            {
                int index = center + dy * pitch + dx;
                float distance = MathF.Sqrt(dx * dx + dy * dy) + 0.5f - alpha / 64f;
                result[index] = Math.Max(result[index], (byte)(255 * (0.75f - distance / 8)));
            }
        }
        return result;
    }
}
