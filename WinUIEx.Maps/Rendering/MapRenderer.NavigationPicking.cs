using System.Numerics;

namespace WinUIEx.Maps.Rendering;

internal sealed partial class MapRenderer
{
    private readonly record struct PickFrame(MeshFrame? Mesh, SplatFrame? Splats);
    private volatile PickFrame[] _pickFrames = [];

    private void UpdatePickFrames()
    {
        _pickFrames = _meshFrames.Count == 0 && _splatFrames.Count == 0 ? [] : _layerRenderPlan.Reverse()
            .Where(l => l.Kind == LayerRenderKind.Ogc3DTiles && l.IsVisible && l.Opacity > 0)
            .Select(l => new PickFrame(_meshFrames.GetValueOrDefault(l.RuntimeId),
                _splatFrames.GetValueOrDefault(l.RuntimeId))).ToArray();
    }

    internal NavigationAnchor? PickNavigationAnchor(double x, double y, double viewportHeight)
    {
        // Only read immutable CPU geometry. GPU buffers may be retired concurrently.
        var frames = _pickFrames;
        if (frames.Length == 0 || Volatile.Read(ref _scene) is not { } scene)
            return null;

        double zoom = scene.Zoom, heading = scene.Heading, pitch = scene.Pitch;
        int tested = 0;
        double world = MapCamera.TileSize * Math.Pow(2, zoom);
        double distance = MapCamera.GetPerspectiveDistance(viewportHeight);
        var (sin, cos) = Math.SinCos(pitch * Math.PI / 180);
        MapCamera.RotateViewportOffset(0, distance * sin, -heading, out double eyeX, out double eyeY);
        MapCamera.RotateViewportOffset(x, y * cos - distance * sin, -heading, out double rayX, out double rayY);
        double eyeZ = distance * cos, rayZ = -y * sin - eyeZ;
        double originX = MapCamera.LongitudeToWorldX(scene.Longitude) + eyeX / world;
        double originY = MapCamera.LatitudeToWorldY(scene.Latitude) + eyeY / world;
        double verticalScale = world * NavigationAnchor.Relief(zoom);
        Vector3 direction = new((float)(rayX / world), (float)(rayY / world),
            verticalScale > 0 ? (float)(rayZ / verticalScale) : 0);
        float near = (float)(1 / distance);
        foreach (var layer in frames)
        {
            if (layer.Splats is { Count: > 0 } splats)
            {
                // The producer reuses retired arrays. Never wait on the GPU or hold RenderLock here.
                lock (splats)
                {
                    if (splats.Retired)
                        continue;
                    float depth = PickSplatDepth(splats, scene,
                        new((float)(x + scene.ViewportWidth / 2), (float)(y + viewportHeight / 2)));
                    if (depth > 0)
                        return Anchor(depth / distance, world, false);
                }
            }
            if (layer.Mesh is not { } frame || verticalScale == 0)
                continue;
            float closest = float.PositiveInfinity;
            // Higher detail passes overwrite their ancestors, even when a
            // coarse approximation happens to be closer to the camera.
            for (int i = frame.DrawOrder.Length - 1; i >= 0; i--)
            {
                var surface = frame.DrawOrder[i];
                double dx = originX - surface.X;
                Vector3 origin = new((float)(dx - Math.Round(dx)), (float)(originY - surface.Y),
                    (float)(eyeZ / verticalScale - (surface.Height - frame.Ground) / surface.MetersPerWorld));
                IntersectSurface(surface, origin, direction, near, ref closest, ref tested);
                if (float.IsFinite(closest) && frame.DepthResets?.Contains(i) == true)
                    break;
            }
            if (float.IsFinite(closest))
            {
                Diagnostics.MapControlEventSource.Log.Ogc3DMeshPick(tested, 1);
                return Anchor(closest, verticalScale, true);
            }
        }
        if (frames.Any(f => f.Mesh != null))
            Diagnostics.MapControlEventSource.Log.Ogc3DMeshPick(tested, 0);
        return null;

        NavigationAnchor Anchor(double t, double scale, bool fadeRelief) => new(
            new(MapCamera.WorldXToLongitude(originX + t * rayX / world),
                MapCamera.WorldYToLatitude(originY + t * rayY / world)),
            (eyeZ + t * rayZ) / scale, fadeRelief);
    }

