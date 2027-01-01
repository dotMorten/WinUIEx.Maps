using System.Numerics;
using System.Runtime.CompilerServices;
using WinUIEx.Maps.Rendering.Gltf;

namespace WinUIEx.Maps.Rendering;

internal sealed record SplatFrame(SplatInstance[] Instances, bool LinearColor)
{
    private static long _nextId;
    internal long Id { get; } = Interlocked.Increment(ref _nextId);
    internal int Count { get; init; } = Instances.Length;
    internal SplatCamera? Camera { get; init; }
    internal float Contrast { get; init; } = 1;
}

// One sequential producer per tileset. Thread-pool continuations otherwise leave
// large scratch arrays in the shared pool's per-thread caches.
internal sealed class SplatWorkspace
{
    internal SplatInstance[] Instances = [];
    internal ulong[] Keys = [];
    internal SplatInstance[] Sorted = [];

    internal static void Ensure<T>(ref T[] buffer, int count)
    {
        if (buffer.Length < count)
            buffer = GC.AllocateUninitializedArray<T>(
                Math.Min(SplatCamera.MaxPoints, (int)BitOperations.RoundUpToPowerOf2((uint)count)));
    }
}

internal sealed class SplatCamera
{
    internal const int MaxPoints = 600_000;
    private readonly Vector2 _half;
    private readonly float _distance;
    private readonly double _world, _x, _y, _ground;
    private readonly Matrix4x4 _orientation;
    private readonly MapScene _scene;

    internal SplatCamera(MapScene scene, double ground)
    {
        _scene = scene;
        _ground = ground;
        _world = MapCamera.TileSize * Math.Pow(2, scene.Zoom);
        _x = MapCamera.LongitudeToWorldX(scene.Longitude);
        _y = MapCamera.LatitudeToWorldY(scene.Latitude);
        _half = new((float)scene.ViewportWidth / 2, (float)scene.ViewportHeight / 2);
        _distance = (float)MapCamera.GetPerspectiveDistance(scene.ViewportHeight);
        _orientation = Matrix4x4.CreateScale(1, -1, 1) *
            Matrix4x4.CreateRotationZ((float)(-scene.Heading * Math.PI / 180)) *
            Matrix4x4.CreateRotationX((float)(scene.Pitch * Math.PI / 180));
    }

    // Normalization can produce a new scene object with identical camera values
    // on every render wake. Never let submitting a frame start another sort.
    internal static bool SameView(MapScene? a, MapScene b) =>
        ReferenceEquals(a, b) || (a != null && a.Longitude == b.Longitude && a.Latitude == b.Latitude &&
            a.Zoom == b.Zoom && a.Heading == b.Heading && a.Pitch == b.Pitch &&
            a.ViewportWidth == b.ViewportWidth && a.ViewportHeight == b.ViewportHeight);

    // A continuous orbit can outpace every sort. Prefer the closer camera, but
    // never substitute a distant footprint or a different level of detail.
    internal double OrbitError(MapScene current)
    {
        if (_scene.Zoom != current.Zoom || _scene.ViewportWidth != current.ViewportWidth ||
            _scene.ViewportHeight != current.ViewportHeight)
            return double.PositiveInfinity;
        double dx = MapCamera.LongitudeToWorldX(current.Longitude) - _x;
        dx = (dx - Math.Round(dx)) * _world;
        double dy = (MapCamera.LatitudeToWorldY(current.Latitude) - _y) * _world;
        double offset = dx * dx + dy * dy;
        if (offset > _half.LengthSquared())
            return double.PositiveInfinity;
        double heading = MapCamera.ShortestHeadingDelta(_scene.Heading, current.Heading) * Math.PI / 180;
        double pitch = (_scene.Pitch - current.Pitch) * Math.PI / 180;
        return offset / Math.Max(1, _half.LengthSquared()) + heading * heading + pitch * pitch;
    }

    internal Matrix4x4 ReprojectTo(MapScene scene)
    {
        if (SameView(_scene, scene))
            return Matrix4x4.Identity;
        var next = new SplatCamera(scene, _ground);
        double dx = _x - next._x;
        var delta = new Vector3((float)((dx - Math.Round(dx)) * next._world),
            (float)((next._y - _y) * next._world), 0);
        // Lift (screen * depth, depth) back into the old view, then move its
        // camera-relative origin before projecting into the current viewport.
        Matrix4x4 lift = new(
            1 / _distance, 0, 0, 0,
            0, 1 / _distance, 0, 0,
            -_half.X / _distance, -_half.Y / _distance, -1, 0,
            0, 0, _distance, 1);
        Matrix4x4 project = new(
            next._distance, 0, 0, 0,
            0, next._distance, 0, 0,
            -next._half.X, -next._half.Y, -1, 0,
            next._half.X * next._distance, next._half.Y * next._distance, next._distance, 1);
        return lift * Matrix4x4.Transpose(_orientation) * Matrix4x4.CreateScale((float)(next._world / _world))
            * Matrix4x4.CreateTranslation(delta) * next._orientation * project;
    }

