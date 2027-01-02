using System.Numerics;
using Windows.Graphics.Imaging;
using WinUIEx.Maps.Rendering.Gltf;

namespace WinUIEx.Maps.Rendering;

internal sealed class TilesetOptions(Action<Windows.Web.Http.HttpRequestMessage>? transform)
{
    internal bool HasTransform => transform != null;

    internal void Apply(Uri source, Windows.Web.Http.HttpRequestMessage request, Ogc3DTileTree.Document? manifest = null)
    {
        if (transform == null)
            return;
        ValidateOrigin(source, request.RequestUri);
        if (manifest != null)
            request.RequestUri = InheritParameters(source, request.RequestUri, manifest);
        transform(request);
        ValidateOrigin(source, request.RequestUri);
    }

    private static void ValidateOrigin(Uri source, Uri target)
    {
        if (source.Scheme != Uri.UriSchemeHttps || target.Scheme != source.Scheme ||
            source.IdnHost != target.IdnHost || source.Port != target.Port || target.UserInfo.Length != 0)
            throw new InvalidDataException("HttpRequestTransform requires HTTPS, the source host and port, and no URI user information.");
    }

    private static Uri InheritParameters(Uri source, Uri target, Ogc3DTileTree.Document? manifest)
    {
        // Some nested manifests use relative links without repeating the session.
        // Prefer explicit child parameters and never inherit from another origin.
        var parameters = new List<string>();
        HashSet<string> keys = new(StringComparer.Ordinal);
        void Append(string value, bool keepDuplicates = false)
        {
            foreach (var field in value.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int separator = field.IndexOf('=');
                string key = Uri.UnescapeDataString(separator < 0 ? field : field[..separator]);
                if (keys.Add(key) || keepDuplicates)
                    parameters.Add(field);
            }
        }
        Append(target.Query, keepDuplicates: true);
        int originalCount = parameters.Count;
        for (; manifest != null; manifest = manifest.Parent)
        {
            if (manifest.Uri.GetLeftPart(UriPartial.Authority) != source.GetLeftPart(UriPartial.Authority))
                break;
            Append(manifest.Uri.Query);
        }
        return parameters.Count == originalCount ? target : new UriBuilder(target) { Query = string.Join('&', parameters) }.Uri;
    }
}

internal readonly record struct MeshVertex(Vector3 Position, Vector2 UV);

internal sealed record MeshSurface(double X, double Y, double Height, double MetersPerWorld,
    MeshVertex[] Vertices, int[] Indices, byte[] Pixels, uint PixelWidth, uint PixelHeight)
{
    internal Vector3 Minimum { get; init; } = new(float.MinValue);
    internal Vector3 Maximum { get; init; } = new(float.MaxValue);
}

// A global manifest has no single ground height. Keep a common, stable plane
// across refinements and small gestures, but not across trips between cities.
internal sealed class MeshGround
{
    private TileVector? _anchor;

    internal bool NeedsEstimate(MapScene scene) => _anchor is not { } anchor ||
        (TileVector.FromGeodetic(scene.Latitude, scene.Longitude, 0) + anchor * -1).Length > 1000;

    internal double? Estimate(MapScene scene, IEnumerable<Ogc3DMesh> meshes)
    {
        double x = MapCamera.LongitudeToWorldX(scene.Longitude);
        double y = MapCamera.LatitudeToWorldY(scene.Latitude);
        List<double> heights = [];
        foreach (var mesh in meshes)
        foreach (var surface in mesh.Surfaces)
        {
            double radius = 250 / surface.MetersPerWorld;
            for (int i = 0; i < surface.Vertices.Length; i += Math.Max(1, surface.Vertices.Length / 2048))
            {
                var p = surface.Vertices[i].Position;
                double dx = surface.X + p.X - x;
                dx -= Math.Round(dx);
                double dy = surface.Y + p.Y - y;
                if (dx * dx + dy * dy <= radius * radius)
                    heights.Add(surface.Height + p.Z * surface.MetersPerWorld);
            }
        }
        if (heights.Count < 16)
            return null;
        heights.Sort();
        _anchor = TileVector.FromGeodetic(scene.Latitude, scene.Longitude, 0);
        return heights[heights.Count / 10];
    }
}

