using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;

namespace WinUIEx.Maps.Rendering.Gltf;

internal sealed record MeshTile(MeshPart[] Parts, string Copyright, long ByteSize);

// Add Translation in double precision: it can be an Earth-centered offset in meters.
internal sealed record MeshPart(Vector3[] Positions, Vector2[] TexCoords, int[] Indices, byte[] Image, Vector3 Translation);

internal static partial class MeshDecoder
{
    internal static bool IsMesh(byte[] bytes)
    {
        try
        {
            using var doc = Open(bytes, out _);
            foreach (var mesh in doc.RootElement.GetProperty("meshes").EnumerateArray())
                foreach (var primitive in mesh.GetProperty("primitives").EnumerateArray())
                    if (Integer(primitive, "mode", 4) == 4)
                        return true;
        }
        catch (Exception ex) when (ex is InvalidDataException || InvalidField(ex)) { }
        return false;
    }

    internal static MeshTile Decode(byte[] bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            using var doc = Open(bytes, out var bin);
            JsonElement root = doc.RootElement;
            var asset = root.GetProperty("asset");
            var version = asset.GetProperty("version");
            if (version.GetString() != "2.0")
                throw new InvalidDataException($"Unsupported glTF asset.version {Ogc3DTileTree.FormatIdentifier(version)}. Only 2.0 is supported.");
            if (root.TryGetProperty("extensionsRequired", out var required))
                foreach (var extension in required.EnumerateArray())
                    switch (extension.GetString())
                    {
                        case "KHR_materials_unlit": break;
                        case "KHR_draco_mesh_compression": throw new NotSupportedException("Draco compression is not supported.");
                        default: throw new InvalidDataException($"Unsupported required mesh extension {Ogc3DTileTree.FormatIdentifier(extension)}. Only KHR_materials_unlit is supported.");
                    }

            var buffer = root.GetProperty("buffers")[0];
            int size = buffer.GetProperty("byteLength").GetInt32();
            if (buffer.TryGetProperty("uri", out _) || size <= 0 || size < bin.Length - 3 || size > bin.Length)
                throw new InvalidDataException($"Mesh buffer 0 must be embedded and match the {bin.Length}-byte BIN chunk excluding up to three padding bytes; declared size is {size}.");
            var reader = new Reader(root, bin[..size], token);
            return reader.ReadScene(asset.TryGetProperty("copyright", out var text) ? text.GetString() ?? "" : "");
        }
        catch (Exception ex) when (InvalidField(ex))
        {
            throw new InvalidDataException("Cannot read the glTF mesh. Check required fields, accessor references and buffer ranges.", ex);
        }
    }

    private static bool InvalidField(Exception ex) => ex is JsonException or KeyNotFoundException or InvalidOperationException
        or FormatException or ArgumentOutOfRangeException or IndexOutOfRangeException or OverflowException;

    private static JsonDocument Open(byte[] bytes, out ReadOnlyMemory<byte> bin)
    {
        if (bytes.Length is < 28 or > 32 * 1024 * 1024 || !bytes.AsSpan(0, 4).SequenceEqual("glTF"u8))
            throw new InvalidDataException("Expected a GLB file with a glTF signature and a size between 28 bytes and 32 MiB.");
        if (Int(4) != 2)
            throw new InvalidDataException($"Unsupported GLB version {Int(4)}. Only version 2 is supported.");
        if (Int(8) != bytes.Length)
            throw new InvalidDataException($"GLB header declares {Int(8)} bytes but received {bytes.Length}.");
        int json = Int(12);
        if (json is <= 0 or > 1024 * 1024 || json > bytes.Length - 28 || json % 4 != 0 || Int(16) != 0x4E4F534A)
            throw new InvalidDataException($"Expected a nonempty, four-byte-aligned GLB JSON chunk up to 1 MiB; declared length is {json} bytes.");
        int start = 28 + json;
        if (Int(start - 8) != bytes.Length - start || bytes.Length % 4 != 0 || Int(start - 4) != 0x004E4942)
            throw new InvalidDataException("Expected a four-byte-aligned GLB BIN chunk spanning the remaining bytes after the JSON chunk.");
        bin = bytes.AsMemory(start);
        return JsonDocument.Parse(bytes.AsMemory(20, json));

        int Int(int offset) => BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset));
    }

    private static int Integer(JsonElement obj, string key, int fallback = 0) =>
        obj.TryGetProperty(key, out var value) ? value.GetInt32() : fallback;

    private sealed partial class Reader(JsonElement root, ReadOnlyMemory<byte> bin, CancellationToken token)
    {
        private readonly List<MeshPart> _parts = [];
        private readonly HashSet<int> _visited = [];
        private long _size;

        internal MeshTile ReadScene(string copyright)
        {
            var scene = root.GetProperty("scenes")[Integer(root, "scene")];
            // Compose row-vector transforms locally first, then convert glTF Y-up to tile Z-up.
            Matrix4x4 axes = new(1, 0, 0, 0, 0, 0, 1, 0, 0, -1, 0, 0, 0, 0, 0, 1);
            Visit(scene.GetProperty("nodes"), new Transform(axes, 0, 0, 0), 0);
            if (_parts.Count == 0)
                throw new InvalidDataException("The selected glTF scene contains no mesh primitives.");
            return new(_parts.ToArray(), copyright, _size);
        }

        private void Visit(JsonElement ids, Transform parent, int depth)
        {
            foreach (var id in ids.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                if (depth >= 64 || _visited.Count >= 1024)
                    throw new InvalidDataException("Mesh scenes support at most 64 levels and 1024 nodes.");
                if (!_visited.Add(id.GetInt32()))
                    throw new InvalidDataException($"Mesh node {id.GetInt32()} is referenced more than once. Check for cycles or shared nodes.");
                var node = root.GetProperty("nodes")[id.GetInt32()];
                var model = parent.Child(node);
                if (node.TryGetProperty("skin", out _))
                    throw new InvalidDataException("Skinned meshes are not supported. Export a static mesh.");
                if (node.TryGetProperty("mesh", out var mesh))
                {
                    var primitives = root.GetProperty("meshes")[mesh.GetInt32()].GetProperty("primitives");
                    foreach (var primitive in primitives.EnumerateArray())
                    {
                        token.ThrowIfCancellationRequested();
                        if (_parts.Count >= 128)
                            throw new InvalidDataException("A mesh tile may contain at most 128 primitives.");
                        if (Integer(primitive, "mode", 4) != 4 || primitive.TryGetProperty("targets", out _))
                            throw new InvalidDataException("Mesh primitives must use TRIANGLES (mode 4) without morph targets.");
                        _parts.Add(ReadPart(primitive, model));
                    }
                }
                if (node.TryGetProperty("children", out var children))
                    Visit(children, model, depth + 1);
            }
        }
    }

    private readonly record struct Transform(Matrix4x4 Linear, double X, double Y, double Z)
    {
        internal Transform Child(JsonElement node)
        {
            bool hasScale = node.TryGetProperty("scale", out var scale);
            bool hasRotation = node.TryGetProperty("rotation", out var rotation);
            bool hasTranslation = node.TryGetProperty("translation", out var translation);
            Matrix4x4 local;
            double x = 0, y = 0, z = 0;
            if (node.TryGetProperty("matrix", out var matrix))
            {
                if (hasScale || hasRotation || hasTranslation || matrix.GetArrayLength() != 16)
                    throw new InvalidDataException("Specify either a 16-element mesh node matrix or separate scale, rotation and translation values, not both.");
                local = Matrix4x4.Identity;
                for (int i = 0; i < 12; i++)
                    local[i / 4, i % 4] = matrix[i].GetSingle();
                if (local.M14 != 0 || local.M24 != 0 || local.M34 != 0 || matrix[15].GetDouble() != 1)
                    throw new InvalidDataException("Mesh node matrix must be affine with final row [0, 0, 0, 1].");
                x = matrix[12].GetDouble();
                y = matrix[13].GetDouble();
                z = matrix[14].GetDouble();
            }
            else
            {
                if ((hasScale && scale.GetArrayLength() != 3) || (hasTranslation && translation.GetArrayLength() != 3))
                    throw new InvalidDataException("Mesh node scale and translation must each contain three numbers.");
                local = hasScale ? Matrix4x4.CreateScale(scale[0].GetSingle(), scale[1].GetSingle(), scale[2].GetSingle())
                    : Matrix4x4.Identity;
                if (hasRotation)
                {
                    Quaternion q = new(rotation[0].GetSingle(), rotation[1].GetSingle(), rotation[2].GetSingle(), rotation[3].GetSingle());
                    if (rotation.GetArrayLength() != 4 || MathF.Abs(q.LengthSquared() - 1) > 1e-4f)
                        throw new InvalidDataException("Mesh node rotation must be a four-component unit quaternion.");
                    local *= Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(q));
                }
                if (hasTranslation)
                {
                    x = translation[0].GetDouble();
                    y = translation[1].GetDouble();
                    z = translation[2].GetDouble();
                }
            }
            return new(local * Linear,
                X + x * Linear.M11 + y * Linear.M21 + z * Linear.M31,
                Y + x * Linear.M12 + y * Linear.M22 + z * Linear.M32,
                Z + x * Linear.M13 + y * Linear.M23 + z * Linear.M33);
        }
    }
}
