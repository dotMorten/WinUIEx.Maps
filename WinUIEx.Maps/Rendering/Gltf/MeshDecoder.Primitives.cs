using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;

namespace WinUIEx.Maps.Rendering.Gltf;

internal static partial class MeshDecoder
{
    private sealed partial class Reader
    {
        private MeshPart ReadPart(JsonElement primitive, Transform model)
        {
            var material = root.GetProperty("materials")[primitive.GetProperty("material").GetInt32()];
            var color = material.GetProperty("pbrMetallicRoughness").GetProperty("baseColorTexture");
            var texture = root.GetProperty("textures")[color.GetProperty("index").GetInt32()];
            var image = root.GetProperty("images")[texture.GetProperty("source").GetInt32()];
            var encoded = View(image.GetProperty("bufferView").GetInt32(), out int imageStride);
            if (imageStride != 0 || image.TryGetProperty("uri", out _) || !MatchesImage(image, encoded.Span))
                throw new InvalidDataException("Mesh textures must be embedded JPEG or PNG images with a matching MIME type and no byteStride.");

            int set = Integer(color, "texCoord");
            if (set < 0)
                throw new InvalidDataException($"baseColorTexture.texCoord must be nonnegative; got {set}.");
            string uvName = $"TEXCOORD_{set}";
            var attributes = primitive.GetProperty("attributes");
            var pos = Accessor(attributes.GetProperty("POSITION"), "VEC3", out int count, out int positionType);
            var uv = Accessor(attributes.GetProperty(uvName), "VEC2", out int uvCount, out int uvType);
            if (count is <= 0 or > 1_048_576 || count != uvCount)
                throw new InvalidDataException($"POSITION ({count}) and {uvName} ({uvCount}) must have matching counts between 1 and 1048576.");
            if (positionType != 5126 || uvType is not (5121 or 5123 or 5126))
                throw new InvalidDataException($"POSITION requires componentType 5126, got {positionType}; {uvName} requires 5121, 5123 or 5126, got {uvType}.");

            int indexCount = count, indexType = 0;
            JsonElement indices = default;
            if (primitive.TryGetProperty("indices", out var id))
            {
                indices = Accessor(id, "SCALAR", out indexCount, out indexType);
                if (indexType is not (5121 or 5123 or 5125))
                    throw new InvalidDataException($"Mesh index componentType {indexType} is unsupported. Use 5121, 5123 or 5125.");
            }
            if (indexCount is <= 0 or > 3_145_728 || indexCount % 3 != 0)
                throw new InvalidDataException($"Triangle index count {indexCount} must be a positive multiple of three no greater than 3145728.");
            _size += 20L * count + 4L * indexCount + encoded.Length;
            if (_size > 64L << 20)
                throw new InvalidDataException($"Mesh geometry and encoded textures total {_size} bytes, exceeding the 64 MiB limit.");

            var xyz = Elements(pos, count, 12, out int xyzStride);
            int component = uvType == 5126 ? 4 : uvType == 5123 ? 2 : 1;
            var st = Elements(uv, count, 2 * component, out int uvStride);
            var positions = new Vector3[count];
            var coords = new Vector2[count];
            Vector3 translation = new((float)model.X, (float)model.Y, (float)model.Z);
            // Preserve the low bits of the ECEF origin alongside the local vertex offsets.
            Vector3 residual = new((float)(model.X - translation.X), (float)(model.Y - translation.Y), (float)(model.Z - translation.Z));
            for (int i = 0; i < count; i++)
            {
                if ((i & 4095) == 0)
                    token.ThrowIfCancellationRequested();
                var v = xyz[(i * xyzStride)..];
                var t = st[(i * uvStride)..];
                Vector3 local = new(BinaryPrimitives.ReadSingleLittleEndian(v), BinaryPrimitives.ReadSingleLittleEndian(v[4..]),
                    BinaryPrimitives.ReadSingleLittleEndian(v[8..]));
                var p = Vector3.TransformNormal(local, model.Linear) + residual;
                coords[i] = new(Coordinate(t, component), Coordinate(t[component..], component));
                if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z) ||
                    !float.IsFinite(coords[i].X) || !float.IsFinite(coords[i].Y))
                    throw new InvalidDataException($"Mesh vertex {i} has a non-finite transformed position or texture coordinate.");
                positions[i] = p;
            }
            var triangles = ReadIndices(indices, indexType, indexCount, count);
            return new(positions, coords, triangles, encoded.ToArray(), translation);
        }

        private static bool MatchesImage(JsonElement image, ReadOnlySpan<byte> data) =>
            image.GetProperty("mimeType").GetString() switch
            {
                "image/jpeg" => data.StartsWith((ReadOnlySpan<byte>)[0xff, 0xd8, 0xff]),
                "image/png" => data.StartsWith((ReadOnlySpan<byte>)[137, 80, 78, 71, 13, 10, 26, 10]),
                _ => false,
            };

        private static float Coordinate(ReadOnlySpan<byte> bytes, int size) => size switch
        {
            1 => bytes[0] / 255f,
            2 => BinaryPrimitives.ReadUInt16LittleEndian(bytes) / 65535f,
            _ => BinaryPrimitives.ReadSingleLittleEndian(bytes),
        };

        private int[] ReadIndices(JsonElement accessor, int type, int count, int vertexCount)
        {
            var result = new int[count];
            int size = type switch { 5121 => 1, 5123 => 2, 5125 => 4, _ => 0 };
            ReadOnlySpan<byte> data = size == 0 ? default : Elements(accessor, count, size, out _, indices: true);
            for (int i = 0; i < count; i++)
            {
                if ((i & 4095) == 0)
                    token.ThrowIfCancellationRequested();
                result[i] = size switch
                {
                    1 => data[i],
                    2 => BinaryPrimitives.ReadUInt16LittleEndian(data[(2 * i)..]),
                    4 => BinaryPrimitives.ReadInt32LittleEndian(data[(4 * i)..]),
                    _ => i,
                };
                if ((uint)result[i] >= vertexCount)
                    throw new InvalidDataException($"Mesh index {i} references vertex {result[i]} but the vertex count is {vertexCount}.");
            }
            return result;
        }

        private JsonElement Accessor(JsonElement id, string shape, out int count, out int type)
        {
            var accessor = root.GetProperty("accessors")[id.GetInt32()];
            count = accessor.GetProperty("count").GetInt32();
            type = accessor.GetProperty("componentType").GetInt32();
            bool normalized = accessor.TryGetProperty("normalized", out var flag) && flag.GetBoolean();
            if (accessor.GetProperty("type").GetString() != shape || accessor.TryGetProperty("sparse", out _) ||
                normalized != (shape == "VEC2" && type != 5126))
                throw new InvalidDataException($"Accessor {id.GetInt32()} must be a non-sparse {shape}. Normalize only integer texture coordinates.");
            return accessor;
        }

        private ReadOnlySpan<byte> Elements(JsonElement accessor, int count, int width, out int stride, bool indices = false)
        {
            int offset = Integer(accessor, "byteOffset");
            var data = View(accessor.GetProperty("bufferView").GetInt32(), out stride);
            if (stride == 0)
                stride = width;
            else if (indices || stride < width || stride > 252 || stride % 4 != 0)
                throw new InvalidDataException($"Invalid byteStride {stride}. Indices must be tightly packed; vertex stride must be a multiple of four between {width} and 252.");
            if (offset < 0 || offset + (count - 1L) * stride + width > data.Length)
                throw new InvalidDataException($"Accessor with offset {offset}, count {count} and stride {stride} does not fit the {data.Length}-byte buffer view.");
            return data.Span[offset..];
        }

        private ReadOnlyMemory<byte> View(int id, out int stride)
        {
            var view = root.GetProperty("bufferViews")[id];
            int offset = Integer(view, "byteOffset");
            int length = view.GetProperty("byteLength").GetInt32();
            stride = Integer(view, "byteStride");
            if (view.GetProperty("buffer").GetInt32() != 0 || offset < 0 || length <= 0 || offset > bin.Length - length)
                throw new InvalidDataException($"Buffer view {id} must reference buffer 0 and fit its {bin.Length} bytes; got offset {offset} and length {length}.");
            return bin.Slice(offset, length);
        }
    }
}
