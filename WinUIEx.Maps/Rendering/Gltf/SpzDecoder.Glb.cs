using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;

namespace WinUIEx.Maps.Rendering.Gltf;

internal static partial class SpzDecoder
{
    private const string Gaussian = "KHR_gaussian_splatting";
    private const string Compression = "KHR_gaussian_splatting_compression_spz_2";

    private static SpzCloud ReadGlb(byte[] glb, CancellationToken token)
    {
        if (glb.Length is < 28 or > 32 * 1024 * 1024 || !glb.AsSpan(0, 4).SequenceEqual("glTF"u8) ||
            Int(4) != 2 || Int(8) != glb.Length)
            throw new InvalidDataException();
        int jsonLength = Int(12);
        if (jsonLength is <= 0 or > 1024 * 1024 || jsonLength > glb.Length - 28 ||
            jsonLength % 4 != 0 || Int(16) != 0x4E4F534A)
            throw new InvalidDataException();
        int bin = 28 + jsonLength;
        int binLength = Int(bin - 8);
        if (binLength != glb.Length - bin || binLength % 4 != 0 || Int(bin - 4) != 0x004E4942)
            throw new InvalidDataException();

        using JsonDocument doc = JsonDocument.Parse(glb.AsMemory(20, jsonLength));
        JsonElement root = doc.RootElement;
        if (root.GetProperty("asset").GetProperty("version").GetString() != "2.0")
            throw new InvalidDataException();
        if (root.TryGetProperty("extensionsRequired", out var required))
        {
            foreach (var extension in required.EnumerateArray())
                if (extension.GetString() is not (Gaussian or Compression or "KHR_materials_unlit"))
                    throw new InvalidDataException();
        }

        (int mesh, Matrix4x4 model) = ReadScene(root);
        JsonElement primitives = root.GetProperty("meshes")[mesh].GetProperty("primitives");
        if (primitives.GetArrayLength() != 1 || primitives[0].GetProperty("mode").GetInt32() != 0 ||
            primitives[0].TryGetProperty("indices", out _) || primitives[0].TryGetProperty("targets", out _))
            throw new InvalidDataException();
        JsonElement primitive = primitives[0];
        JsonElement attributes = primitive.GetProperty("attributes");
        JsonElement accessors = root.GetProperty("accessors");
        int count = accessors[attributes.GetProperty("POSITION").GetInt32()].GetProperty("count").GetInt32();
        if (count is <= 0 or > MaxPoints || !attributes.TryGetProperty(Gaussian + ":ROTATION", out _) ||
            !attributes.TryGetProperty(Gaussian + ":SCALE", out _) || !attributes.TryGetProperty("COLOR_0", out _))
            throw new InvalidDataException();
        int attributeCount = 0;
        foreach (JsonProperty attribute in attributes.EnumerateObject())
        {
            if (++attributeCount > 32)
                throw new InvalidDataException();
            JsonElement accessor = accessors[attribute.Value.GetInt32()];
            if (accessor.GetProperty("count").GetInt32() != count)
                throw new InvalidDataException();
            string type = accessor.GetProperty("type").GetString() ?? "";
            int component = accessor.GetProperty("componentType").GetInt32();
            bool valid = attribute.Name switch
            {
                "POSITION" or Gaussian + ":SCALE" => type == "VEC3" && component == 5126,
                Gaussian + ":ROTATION" => type == "VEC4" && component == 5126,
                "COLOR_0" => type == "VEC4" && component is 5121 or 5126,
                _ => true,
            };
            if (!valid)
                throw new InvalidDataException();
        }

        JsonElement gaussian = primitive.GetProperty("extensions").GetProperty(Gaussian);
        JsonElement binding = gaussian.GetProperty("extensions").GetProperty(Compression);
        // This legacy binding predates the required kernel and colorSpace fields.
        if (Field("kernel", "ellipse") != "ellipse" || Field("projection", "perspective") != "perspective" ||
            Field("sortingMethod", "cameraDistance") != "cameraDistance")
            throw new InvalidDataException();
        bool? linear = !gaussian.TryGetProperty("colorSpace", out var colorSpace) ? null : colorSpace.GetString() switch
        {
            "srgb_rec709_display" => false,
            "lin_rec709_display" => true,
            _ => throw new InvalidDataException(),
        };

        JsonElement view = root.GetProperty("bufferViews")[binding.GetProperty("bufferView").GetInt32()];
        JsonElement buffer = root.GetProperty("buffers")[0];
        int size = buffer.GetProperty("byteLength").GetInt32();
        int offset = view.TryGetProperty("byteOffset", out var start) ? start.GetInt32() : 0;
        int length = view.GetProperty("byteLength").GetInt32();
        if (view.GetProperty("buffer").GetInt32() != 0 || buffer.TryGetProperty("uri", out _) ||
            size < binLength - 3 || size > binLength || offset < 0 || length < 18 || offset > size - length)
            throw new InvalidDataException();

        // Only similarity transforms preserve both the ellipsoid's orthogonal
        // axes and the SH frame with one shared rotation.
        if (!Matrix4x4.Decompose(model, out Vector3 scale, out Quaternion rotation, out _) ||
            !(scale.X > 0) || !float.IsFinite(scale.LengthSquared()) || !float.IsFinite(rotation.LengthSquared()) ||
            MathF.Abs(scale.Y - scale.X) > scale.X * 1e-5f || MathF.Abs(scale.Z - scale.X) > scale.X * 1e-5f)
            throw new InvalidDataException();
        rotation = Quaternion.Normalize(rotation);
        Matrix4x4 expected = Matrix4x4.CreateFromQuaternion(rotation) * scale.X;
        for (int row = 0; row < 3; row++)
            for (int column = 0; column < 3; column++)
                if (MathF.Abs(model[row, column] - expected[row, column]) > scale.X * 1e-5f)
                    throw new InvalidDataException();
        token.ThrowIfCancellationRequested();
        return ReadSpz(glb, bin + offset, length, count, linear, model, rotation, scale.X, token);

        int Int(int offset) => BinaryPrimitives.ReadInt32LittleEndian(glb.AsSpan(offset));
        string? Field(string name, string fallback) => gaussian.TryGetProperty(name, out var value) ? value.GetString() : fallback;
    }

