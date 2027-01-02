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
        if (glb.Length is < 28 or > 32 * 1024 * 1024 || !glb.AsSpan(0, 4).SequenceEqual("glTF"u8))
            throw new InvalidDataException("Expected a GLB file with a glTF signature and a size between 28 bytes and 32 MiB.");
        if (Int(4) != 2)
            throw new InvalidDataException($"Unsupported GLB version {Int(4)}. Only version 2 is supported.");
        if (Int(8) != glb.Length)
            throw new InvalidDataException($"GLB header declares {Int(8)} bytes but received {glb.Length}.");
        int jsonLength = Int(12);
        if (jsonLength is <= 0 or > 1024 * 1024 || jsonLength > glb.Length - 28 ||
            jsonLength % 4 != 0 || Int(16) != 0x4E4F534A)
            throw new InvalidDataException($"Expected a nonempty, four-byte-aligned GLB JSON chunk up to 1 MiB; declared length is {jsonLength} bytes.");
        int bin = 28 + jsonLength;
        int binLength = Int(bin - 8);
        if (binLength != glb.Length - bin || binLength % 4 != 0 || Int(bin - 4) != 0x004E4942)
            throw new InvalidDataException("Expected a four-byte-aligned GLB BIN chunk spanning the remaining bytes after the JSON chunk.");

        using JsonDocument doc = JsonDocument.Parse(glb.AsMemory(20, jsonLength));
        JsonElement root = doc.RootElement;
        var version = root.GetProperty("asset").GetProperty("version");
        if (version.GetString() != "2.0")
            throw new InvalidDataException($"Unsupported glTF asset.version {Ogc3DTileTree.FormatIdentifier(version)}. Only 2.0 is supported.");
        if (root.TryGetProperty("extensionsRequired", out var required))
        {
            foreach (var extension in required.EnumerateArray())
                if (extension.GetString() is not (Gaussian or Compression or "KHR_materials_unlit"))
                    throw new InvalidDataException($"Unsupported required splat extension {Ogc3DTileTree.FormatIdentifier(extension)}.");
        }

        (int mesh, Matrix4x4 model) = ReadScene(root);
        JsonElement primitives = root.GetProperty("meshes")[mesh].GetProperty("primitives");
        if (primitives.GetArrayLength() != 1 || primitives[0].GetProperty("mode").GetInt32() != 0 ||
            primitives[0].TryGetProperty("indices", out _) || primitives[0].TryGetProperty("targets", out _))
            throw new InvalidDataException("A splat mesh must contain one non-indexed POINTS primitive (mode 0) without morph targets.");
        JsonElement primitive = primitives[0];
        JsonElement attributes = primitive.GetProperty("attributes");
        JsonElement accessors = root.GetProperty("accessors");
        int count = accessors[attributes.GetProperty("POSITION").GetInt32()].GetProperty("count").GetInt32();
        if (count is <= 0 or > MaxPoints)
            throw new InvalidDataException($"Splat POSITION count {count} must be between 1 and {MaxPoints}.");
        if (!attributes.TryGetProperty(Gaussian + ":ROTATION", out _) ||
            !attributes.TryGetProperty(Gaussian + ":SCALE", out _) || !attributes.TryGetProperty("COLOR_0", out _))
            throw new InvalidDataException("Splat primitives require KHR_gaussian_splatting:ROTATION, KHR_gaussian_splatting:SCALE and COLOR_0.");
        int attributeCount = 0;
        foreach (JsonProperty attribute in attributes.EnumerateObject())
        {
            if (++attributeCount > 32)
                throw new InvalidDataException("A splat primitive may contain at most 32 attributes.");
            JsonElement accessor = accessors[attribute.Value.GetInt32()];
            if (accessor.GetProperty("count").GetInt32() != count)
                throw new InvalidDataException($"Splat accessor {attribute.Value.GetInt32()} must match the POSITION count of {count}.");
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
                throw new InvalidDataException($"Invalid {attribute.Name} accessor with componentType {component}. Use float VEC3 for position/scale, float VEC4 for rotation, and byte or float VEC4 for color.");
        }

        JsonElement gaussian = primitive.GetProperty("extensions").GetProperty(Gaussian);
        JsonElement binding = gaussian.GetProperty("extensions").GetProperty(Compression);
        // This legacy binding predates the required kernel and colorSpace fields.
        if (Field("kernel", "ellipse") != "ellipse" || Field("projection", "perspective") != "perspective" ||
            Field("sortingMethod", "cameraDistance") != "cameraDistance")
            throw new InvalidDataException("Supported splat settings are kernel=ellipse, projection=perspective and sortingMethod=cameraDistance.");
        bool? linear = !gaussian.TryGetProperty("colorSpace", out var colorSpace) ? null : colorSpace.GetString() switch
        {
            "srgb_rec709_display" => false,
            "lin_rec709_display" => true,
            _ => throw new InvalidDataException($"Unsupported splat colorSpace {Ogc3DTileTree.FormatIdentifier(colorSpace)}. Use srgb_rec709_display or lin_rec709_display."),
        };

        JsonElement view = root.GetProperty("bufferViews")[binding.GetProperty("bufferView").GetInt32()];
        JsonElement buffer = root.GetProperty("buffers")[0];
        int size = buffer.GetProperty("byteLength").GetInt32();
        int offset = view.TryGetProperty("byteOffset", out var start) ? start.GetInt32() : 0;
        int length = view.GetProperty("byteLength").GetInt32();
        if (view.GetProperty("buffer").GetInt32() != 0 || buffer.TryGetProperty("uri", out _) ||
            size < binLength - 3 || size > binLength || offset < 0 || length < 18 || offset > size - length)
            throw new InvalidDataException($"SPZ data must occupy at least 18 bytes within embedded buffer 0. Check offset {offset}, length {length}, buffer size {size} and BIN size {binLength}.");

        // Only similarity transforms preserve both the ellipsoid's orthogonal
        // axes and the SH frame with one shared rotation.
        if (!Matrix4x4.Decompose(model, out Vector3 scale, out Quaternion rotation, out _) ||
            !(scale.X > 0) || !float.IsFinite(scale.LengthSquared()) || !float.IsFinite(rotation.LengthSquared()) ||
            MathF.Abs(scale.Y - scale.X) > scale.X * 1e-5f || MathF.Abs(scale.Z - scale.X) > scale.X * 1e-5f)
            throw new InvalidDataException("Splat model transform requires a finite rotation and a positive, uniform scale.");
        rotation = Quaternion.Normalize(rotation);
        Matrix4x4 expected = Matrix4x4.CreateFromQuaternion(rotation) * scale.X;
        for (int row = 0; row < 3; row++)
            for (int column = 0; column < 3; column++)
                if (MathF.Abs(model[row, column] - expected[row, column]) > scale.X * 1e-5f)
                    throw new InvalidDataException("Splat model transform contains shear or reflection. Use rotation, translation and uniform scale only.");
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
                    throw new InvalidDataException("A splat mesh node must be a leaf without a skin.");
                return (mesh.GetInt32(), model);
            }
            roots = node.GetProperty("children");
        }
        throw new InvalidDataException("The splat scene must have a single chain of at most 64 nodes ending in a mesh.");
    }

    private static Matrix4x4 ReadTransform(JsonElement node)
    {
        bool hasScale = node.TryGetProperty("scale", out var scale);
        bool hasRotation = node.TryGetProperty("rotation", out var rotation);
        bool hasTranslation = node.TryGetProperty("translation", out var translation);
        if (node.TryGetProperty("matrix", out var matrix))
        {
            if (hasScale || hasRotation || hasTranslation || matrix.GetArrayLength() != 16)
                throw new InvalidDataException("Specify either a 16-element splat node matrix or separate scale, rotation and translation values, not both.");
            Matrix4x4 value = default;
            for (int i = 0; i < 16; i++)
                value[i / 4, i % 4] = matrix[i].GetSingle();
            if (value.M14 != 0 || value.M24 != 0 || value.M34 != 0 || value.M44 != 1)
                throw new InvalidDataException("Splat node matrix must be affine with final row [0, 0, 0, 1].");
            return value;
        }

        Matrix4x4 result = hasScale ? Matrix4x4.CreateScale(Vector(scale)) : Matrix4x4.Identity;
        if (hasRotation)
        {
            Quaternion q = new(rotation[0].GetSingle(), rotation[1].GetSingle(), rotation[2].GetSingle(), rotation[3].GetSingle());
            if (rotation.GetArrayLength() != 4 || MathF.Abs(q.LengthSquared() - 1) > 1e-4f)
                throw new InvalidDataException("Splat node rotation must be a four-component unit quaternion.");
            result *= Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(q));
        }
        if (hasTranslation)
            result.Translation = Vector(translation);
        return result;

        static Vector3 Vector(JsonElement value) => value.GetArrayLength() == 3
            ? new(value[0].GetSingle(), value[1].GetSingle(), value[2].GetSingle())
            : throw new InvalidDataException($"Splat node scale and translation require three numbers; got {value.GetArrayLength()}.");
    }
}