    private static float PickSplatDepth(SplatFrame frame, MapScene scene, Vector2 pointer)
    {
        Matrix4x4 transform = frame.Camera?.ReprojectTo(scene) ?? Matrix4x4.Identity;
        bool reproject = !transform.IsIdentity;
        float radius = (float)(.2 * Math.Min(scene.ViewportWidth, scene.ViewportHeight));
        float remaining = 1, bestWeight = 0, depth = 0;
        int tested = 0;
        // Walk the actual draw order front-to-back. Stop at median opacity so
        // wispy foreground tails don't steal the pivot from a solid roof.
        for (int i = frame.Count - 1; i >= 0; i--)
        {
            ref readonly var s = ref frame.Instances[i];
            float z = s.Depth.W;
            if (!(z > 1))
                continue;
            Vector2 center = s.Center;
            float xx = s.Screen.X, xy = s.Screen.Y, yy = s.Screen.Z;
            if (reproject)
            {
                Vector3 p = Vector3.Transform(new Vector3(center * z, z), transform);
                if (!(p.Z > 1))
                    continue;
                center = new Vector2(p.X, p.Y) / p.Z;
                if (Vector2.DistanceSquared(pointer, center) > 9 * radius * radius)
                    continue;

                // Same perspective Jacobian and near-plane rejection as MapSplatShaders.Vertex.
                Vector3 dz = p - transform.Translation;
                Vector3 jz = new(z * transform.M13, z * transform.M23, dz.Z);
                Vector3 cx = new(xx, xy, s.Depth.X), cy = new(xy, yy, s.Depth.Y);
                Vector3 cz = new(s.Depth.X, s.Depth.Y, s.Depth.Z);
                Vector3 Covariance(Vector3 v) => cx * v.X + cy * v.Y + cz * v.Z;
                if ((p.Z - 1) * (p.Z - 1) <= 9 * Vector3.Dot(jz, Covariance(jz)))
                    continue;
                Vector3 jx = (new Vector3(z * transform.M11, z * transform.M21, dz.X) - center.X * jz) / p.Z;
                Vector3 jy = (new Vector3(z * transform.M12, z * transform.M22, dz.Y) - center.Y * jz) / p.Z;
                Vector3 projected = Covariance(jx);
                xx = Vector3.Dot(jx, projected);
                xy = Vector3.Dot(jy, projected);
                yy = Vector3.Dot(jy, Covariance(jy));
                z = p.Z;
            }

            float filter = MathF.Abs(s.Screen.W);
            Vector2 d = pointer - center;
            if (d.X * d.X > 9 * (xx + filter) || d.Y * d.Y > 9 * (yy + filter))
                continue;
            tested++;
            float unfiltered = xx * yy - xy * xy;
            xx += filter;
            yy += filter;
            float det = xx * yy - xy * xy;
            float major = .5f * (xx + yy + MathF.Sqrt((xx - yy) * (xx - yy) + 4 * xy * xy));
            if (!(xx > 0 && det > 0 && major <= radius * radius && major <= 128 * MathF.Sqrt(det)))
                continue;
            float sigma2 = (yy * d.X * d.X - 2 * xy * d.X * d.Y + xx * d.Y * d.Y) / det;
            if (!(sigma2 <= 9))
                continue;
            float alpha = Math.Clamp(s.Color.W, 0, 1) * MathF.Exp(-.5f * sigma2);
            if (s.Screen.W < 0)
                alpha *= MathF.Sqrt(Math.Clamp(unfiltered / det, 0, 1));
            float weight = remaining * alpha;
            remaining -= weight;
            if (remaining <= .5f)
            {
                depth = z;
                break;
            }
            if (weight > bestWeight)
            {
                depth = z;
                bestWeight = weight;
            }
        }
        if (remaining > .9f)
            depth = 0;
        Diagnostics.MapControlEventSource.Log.Ogc3DSplatPick(tested, depth > 0 ? 1 : 0);
        return depth;
    }

    private static void IntersectSurface(MeshSurface surface, Vector3 origin, Vector3 direction,
        float near, ref float closest, ref int tested)
    {
        float enter = near, exit = closest;
        for (int axis = 0; axis < 3; axis++)
        {
            float min = surface.Minimum[axis] - origin[axis];
            float max = surface.Maximum[axis] - origin[axis];
            if (direction[axis] == 0)
            {
                if (min > 0 || max < 0)
                    return;
                continue;
            }
            float a = min / direction[axis], b = max / direction[axis];
            enter = Math.Max(enter, Math.Min(a, b));
            exit = Math.Min(exit, Math.Max(a, b));
            if (enter > exit)
                return;
        }

        var vertices = surface.Vertices;
        var indices = surface.Indices;
        tested += indices.Length / 3;
        for (int i = 0; i < indices.Length; i += 3)
        {
            Vector3 a = vertices[indices[i]].Position;
            Vector3 ab = vertices[indices[i + 1]].Position - a;
            Vector3 ac = vertices[indices[i + 2]].Position - a;
            Vector3 p = Vector3.Cross(direction, ac);
            float det = Vector3.Dot(ab, p);
            if (det == 0)
                continue;
            Vector3 fromA = origin - a;
            float u = Vector3.Dot(fromA, p) / det;
            if (u < 0 || u > 1)
                continue;
            Vector3 q = Vector3.Cross(fromA, ab);
            float v = Vector3.Dot(direction, q) / det;
            if (v < 0 || u + v > 1)
                continue;
            float t = Vector3.Dot(ac, q) / det;
            if (t >= near && t < closest)
                closest = t;
        }
    }
}