    private static (int Mesh, Matrix4x4 Model) ReadScene(JsonElement root)
    {
        int scene = root.TryGetProperty("scene", out var selected) ? selected.GetInt32() : 0;
        JsonElement roots = root.GetProperty("scenes")[scene].GetProperty("nodes");
        JsonElement nodes = root.GetProperty("nodes");
        // Row-vector convention: compose the glTF scene first, then convert Y-up to Z-up.
        Matrix4x4 model = new(1, 0, 0, 0, 0, 0, 1, 0, 0, -1, 0, 0, 0, 0, 0, 1);
        for (int depth = 0; depth < 64 && roots.GetArrayLength() == 1; depth++)
        {
            JsonElement node = nodes[roots[0].GetInt32()];
            model = ReadTransform(node) * model;
            if (node.TryGetProperty("mesh", out var mesh))
            {
                if (node.TryGetProperty("children", out _) || node.TryGetProperty("skin", out _))
                    throw new InvalidDataException();
                return (mesh.GetInt32(), model);
            }
            roots = node.GetProperty("children");
        }
        throw new InvalidDataException();
    }

    private static Matrix4x4 ReadTransform(JsonElement node)
    {
        bool hasScale = node.TryGetProperty("scale", out var scale);
        bool hasRotation = node.TryGetProperty("rotation", out var rotation);
        bool hasTranslation = node.TryGetProperty("translation", out var translation);
        if (node.TryGetProperty("matrix", out var matrix))
        {
            if (hasScale || hasRotation || hasTranslation || matrix.GetArrayLength() != 16)
                throw new InvalidDataException();
            Matrix4x4 value = default;
            for (int i = 0; i < 16; i++)
                value[i / 4, i % 4] = matrix[i].GetSingle();
            if (value.M14 != 0 || value.M24 != 0 || value.M34 != 0 || value.M44 != 1)
                throw new InvalidDataException();
            return value;
        }

        Matrix4x4 result = hasScale ? Matrix4x4.CreateScale(Vector(scale)) : Matrix4x4.Identity;
        if (hasRotation)
        {
            Quaternion q = new(rotation[0].GetSingle(), rotation[1].GetSingle(), rotation[2].GetSingle(), rotation[3].GetSingle());
            if (rotation.GetArrayLength() != 4 || MathF.Abs(q.LengthSquared() - 1) > 1e-4f)
                throw new InvalidDataException();
            result *= Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(q));
        }
        if (hasTranslation)
            result.Translation = Vector(translation);
        return result;

        static Vector3 Vector(JsonElement value) => value.GetArrayLength() == 3
            ? new(value[0].GetSingle(), value[1].GetSingle(), value[2].GetSingle())
            : throw new InvalidDataException();
    }
}
