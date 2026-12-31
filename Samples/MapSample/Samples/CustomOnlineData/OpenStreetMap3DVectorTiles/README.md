# OpenStreetMap 3D vector tiles

Vector tiles separate **what is on the map** from **how it is drawn**. `TileLayerOptions.TileUrl` locates geometry and attributes, while `StyleUrl` locates the JSON rules that turn those features into roads, buildings and labels. This sample uses OpenFreeMap data with a blank Azure basemap, so it needs no Azure key.

## Connect the data and style

[CreateLayer](OpenStreetMap3DVectorTilesPage.xaml.cs) configures a 512-pixel tile grid with `MaxSourceZoom = 14`. The page starts at camera zoom 16. These are different quantities: the source limit caps the detail requested from the server, while the camera determines the view. The renderer can continue drawing the vector geometry as you zoom in.

```csharp
Map.ZoomLevel = 16;
Map.Pitch = 55;
Map.Heading = 20;
var layer = CreateLayer();
Map.Layers.Add(layer);
Editor.Bind(Map, layer);
```

## What makes a building three-dimensional?

A `fill-extrusion` style layer selects building polygons by `source-layer` and filter. Its height and base rules determine where the roof and walls appear. `Pitch` tilts the view so you can see the walls; it does not give flat polygons height. Set pitch to zero, then tilt again to see the difference.

Choose **Edit Map Style** and change the extrusion color. The [sample editor](../../StyleEditor/OnlineStyle.cs) writes an edited style to a temporary file and updates `layer.StyleUrl`. The tile template stays the same. When adapting a style, match its source-layer names and height attributes to the actual dataset. The [Identify sample](../../Interaction/Identify) uses the same layer to inspect those attributes.

**WinUIEx.Maps.Extras:** The [shared editor](../../StyleEditor) references Extras for vector source metadata. The online tile layer itself uses only the core SDK.

![OpenStreetMap 3D vector tiles sample](https://github.com/user-attachments/assets/5fdb8d28-7d8f-4162-9d5d-7b370fbb52cf)