    private Vector3 View(Ogc3DLocation location, out float scale)
    {
        scale = (float)(_world / (40075016.68557849 * Math.Cos(location.Latitude * Math.PI / 180)));
        double dx = MapCamera.LongitudeToWorldX(location.Longitude) - _x;
        Vector3 offset = new((float)((dx - Math.Round(dx)) * _world),
            (float)((_y - MapCamera.LatitudeToWorldY(location.Latitude)) * _world),
            (float)((location.Height - _ground) * scale));
        return Vector3.TransformNormal(offset, _orientation);
    }

    internal double Priority(Ogc3DTileNode node)
    {
        var p = View(node.Center, out _);
        double k = _distance / Math.Max(1, _distance - p.Z);
        return (p.X * p.X + p.Y * p.Y) * k * k / Math.Max(1, _half.LengthSquared());
    }

    internal bool Visible(Ogc3DTileNode node, out double error)
    {
        var p = View(node.Center, out float scale);
        Vector3 a = Vector3.TransformNormal(node.HalfAxisX, _orientation) * scale;
        Vector3 b = Vector3.TransformNormal(node.HalfAxisY, _orientation) * scale;
        Vector3 c = Vector3.TransformNormal(node.HalfAxisZ, _orientation) * scale;
        float z = _distance - p.Z;
        float depthRadius = MathF.Abs(a.Z) + MathF.Abs(b.Z) + MathF.Abs(c.Z);
        error = node.GeometricError * scale * _distance / Math.Max(1, z - depthRadius);
        return z + depthRadius > 1 &&
            Inside(new(_distance, 0, _half.X)) && Inside(new(-_distance, 0, _half.X)) &&
            Inside(new(0, _distance, _half.Y)) && Inside(new(0, -_distance, _half.Y));

        // Project all three half axes onto each frustum plane. A bounding sphere
        // for a long, narrow tile can otherwise admit entire offscreen subtrees.
        bool Inside(Vector3 normal) =>
            p.X * normal.X + p.Y * normal.Y - z * normal.Z <=
            MathF.Abs(Vector3.Dot(normal, a)) + MathF.Abs(Vector3.Dot(normal, b)) + MathF.Abs(Vector3.Dot(normal, c));
    }

