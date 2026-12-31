# Custom image tiles

Use a `TileLayer` when a server can supply a map image for a zoom level, column and row. The control works out which tiles cover the viewport as the camera changes. Your code supplies the addressing scheme, not a list of downloads.

## Describe the tile grid

The [XAML](OpenStreetMapPage.xaml) sets `MapStyle="Blank"` so no Azure basemap loads underneath the custom layer. The [page constructor](OpenStreetMapPage.xaml.cs) adds the layer on the UI thread:

```csharp
var options = new TileLayerOptions
{
    TileUrl = "https://tile.openstreetmap.org/[level]/[column]/[row].png",
    TileSize = 256,
    MaxSourceZoom = 19,
};
Map.Layers.Add(new TileLayer(options, "openstreetmap-sample")
{
    Attribution = "© OpenStreetMap contributors",
    AttributionLink = new Uri("https://www.openstreetmap.org/copyright"),
});
```

`[level]`, `[column]` and `[row]` correspond to `{z}`, `{x}` and `{y}`. For example, column 163 and row 357 at level 10 produce the path `/10/163/357.png`. `TileSize` must match the actual width and height of each image.

`MaxSourceZoom` limits **requests**, not the camera. Beyond level 19, the map can enlarge existing source tiles. Streets, labels and colors are already pixels in the PNG, so zooming in cannot reveal new detail or change their styling. Use [vector tiles](../OpenStreetMap3DVectorTiles) if you need to style individual features.

When changing providers, update the attribution and check the provider's usage policy. See [custom raster tiles](../../../../../docs/custom-raster-tiles.md) for more template options.

![Custom image tiles sample](https://github.com/user-attachments/assets/2077194a-fb2c-4557-bd88-eca74a75e609)
