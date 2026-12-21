using System.Numerics;

namespace WinUIEx.Maps.Rendering;

internal sealed partial class MapRenderer
{
    private static VectorTileSymbol PrepareProjectedCircle(
        VectorTileSymbol symbol, VisibleTile tile, double viewportWidth, double viewportHeight,
        double heading, double pitch, out double anchorX, out double anchorY, out Vector3 perspective)
    {
        var circle = symbol.IconPaint.Circle!;
        double x = tile.Left + symbol.X * tile.Size - viewportWidth / 2;
        double y = tile.Top + symbol.Y * tile.Size - viewportHeight / 2;
        if (circle.TranslateWithMap)
        {
            x += circle.TranslateX;
            y += circle.TranslateY;
        }
        MapCamera.RotateViewportOffset(x, y, heading, out double rotatedX, out double rotatedY);
        var (sin, cos) = Math.SinCos(MapCamera.NormalizePitch(pitch) * Math.PI / 180);
        double distance = MapCamera.GetPerspectiveDistance(viewportHeight);
        double scale = distance / Math.Max(1, distance - rotatedY * sin);
        double width = symbol.Width * (circle.ScaleWithMap ? scale : 1);
        anchorX = rotatedX * scale;
        anchorY = rotatedY * cos * scale;

        // A local quad offset (u,v) projects to anchor + (horizontal*u + vertical*v)/(1-k*v).
        // Apply viewport translation after projection so it cannot shear the circle.
        double k = circle.AlignWithMap ? width * sin / distance : 0;
        perspective = new((float)(anchorX * k), (float)(anchorY * k), (float)k);
        anchorX += viewportWidth / 2;
        anchorY += viewportHeight / 2;
        if (!circle.TranslateWithMap)
        {
            anchorX += circle.TranslateX;
            anchorY += circle.TranslateY;
        }
        return symbol with { Width = width, Height = circle.AlignWithMap ? width * cos : width };
    }

    private static IconInstance CreateCircleInstance(VectorSymbolPlacement placement, float width, float height)
    {
        var p = placement.CirclePerspective;
        float x = (float)((2 * placement.Left + placement.Width) / width - 1);
        float y = (float)(1 - (2 * placement.Top + placement.Height) / height);
        return new(new((float)(2 * placement.Width / width), 0,
            2 * p.X / width - x * p.Z, (float)(-2 * (placement.Height + p.Y) / height) - y * p.Z),
            new(x, y, 0, p.Z));
    }
}
