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

    internal Ogc3DLocation Locate(Vector3 position) =>
        transform.Position(new(position.X, position.Y, position.Z)).ToGeodetic();
}

internal static class Ogc3DTileTree
{
    internal const int MaxManifestBytes = 8 * 1024 * 1024;
    private const int MaxNodes = 16_384;
    private const int MaxDepth = 64;

    // Share ancestry without keeping the parent document's entire tree alive.
    internal sealed record Document(Uri Uri, Document? Parent);

    internal static Ogc3DTileNode Parse(byte[] json, Uri manifest, Ogc3DTileNode? parent)
    {
        if (json.Length > MaxManifestBytes || !IsSupportedUri(manifest))
            throw new InvalidDataException();
        for (Document? ancestor = parent?.Manifest; ancestor != null; ancestor = ancestor.Parent)
        {
            if (ancestor.Uri == manifest)
                throw new InvalidDataException();
        }

        try
        {
            using JsonDocument data = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 2 * MaxDepth + 8 });
            JsonElement tileset = data.RootElement;
            if (tileset.GetProperty("asset").GetProperty("version").GetString() != "1.1")
                throw new InvalidDataException();
            ValidateRequiredExtensions(tileset);
            int remaining = MaxNodes;
            return ReadNode(tileset.GetProperty("root"), new Document(manifest, parent?.Manifest),
                parent?.Transform ?? TileTransform.Identity, (parent?.Depth ?? 0) + 1, ref remaining);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            throw new InvalidDataException("Invalid 3D Tiles manifest.");
        }
    }

    private static void ValidateRequiredExtensions(JsonElement tileset)
    {
        if (tileset.TryGetProperty("extensionsRequired", out JsonElement required))
        {
            foreach (JsonElement extension in required.EnumerateArray())
            {
                if (extension.GetString() != "3DTILES_content_gltf")
                    throw new InvalidDataException();
            }
        }
        if (tileset.TryGetProperty("extensions", out JsonElement extensions) &&
            extensions.TryGetProperty("3DTILES_content_gltf", out JsonElement gltf) &&
            gltf.TryGetProperty("extensionsRequired", out JsonElement contentRequired))
        {
            foreach (JsonElement extension in contentRequired.EnumerateArray())
            {
                if (extension.GetString() is not ("KHR_gaussian_splatting" or "KHR_gaussian_splatting_compression_spz_2"))
                    throw new InvalidDataException();
            }
        }
    }

    private static Ogc3DTileNode ReadNode(JsonElement tile, Document document, TileTransform transform,
        int depth, ref int remaining)
    {
        if (depth > MaxDepth || --remaining < 0 ||
            tile.TryGetProperty("implicitTiling", out _) || tile.TryGetProperty("contents", out _) ||
            tile.TryGetProperty("viewerRequestVolume", out _) ||
            (tile.TryGetProperty("refine", out JsonElement refine)
                ? !string.Equals(refine.GetString(), "REPLACE", StringComparison.OrdinalIgnoreCase)
                : depth == 1))
            throw new InvalidDataException();

        if (tile.TryGetProperty("transform", out JsonElement matrix))
        {
            Span<double> values = stackalloc double[16];
            ReadNumbers(matrix, values);
            transform = transform.Append(values);
        }

        Span<double> box = stackalloc double[12];
        ReadNumbers(tile.GetProperty("boundingVolume").GetProperty("box"), box);
        TileTransform bounds = transform.TransformBox(box);
        Ogc3DLocation center = bounds.Origin.ToGeodetic();
        double radius = bounds.BoxRadius();
        double scale = transform.MaximumScale;
        double error = tile.GetProperty("geometricError").GetDouble() * scale;
        if (!(scale > 0 && scale <= float.MaxValue) || !double.IsFinite(transform.Origin.Length) ||
            !double.IsFinite(center.Height) || !float.IsFinite((float)radius) || error < 0 || !double.IsFinite(error))
            throw new InvalidDataException();

        Uri? content = null;
        if (tile.TryGetProperty("content", out JsonElement item))
        {
            string? path = item.GetProperty("uri").GetString();
            if (string.IsNullOrWhiteSpace(path) || !Uri.TryCreate(document.Uri, path, out content) ||
                !IsSupportedUri(content) || document.Uri.IsFile != content.IsFile)
                throw new InvalidDataException();
            if (document.Uri.IsFile)
            {
                if (path.StartsWith('/') || path.Contains('\\') || !Uri.TryCreate(path, UriKind.Relative, out _))
                    throw new InvalidDataException();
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
                throw new InvalidDataException();
            children = new Ogc3DTileNode[nodes.GetArrayLength()];
            int index = 0;
            foreach (JsonElement child in nodes.EnumerateArray())
                children[index++] = ReadNode(child, document, transform, depth + 1, ref remaining);
        }
        return new(document, depth, transform, center, bounds.EnuAxes(center), radius, error, content, children);
    }

    private static void ReadNumbers(JsonElement array, Span<double> values)
    {
        if (array.GetArrayLength() != values.Length)
            throw new InvalidDataException();
        int index = 0;
        foreach (JsonElement item in array.EnumerateArray())
        {
            double value = item.GetDouble();
            if (!double.IsFinite(value))
                throw new InvalidDataException();
            values[index++] = value;
        }
    }

    internal static bool IsSupportedUri(Uri uri) =>
        uri.IsAbsoluteUri && uri.UserInfo.Length == 0 &&
        (uri.Scheme is "http" or "https" ||
         uri is { IsFile: true, Host: "", Query: "", Fragment: "", IsUnc: false } &&
         Path.IsPathFullyQualified(uri.LocalPath) && Path.GetPathRoot(uri.LocalPath)?.Length == 3);
}
