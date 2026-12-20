namespace WinUIEx.Maps.Rendering;

internal sealed partial class MapRenderer
{
    private static void BuildIdentifyElements(
        IdentifyFrame frame, IdentifyLayer layer, MapScene scene, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        double opacity = layer.Layer.Opacity;
        if (!layer.Layer.IsVisible || (float)opacity <= 0)
            return;

        int layerIndex = layer.Layer.LayerIndex;
        MapIconSnapshot[] icons = layer.Icons;
        MapGeometrySnapshot[] geometries = layer.Geometries;
        int iconIndex = FindFirstLayerIcon(icons, layerIndex);
        int geometryIndex = FindFirstLayerGeometry(geometries, layerIndex);
        MapGeometryCamera camera = new(scene.Longitude, scene.Latitude, scene.Zoom,
            scene.Heading, scene.ViewportWidth, scene.ViewportHeight, scene.Pitch);
        MapElementIdentifySource source = new(scene.ViewportWidth, scene.ViewportHeight);

        // Match DrawMapElements' ordering, including icons interleaved with geometry.
        while (IsLayerIcon(icons, iconIndex, layerIndex) ||
            IsLayerGeometry(geometries, geometryIndex, layerIndex))
        {
            token.ThrowIfCancellationRequested();
            if (IsLayerIcon(icons, iconIndex, layerIndex) &&
                (!IsLayerGeometry(geometries, geometryIndex, layerIndex) ||
                 icons[iconIndex].OrderIndex < geometries[geometryIndex].OrderIndex))
            {
                ref readonly MapIconSnapshot icon = ref icons[iconIndex++];
                if (icon.IsEnabled && layer.Textures.TryGetValue(icon.TextureId, out var pixels) &&
                    MapCamera.TryProjectLocation(icon.Longitude, icon.Latitude,
                        scene.Longitude, scene.Latitude, scene.Zoom, scene.ViewportWidth,
                        scene.ViewportHeight, scene.Heading, scene.Pitch, out MapViewportPoint point))
                {
                    source.AddIcon(icon, GetMapIconTopLeft(point, icon), pixels);
                }
                continue;
            }

            ref readonly MapGeometrySnapshot geometry = ref geometries[geometryIndex++];
            if (!geometry.IsEnabled)
                continue;
            if (geometry.IsPolygon && geometry.FillColor.ToVector(opacity).W > 0)
                source.AddTriangles(geometry,
                    MapGeometryOperations.BuildFillTriangles(geometry.Geometry, camera), token);
            if (geometry.StrokeThickness > 0 && geometry.StrokeColor.ToVector(opacity).W > 0)
            {
                token.ThrowIfCancellationRequested();
                source.AddTriangles(geometry, MapGeometryOperations.BuildStrokeTriangles(
                    geometry.Geometry, geometry.IsPolygon, geometry.StrokeThickness,
                    geometry.StrokeDashed, camera), token);
            }
        }
        if (!source.IsEmpty)
            frame.Add(source);
    }
}