internal sealed record Ogc3DMesh(MeshSurface[] Surfaces, string Copyright, long ByteSize, int Triangles)
{
    internal static string Credits(IEnumerable<Ogc3DMesh> meshes) =>
        string.Join("; ", meshes.SelectMany(m => m.Copyright.Split(';',
                StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal))
            .GroupBy(s => s, StringComparer.Ordinal).OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.Ordinal).Select(g => g.Key));

    internal static async Task<Ogc3DMesh> PrepareAsync(Ogc3DTileNode node, MeshTile mesh, CancellationToken token)
    {
        List<MeshSurface> surfaces = [];
        long bytes = 0;
        int triangles = 0;
        foreach (var part in mesh.Parts)
        {
            token.ThrowIfCancellationRequested();
            using var stream = new MemoryStream(part.Image, writable: false);
            using var input = stream.AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(input).AsTask(token);
            uint width = decoder.PixelWidth, height = decoder.PixelHeight;
            if (width is 0 or > 4096 || height is 0 or > 4096)
                throw new InvalidDataException($"Mesh texture is {width}x{height}; each dimension must be between 1 and 4096 pixels.");
            bytes += width * height * 4L + part.Positions.Length * 20L + part.Indices.Length * 4L;
            triangles += part.Indices.Length / 3;
            if (bytes > Ogc3DTileTree.MaxDecodedTileBytes || triangles > SplatCamera.MaxPoints)
                throw new InvalidDataException($"Decoded mesh uses {bytes} bytes and {triangles} triangles; limits are 64 MiB and {SplatCamera.MaxPoints} triangles.");
            var image = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
                new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage).AsTask(token);
            byte[] pixels = image.DetachPixelData();
            if (!MapRenderer.IsValidPixelBuffer(pixels, width, height))
                throw new InvalidDataException($"Decoded mesh texture has {pixels.Length} bytes; expected four bytes per pixel for {width}x{height} pixels.");

            // Project once in double precision. Retain only local offsets, not float ECEF coordinates.
            var t = part.Translation;
            var origin = node.Transform.Position(new(t.X, t.Y, t.Z));
            Ogc3DLocation Locate(Vector3 p) =>
                (origin + node.Transform.Direction(new(p.X, p.Y, p.Z))).ToGeodetic();
            var first = Locate(part.Positions[0]);
            // Pole vertices have arbitrary longitude. Unwrap continental
            // triangles around the tile, not around a possible polar vertex.
            double x = MapCamera.LongitudeToWorldX(node.Radius > 10000 ? node.Center.Longitude : first.Longitude);
            double y = MapCamera.LatitudeToWorldY(first.Latitude);
            // Polar caps can start exactly at a pole. Use the same latitude
            // limit for vertical scale as for the Mercator map plane.
            double latitude = Math.Clamp(first.Latitude, -MapCamera.MaximumLatitude, MapCamera.MaximumLatitude);
            double scale = 40075016.68557849 * Math.Cos(latitude * Math.PI / 180);
            MeshVertex[] vertices = new MeshVertex[part.Positions.Length];
            Vector3 min = new(float.MaxValue), max = new(float.MinValue);
            for (int i = 0; i < vertices.Length; i++)
            {
                if ((i & 1023) == 0)
                    token.ThrowIfCancellationRequested();
                var point = Locate(part.Positions[i]);
                double dx = MapCamera.LongitudeToWorldX(point.Longitude) - x;
                double dy = MapCamera.LatitudeToWorldY(point.Latitude) - y;
                Vector3 position = new((float)(dx - Math.Round(dx)), (float)dy, (float)((point.Height - first.Height) / scale));
                if (!float.IsFinite(position.LengthSquared()))
                    throw new InvalidDataException("Mesh vertex projects outside the finite map coordinate range. Check the mesh and tile transforms.");
                vertices[i] = new(position, part.TexCoords[i]);
                min = Vector3.Min(min, position);
                max = Vector3.Max(max, position);
            }
            surfaces.Add(new(x, y, first.Height, scale, vertices, part.Indices, pixels, width, height)
                { Minimum = min, Maximum = max });
        }
        return new(surfaces.ToArray(), mesh.Copyright, bytes, triangles);
    }
}
