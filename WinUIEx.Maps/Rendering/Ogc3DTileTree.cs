using System.Numerics;
using System.Text.Json;

namespace WinUIEx.Maps.Rendering;

internal sealed class Ogc3DTileNode(
    Ogc3DTileTree.Document document, int depth, TileTransform transform,
    Ogc3DLocation center, (Vector3 X, Vector3 Y, Vector3 Z) axes, double radius, double error,
    Uri? content, Ogc3DTileNode[] children)
{
    internal Ogc3DTileTree.Document Manifest => document;
    internal int Depth => depth;
    internal TileTransform Transform => transform;
    internal Ogc3DLocation Center => center;
    // ENU meters at the box center, which can be far from the tile's local origin.
    internal Vector3 HalfAxisX => axes.X;
    internal Vector3 HalfAxisY => axes.Y;
    internal Vector3 HalfAxisZ => axes.Z;
    internal double Radius => radius;
    internal double GeometricError => error;
    internal Uri? Content => content;
    internal Ogc3DTileNode[] Children => children;
    internal Matrix4x4 LocalToEnu { get; } = transform.ToEnu();
    internal TileTransform Bounds { get; init; }

    internal Ogc3DLocation Locate(Vector3 position) =>
        transform.Position(new(position.X, position.Y, position.Z)).ToGeodetic();
}

internal static class Ogc3DTileTree
{
    internal const int MaxManifestBytes = 8 * 1024 * 1024;
    internal const long MaxDecodedTileBytes = 64L << 20;
    private const int MaxNodes = 16_384;
    private const int MaxDepth = 64;

    // Share ancestry without keeping the parent document's entire tree alive.
    internal sealed record Document(Uri Uri, Document? Parent);

