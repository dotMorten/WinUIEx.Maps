using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Text.Json;

namespace WinUIEx.Maps.Rendering.Gltf;

internal static partial class SpzDecoder
{
    private const int MaxPoints = 524_288;

    internal static SpzCloud Decode(byte[] glb, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            return ReadGlb(glb, token);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException
            or FormatException or ArgumentOutOfRangeException or IndexOutOfRangeException or EndOfStreamException)
        {
            throw new InvalidDataException("Cannot read the splat tile. Check the glTF fields and that the compressed SPZ data is complete.", ex);
        }
    }

    private static SpzCloud ReadSpz(byte[] glb, int start, int length, int count, bool? linear,
        Matrix4x4 model, Quaternion rotation, float scale, CancellationToken token)
    {
        using MemoryStream source = new(glb, start, length, writable: false);
        using GZipStream gzip = new(source, CompressionMode.Decompress);
        Span<byte> header = stackalloc byte[16];
        gzip.ReadExactly(header);
        int degree = header[12], fraction = header[13], flags = header[14];
        if (!header[..4].SequenceEqual("NGSP"u8))
            throw new InvalidDataException("Missing NGSP signature in the decompressed SPZ header.");
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
        if (version != 3)
            throw new InvalidDataException($"Unsupported SPZ version {version}. Only version 3 is supported.");
        uint declaredCount = BinaryPrimitives.ReadUInt32LittleEndian(header[8..]);
        if (declaredCount != count)
            throw new InvalidDataException($"SPZ header declares {declaredCount} points but the glTF POSITION accessor declares {count}.");
        if (degree > 3 || fraction > 23 || flags > 1 || header[15] != 0)
            throw new InvalidDataException($"Invalid SPZ header: degree {degree} (max 3), fractional bits {fraction} (max 23), flags {flags} (max 1), reserved byte {header[15]} (expected 0).");

        // v3 is a single gzip member. Check ISIZE as well as reading to EOF:
        // GZipStream can report EOF even when its trailer was truncated.
        int shBytes = checked(count * degree * (degree + 2) * 3);
        int size = checked(count * 20);
        if (BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(start + length - 4)) != header.Length + size + shBytes)
            throw new InvalidDataException($"SPZ gzip trailer does not match the expected {header.Length + size + shBytes} uncompressed bytes. Check for truncation.");
        byte[] data = new byte[size];
        ReadBlock(data);
        byte[]? harmonics = null;
        if (shBytes != 0)
        {
            harmonics = new byte[shBytes];
            ReadBlock(harmonics);
        }
        if (gzip.ReadByte() != -1)
            throw new InvalidDataException("Unexpected trailing SPZ data after the declared points and spherical harmonics.");

        SpzPoint[] points = new SpzPoint[count];
        float unit = 1f / (1 << fraction);
        for (int i = 0; i < count; i++)
        {
            if ((i & 1023) == 0)
                token.ThrowIfCancellationRequested();
            int p = i * 9, c = 10 * count + i * 3, s = c + 3 * count;
            Vector3 position = new(Signed24(p), Signed24(p + 3), Signed24(p + 6));
            position = Vector3.Transform(position * unit, model);
            Vector3 axes = new(Axis(data[s]), Axis(data[s + 1]), Axis(data[s + 2]));
            axes *= scale;
            if (!float.IsFinite(position.LengthSquared()) || !float.IsFinite(axes.LengthSquared()))
                throw new InvalidDataException("SPZ point position or scale is not finite after applying the model transform.");
            Quaternion q = UnpackRotation(BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(count * 16 + i * 4)));
            Vector4 color = new(Dc(data[c]), Dc(data[c + 1]), Dc(data[c + 2]), data[9 * count + i] / 255f);
            points[i] = new(position, axes, rotation * q, color);
        }
        return new(points, linear ?? false, flags == 1, harmonics, Quaternion.Conjugate(rotation),
            hasExplicitColorSpace: linear.HasValue);

        int Signed24(int offset) => (data[offset] << 8 | data[offset + 1] << 16 | data[offset + 2] << 24) >> 8;
        static float Axis(byte value) => MathF.Exp(value / 16f - 10);
        static float Dc(byte value) => 0.5f + (value / 255f - 0.5f) * (0.28209479f / 0.15f);

        void ReadBlock(Span<byte> destination)
        {
            while (!destination.IsEmpty)
            {
                token.ThrowIfCancellationRequested();
                int chunk = Math.Min(destination.Length, 64 * 1024);
                gzip.ReadExactly(destination[..chunk]);
                destination = destination[chunk..];
            }
        }
    }

    private static Quaternion UnpackRotation(uint bits)
    {
        int omitted = (int)(bits >> 30);
        Span<float> components = stackalloc float[4];
        float sum = 0;
        for (int i = 3; i >= 0; i--)
        {
            if (i == omitted)
                continue;
            float value = (bits & 511) * (0.70710678f / 511);
            components[i] = (bits & 512) == 0 ? value : -value;
            sum += value * value;
            bits >>= 10;
        }
        if (sum > 0.755f) // The omitted component is largest, up to quantization error.
            throw new InvalidDataException("Invalid packed SPZ rotation: the omitted quaternion component must be the largest.");
        components[omitted] = MathF.Sqrt(1 - sum);
        return new(components[0], components[1], components[2], components[3]);
    }
}