    internal static bool InFrontOfNearPlane(float depth, Vector3 depthAxes)
    {
        // The perspective derivative diverges for an ellipsoid that straddles
        // the eye. Testing only its center lets a single tail span the viewport.
        float clearance = depth - 1;
        return clearance > 0 && clearance * clearance > 9 * depthAxes.LengthSquared();
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal SplatFrame Project(IEnumerable<(Ogc3DTileNode Node, SpzCloud Cloud)> tiles, CancellationToken token,
        SplatWorkspace workspace)
    {
        var sources = tiles.ToArray();
        int total = sources.Sum(t => t.Cloud.Points.Length);
        int count = Math.Min(total, MaxPoints);
        if (count == 0)
            return new([], false);
        SplatWorkspace.Ensure(ref workspace.Instances, count);
        SplatWorkspace.Ensure(ref workspace.Keys, count);
        int written = ProjectInto(sources, workspace.Instances, workspace.Keys, total, token);
        token.ThrowIfCancellationRequested();
        // Sort compact distance/index pairs, not entire instance records.
        Array.Sort(workspace.Keys, 0, written);
        SplatWorkspace.Ensure(ref workspace.Sorted, written);
        var sorted = workspace.Sorted;
        workspace.Sorted = [];
        for (int i = 0; i < written; i++)
            sorted[i] = workspace.Instances[(int)workspace.Keys[i]];
        // Legacy SPZ primitives omit the display transform. Compress the
        // composited range around mid-gray, never the decoded SH coefficients.
        return new(sorted, sources[0].Cloud.LinearColor)
        {
            Count = written,
            Camera = this,
            Contrast = sources.All(s => !s.Cloud.HasExplicitColorSpace) ? 2f / 3 : 1,
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private int ProjectInto((Ogc3DTileNode Node, SpzCloud Cloud)[] sources, SplatInstance[] instances,
        ulong[] keys, int total, CancellationToken token)
    {
        int written = 0;
        foreach (var (node, cloud) in sources)
        {
            Vector3 origin = View(node.Locate(Vector3.Zero), out float scale);
            Matrix4x4 local = node.LocalToEnu * _orientation * Matrix4x4.CreateScale(scale);
            if (!Matrix4x4.Invert(local, out var inverse))
                continue;
            int length = cloud.Points.Length;
            int samples = total <= MaxPoints ? length : (int)((long)length * MaxPoints / total);
            for (int sample = 0; sample < samples; sample++)
            {
                if ((sample & 1023) == 0)
                    token.ThrowIfCancellationRequested();
                int i = samples == length ? sample : (int)((long)sample * length / samples);
                ref readonly var point = ref cloud.Points[i];
                Vector3 p = origin + Vector3.TransformNormal(point.Position, local);
                p.Z -= _distance;
                if (!(p.Z < -1))
                    continue;
                float perspective = -_distance / p.Z;
                Vector2 center = _half + new Vector2(p.X, p.Y) * perspective;
                var axes = Matrix4x4.CreateScale(point.Scale) * Matrix4x4.CreateFromQuaternion(point.Rotation) * local;
                // Keep the depth derivative as well as the two screen derivatives.
                // A 2D ellipse alone loses the thickness revealed by a camera turn.
                Vector3 z = new(axes.M13, axes.M23, axes.M33);
                if (!InFrontOfNearPlane(-p.Z, z))
                    continue;
                Vector3 x = (new Vector3(axes.M11, axes.M21, axes.M31) - z * (p.X / p.Z)) * perspective;
                Vector3 y = (new Vector3(axes.M12, axes.M22, axes.M32) - z * (p.Y / p.Z)) * perspective;
                float xx = x.LengthSquared(), yy = y.LengthSquared(), xy = Vector3.Dot(x, y);
                const float filter = .3f;
                float a = xx + filter, c = yy + filter;
                float det = a * c - xy * xy;
                if (!(det > 0 && float.IsFinite(det)) ||
                    Math.Abs(center.X - _half.X) > _half.X + 96 + 3 * MathF.Sqrt(a) ||
                    Math.Abs(center.Y - _half.Y) > _half.Y + 96 + 3 * MathF.Sqrt(c))
                    continue;
                Vector4 color = cloud.GetColor(i, Vector3.Normalize(Vector3.TransformNormal(p, inverse)));
                if (!(color.W > 1f / 255))
                    continue;
                Vector3 relativeDepth = z / p.Z;
                instances[written] = new(center, new Vector4(xx, xy, yy, cloud.Antialiased ? -filter : filter),
                    color, new Vector4(Vector3.Dot(x, relativeDepth), Vector3.Dot(y, relativeDepth),
                        relativeDepth.LengthSquared(), -p.Z));
                keys[written] = ((ulong)~BitConverter.SingleToUInt32Bits(p.LengthSquared()) << 32) | (uint)written;
                written++;
            }
        }
        return written;
    }
}

internal sealed partial class MapRenderer
{
    private readonly Dictionary<long, SplatFrame> _splatFrames = [];

    // Return only storage no longer visible to the renderer. Draw and exchange
    // both hold RenderLock, and GPU uploads copy the data before releasing it.
    internal async Task<SplatInstance[]> PublishSplatsAsync(long id, MapScene scene, SplatFrame frame, CancellationToken token)
    {
        int epoch = Volatile.Read(ref _deviceEpoch);
        await _pendingRasterUploadCapacity.WaitAsync(token);
        try
        {
            SplatInstance[] retired;
            lock (RenderLock)
            {
                if (token.IsCancellationRequested || epoch != _deviceEpoch || _scene is not { } current ||
                    !_layerRenderPlan.Any(l => l.RuntimeId == id && l.IsVisible && l.Opacity > 0))
                    return frame.Instances;
                var displayed = _splatFrames.GetValueOrDefault(id);
                if (!SplatCamera.SameView(current, scene))
                {
                    if (frame.Camera is not { } camera || frame.Count == 0 ||
                        (scene.Heading == current.Heading && scene.Pitch == current.Pitch))
                        return frame.Instances;
                    double error = camera.OrbitError(current);
                    double previous = displayed?.Camera?.OrbitError(current) ?? double.PositiveInfinity;
                    bool useFrame = error < previous;
                    Diagnostics.MapControlEventSource.Log.Ogc3DOrbitFrame(frame.Count, useFrame);
                    if (!useFrame)
                        return frame.Instances;
                }
                retired = displayed?.Instances ?? [];
                _splatFrames[id] = frame;
            }
            RequestRender();
            return retired;
        }
        finally { _pendingRasterUploadCapacity.Release(); }
    }
}