    internal static Ogc3DTileNode Parse(byte[] json, Uri manifest, Ogc3DTileNode? parent)
    {
        if (json.Length > MaxManifestBytes)
            throw new InvalidDataException($"3D Tiles manifest is {json.Length} bytes; the limit is {MaxManifestBytes} bytes.");
        if (!IsSupportedUri(manifest))
            throw new InvalidDataException("A 3D Tiles manifest requires an absolute HTTP, HTTPS or local file URI.");
        for (Document? ancestor = parent?.Manifest; ancestor != null; ancestor = ancestor.Parent)
        {
            if (ancestor.Uri == manifest)
                throw new InvalidDataException("A 3D Tiles manifest links back to itself or an ancestor. Remove the circular reference.");
        }

        try
        {
            using JsonDocument data = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 2 * MaxDepth + 8 });
            JsonElement tileset = data.RootElement;
            if (!tileset.TryGetProperty("asset", out var asset) || asset.ValueKind != JsonValueKind.Object ||
                !asset.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("The 3D Tiles manifest must specify asset.version as a string: '1.0' or '1.1'.");
            if (version.GetString() is not ("1.0" or "1.1"))
                throw new InvalidDataException($"Unsupported 3D Tiles asset.version {FormatIdentifier(version)}. Supported versions are 1.0 and 1.1.");
            ValidateRequiredExtensions(tileset);
            int remaining = MaxNodes;
            return ReadNode(tileset.GetProperty("root"), new Document(manifest, parent?.Manifest),
                parent?.Transform ?? TileTransform.Identity, (parent?.Depth ?? 0) + 1, ref remaining);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            throw new InvalidDataException("Cannot read the 3D Tiles manifest. Check the JSON syntax and required tile fields.", ex);
        }
    }

    private static void ValidateRequiredExtensions(JsonElement tileset)
    {
        if (tileset.TryGetProperty("extensionsRequired", out JsonElement required))
        {
            foreach (JsonElement extension in required.EnumerateArray())
            {
                if (extension.GetString() != "3DTILES_content_gltf")
                    throw new InvalidDataException($"Unsupported required 3D Tiles extension {FormatIdentifier(extension)}. Only 3DTILES_content_gltf is supported.");
            }
        }
        if (tileset.TryGetProperty("extensions", out JsonElement extensions) &&
            extensions.TryGetProperty("3DTILES_content_gltf", out JsonElement gltf) &&
            gltf.TryGetProperty("extensionsRequired", out JsonElement contentRequired))
        {
            foreach (JsonElement extension in contentRequired.EnumerateArray())
            {
                if (extension.GetString() is not ("KHR_gaussian_splatting" or "KHR_gaussian_splatting_compression_spz_2"
                    or "KHR_materials_unlit"))
                    throw new InvalidDataException($"The tileset requires an unsupported glTF extension: {FormatIdentifier(extension)}.");
            }
        }
    }

    private static Ogc3DTileNode ReadNode(JsonElement tile, Document document, TileTransform transform,
        int depth, ref int remaining)
    {
        if (depth > MaxDepth)
            throw new InvalidDataException($"3D Tiles hierarchy exceeds the maximum depth of {MaxDepth}.");
        if (--remaining < 0)
            throw new InvalidDataException($"3D Tiles manifest exceeds the limit of {MaxNodes} nodes.");
        if (tile.TryGetProperty("implicitTiling", out _))
            throw new InvalidDataException("Implicit tiling is not supported. Use an explicit 3D Tiles hierarchy.");
        if (tile.TryGetProperty("contents", out _))
            throw new InvalidDataException("Multiple tile contents are not supported. Use a single content object per tile.");
        if (tile.TryGetProperty("viewerRequestVolume", out _))
            throw new InvalidDataException("3D Tiles viewerRequestVolume is not supported.");
        if (tile.TryGetProperty("refine", out JsonElement refine))
        {
            if (!string.Equals(refine.GetString(), "REPLACE", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Unsupported tile refinement {FormatIdentifier(refine)}. Only REPLACE is supported.");
        }
        else if (depth == 1)
            throw new InvalidDataException("The root tile must specify refine as REPLACE.");

        if (tile.TryGetProperty("transform", out JsonElement matrix))
        {
            Span<double> values = stackalloc double[16];
            ReadNumbers(matrix, values, "transform");
            transform = transform.Append(values);
        }

        Span<double> box = stackalloc double[12];
        if (!tile.TryGetProperty("boundingVolume", out var volume) || !volume.TryGetProperty("box", out var boundsArray))
            throw new InvalidDataException("Each tile must specify boundingVolume.box; regions and spheres are not supported.");
        ReadNumbers(boundsArray, box, "boundingVolume.box");
        TileTransform bounds = transform.TransformBox(box);
        Ogc3DLocation center = bounds.Origin.ToGeodetic();
        double radius = bounds.BoxRadius();
        double scale = transform.MaximumScale;
        double error = tile.GetProperty("geometricError").GetDouble() * scale;
        if (!(scale > 0 && scale <= float.MaxValue) || !double.IsFinite(transform.Origin.Length) ||
            !double.IsFinite(center.Height) || !float.IsFinite((float)radius))
            throw new InvalidDataException("Tile transform and boundingVolume.box must produce finite bounds and a positive scale.");
        if (error < 0 || !double.IsFinite(error))
            throw new InvalidDataException($"Scaled tile geometricError must be finite and nonnegative; got {error}.");

        Uri? content = null;
        if (tile.TryGetProperty("content", out JsonElement item))
        {
            string? path = item.GetProperty("uri").GetString();
            if (string.IsNullOrWhiteSpace(path) || !Uri.TryCreate(document.Uri, path, out content) ||
                !IsSupportedUri(content) || document.Uri.IsFile != content.IsFile)
                throw new InvalidDataException("Tile content.uri must resolve to a valid resource without switching between local and remote storage.");
            if (document.Uri.IsFile)
            {
                if (path.StartsWith('/') || path.Contains('\\') || !Uri.TryCreate(path, UriKind.Relative, out _))
                    throw new InvalidDataException("Local tile content.uri must be a relative path using forward slashes.");
                var root = document;
                while (root.Parent != null)
                    root = root.Parent;
                Ogc3DLocalTiles.GetRelativePath(root.Uri, content);
            }
        }

        Ogc3DTileNode[] children = [];
        if (tile.TryGetProperty("children", out JsonElement nodes))
        {
            if (nodes.GetArrayLength() > remaining)
                throw new InvalidDataException($"Tile has {nodes.GetArrayLength()} children but only {remaining} nodes remain within the {MaxNodes}-node limit.");
            children = new Ogc3DTileNode[nodes.GetArrayLength()];
            int index = 0;
            foreach (JsonElement child in nodes.EnumerateArray())
                children[index++] = ReadNode(child, document, transform, depth + 1, ref remaining);
        }
        return new(document, depth, transform, center, bounds.EnuAxes(center), radius, error, content, children)
            { Bounds = bounds };
    }

    internal static string FormatIdentifier(JsonElement value)
    {
        string? text = value.GetString();
        return text is { Length: > 0 and <= 96 } && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '+')
            ? $"'{text}'" : "(invalid identifier)";
    }

    private static void ReadNumbers(JsonElement array, Span<double> values, string field)
    {
        if (array.GetArrayLength() != values.Length)
            throw new InvalidDataException($"Tile {field} requires {values.Length} numbers; got {array.GetArrayLength()}.");
        int index = 0;
        foreach (JsonElement item in array.EnumerateArray())
        {
            double value = item.GetDouble();
            if (!double.IsFinite(value))
                throw new InvalidDataException($"Tile {field}[{index}] must be a finite number.");
            values[index++] = value;
        }
    }

    internal static bool IsSupportedUri(Uri uri) =>
        uri.IsAbsoluteUri && uri.UserInfo.Length == 0 &&
        (uri.Scheme is "http" or "https" ||
         uri is { IsFile: true, Host: "", Query: "", Fragment: "", IsUnc: false } &&
         Path.IsPathFullyQualified(uri.LocalPath) && Path.GetPathRoot(uri.LocalPath)?.Length == 3);
}
