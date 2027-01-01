using System.Numerics;
using System.Runtime.CompilerServices;

namespace WinUIEx.Maps.Rendering.Gltf;

internal readonly record struct SpzPoint(Vector3 Position, Vector3 Scale, Quaternion Rotation, Vector4 Color);

internal sealed class SpzCloud(
    SpzPoint[] points, bool linearColor, bool antialiased,
    byte[]? harmonics = null, Quaternion tileToModel = default, bool hasExplicitColorSpace = false)
{
    internal SpzPoint[] Points { get; } = points;
    internal bool LinearColor { get; } = linearColor;
    internal bool HasExplicitColorSpace { get; } = hasExplicitColorSpace;
    internal bool Antialiased { get; } = antialiased;
    internal long ByteSize => Points.LongLength * Unsafe.SizeOf<SpzPoint>() + (harmonics?.Length ?? 0);

    // Camera-to-splat vector in tile coordinates. Evaluate the real SH basis in
    // the original model frame, not the frame of the individual ellipsoid.
    internal Vector4 GetColor(int index, Vector3 direction)
    {
        Vector4 color = Points[index].Color;
        if (harmonics is null || direction == Vector3.Zero)
            return Vector4.Max(color, Vector4.Zero);

        int stride = harmonics.Length / Points.Length;
        int offset = index * stride;
        Vector3 d = Vector3.Transform(Vector3.Normalize(direction), tileToModel);
        float x = d.X, y = d.Y, z = d.Z;
        float xx = x * x, yy = y * y, zz = z * z;
        Vector3 rgb = new(color.X, color.Y, color.Z);
        Add(-0.48860251f * y);
        Add(0.48860251f * z);
        Add(-0.48860251f * x);
        if (stride >= 24)
        {
            Add(1.09254843f * x * y);
            Add(-1.09254843f * y * z);
            Add(0.31539157f * (3 * zz - 1));
            Add(-1.09254843f * x * z);
            Add(0.54627422f * (xx - yy));
        }
        if (stride == 45)
        {
            Add(-0.59004359f * y * (3 * xx - yy));
            Add(2.89061144f * x * y * z);
            Add(-0.45704580f * y * (5 * zz - 1));
            Add(0.37317633f * z * (5 * zz - 3));
            Add(-0.45704580f * x * (5 * zz - 1));
            Add(1.44530572f * z * (xx - yy));
            Add(-0.59004359f * x * (xx - 3 * yy));
        }
        return new(Vector3.Max(rgb, Vector3.Zero), color.W);

        void Add(float weight)
        {
            Vector3 coefficient = new(harmonics[offset] - 128, harmonics[offset + 1] - 128, harmonics[offset + 2] - 128);
            rgb += coefficient * (weight / 128);
            offset += 3;
        }
    }
}
