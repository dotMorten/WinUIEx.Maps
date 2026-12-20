using System.Numerics;

namespace WinUIEx.Maps.Rendering;

internal sealed partial class MapRenderer
{
    private sealed partial class IdentifyLayer
    {
        internal IdentifyExtrusionSnapshot? Extrusions;
        internal bool ExtrusionsCurrent;
    }

    private readonly record struct IdentifyExtrusionPart(int Order, long Texture, double Width, double Height);
    private readonly record struct IdentifyExtrusionDraw(VectorTileInstanceKey Instance,
        IdentifyExtrusionPart Part, ReliefRectangle Clip);
    private sealed record IdentifyExtrusionSnapshot(VectorStyleAssets Assets, double MeshZoom,
        Dictionary<TileId, VectorTileFeatureCollection> Tiles, List<IdentifyExtrusionDraw> Draws);

    private void CaptureIdentifyExtrusions(IdentifyLayer layer, MapScene scene)
    {
        long id = layer.Layer.RuntimeId;
        if (_extrusions is null || !_extrusions.Frames.TryGetValue(id, out var frame) ||
            !_rasterLayers.TryGetValue(id, out var state) || frame.Key.Generation != state.Generation ||
            frame.Assets != state.VectorStyleAssets)
            return;

        layer.ExtrusionsCurrent = frame.Key.VectorTileVersion == _vectorTileVersion &&
            frame.Key.SceneVersion == state.SceneVersion && frame.Key.Zoom == scene.Zoom;
        if (frame.Batches.Length == 0)
            return;

        // A fallback parent or wrapped copy can be drawn outside the ordinary
        // visible tile list. Never pass its GPU buffer or mutable cache entry out.
        Dictionary<TileId, VectorTileFeatureCollection> tiles = [];
        List<IdentifyExtrusionDraw> draws = new(frame.Batches.Length);
        foreach (var (instance, part, clip) in frame.Batches)
        {
            if (part.Buffer.Count == 0 || (part.TextureId != 0 && !layer.Textures.ContainsKey(part.TextureId)))
                continue;
            TileId tileId = instance.Tile.Id;
            if (!tiles.ContainsKey(tileId))
            {
                if (!_vectorTiles.TryGetValue(instance.Tile, out var tile) ||
                    frame.Meshes[tileId].Identity != tile.ExtrusionIdentity)
                    continue;
                tiles.Add(tileId, tile.IdentifyFeatures);
            }
            draws.Add(new(instance, new(part.Order, part.TextureId, part.PatternWidth, part.PatternHeight), clip));
        }
        if (draws.Count != 0)
            layer.Extrusions = new(frame.Assets, frame.Key.Zoom, tiles, draws);
    }

    private static void BuildIdentifyExtrusions(IdentifyFrame frame, IdentifyLayer layer, MapScene scene,
        NonTextFeatures? drawn, CancellationToken token)
    {
        if (layer.Extrusions is not { } snapshot ||
            !snapshot.Assets.CanReuseExtrusionMembership(snapshot.MeshZoom, scene.Zoom))
            return;

        double worldSize = MapCamera.TileSize * Math.Pow(2, scene.Zoom);
        double centerX = MapCamera.LongitudeToWorldX(scene.Longitude) * worldSize;
        double centerY = MapCamera.LatitudeToWorldY(scene.Latitude) * worldSize;
        double heading = scene.Heading * Math.PI / 180, pitch = scene.Pitch * Math.PI / 180;
        double zoom = snapshot.Assets.GetStyleZoom(scene.Zoom);
        Dictionary<(TileId, IdentifyExtrusionPart), ExtrusionIdentifyMesh> meshes = [];
        foreach (var (id, features) in snapshot.Tiles)
        {
            token.ThrowIfCancellationRequested();
            // Resolve at the zoom used to upload the geometry, not the camera's
            // current zoom while replacement meshes are still being prepared.
            var resolution = snapshot.Assets.ResolveExtrusions(features, snapshot.MeshZoom);
            Dictionary<VectorTilePolygon, VectorTileFeature> owners = new(ReferenceEqualityComparer.Instance);
            foreach (var feature in features.Features)
            {
                token.ThrowIfCancellationRequested();
                foreach (var polygon in feature.Polygons)
                    owners[polygon] = feature;
            }
            foreach (var group in resolution.Extrusions.GroupBy(item => new IdentifyExtrusionPart(
                item.Order, item.Paint.TextureId, item.Paint.PatternWidth, item.Paint.PatternHeight)))
            {
                if (group.Key.Texture != 0 && !layer.Textures.ContainsKey(group.Key.Texture))
                    continue;
                using ExtrusionMeshBuffer buffer = new();
                List<ExtrusionIdentifyMesh.Range> ranges = [];
                foreach (var item in group)
                {
                    int start = buffer.Count;
                    VectorExtrusionGeometry.Append(id, item, buffer, token, layer.Layer.TileSize);
                    if (buffer.Count != start)
                    {
                        var feature = owners[item.Polygon];
                        ranges.Add(new(start, buffer.Count, feature));
                    }
                }
                if (ranges.Count != 0)
                    meshes.Add((id, group.Key), new(buffer.PendingVertices, ranges, group.Key.Texture != 0, token));
            }
        }

        foreach (var style in snapshot.Assets.ExtrusionLayers)
        {
            token.ThrowIfCancellationRequested();
            if (style.EvaluateVisibility(zoom) != VectorStyleVisibilityResult.Visible ||
                !style.TryEvaluateLayer(zoom, out var paint) || paint.Opacity == 0)
                continue;
            // Undo the same viewport translation and pattern offsets used by DrawExtrusionStyle.
            double tx = paint.TranslateX, ty = paint.TranslateY;
            if (paint.ViewportTranslation)
            {
                var (sin, cos) = Math.SinCos(heading);
                (tx, ty) = (tx * cos - ty * sin, tx * sin + ty * cos);
            }
            List<ExtrusionIdentifyBatch> batches = [];
            foreach (var (instance, part, clip) in snapshot.Draws)
            {
                if (part.Order != style.Order || !meshes.TryGetValue((instance.Tile.Id, part), out var mesh))
                    continue;
                if (drawn is not null)
                    mesh.CollectOwners(drawn);
                double size = worldSize / Math.Pow(2, instance.Tile.Id.Zoom);
                Vector4 origin = new((float)(instance.WorldX * size - centerX + tx),
                    (float)(instance.Tile.Id.Y * size - centerY + ty), (float)size, 0);
                Vector4 bounds = new((float)clip.Left, (float)clip.Top, (float)clip.Right, (float)clip.Bottom);
                batches.Add(new(mesh, origin, bounds,
                    new((float)(size / layer.Layer.TileSize),
                        part.Width > 0 ? (float)(instance.WorldX * size % part.Width / part.Width) : 0,
                        part.Height > 0 ? (float)(instance.Tile.Id.Y * size % part.Height / part.Height) : 0, 0),
                    layer.Textures.GetValueOrDefault(part.Texture)));
            }
            if (batches.Count > 0)
                frame.AddGeometry(style.Order, new ExtrusionIdentifySource(batches.ToArray(),
                    scene.ViewportWidth, scene.ViewportHeight, heading, pitch));
        }
    }
}
