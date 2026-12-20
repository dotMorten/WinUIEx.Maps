namespace WinUIEx.Maps.Rendering;

internal static class IdentifyTexture
{
    // Match the linear sampler's texel centers, including both taps across a pattern seam.
    internal static float Sample(byte[] pixels, uint width, uint height, double u, double v,
        int channel = 3, bool wrap = false)
    {
        int w = (int)width, h = (int)height;
        double x = (wrap ? u - Math.Floor(u) : Math.Clamp(u, 0, 1)) * w - 0.5;
        double y = (wrap ? v - Math.Floor(v) : Math.Clamp(v, 0, 1)) * h - 0.5;
        int left = (int)Math.Floor(x), top = (int)Math.Floor(y);
        float dx = (float)(x - left), dy = (float)(y - top);
        int right = left + 1 < w ? left + 1 : wrap ? 0 : w - 1;
        int bottom = top + 1 < h ? top + 1 : wrap ? 0 : h - 1;
        if (left < 0) left = wrap ? w - 1 : 0;
        if (top < 0) top = wrap ? h - 1 : 0;
        float a = pixels[(top * w + left) * 4 + channel];
        float b = pixels[(top * w + right) * 4 + channel];
        float c = pixels[(bottom * w + left) * 4 + channel];
        float d = pixels[(bottom * w + right) * 4 + channel];
        return ((a + (b - a) * dx) * (1 - dy) + (c + (d - c) * dx) * dy) / 255f;
    }
}
