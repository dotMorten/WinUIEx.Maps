# Shapefiles

A shapefile stores geographic records rather than ready-made map tiles. This sample uses **WinUIEx.Maps.Extras** to read USGS depth contours around Puerto Rico, select records for the visible tiles and draw the same line geometry differently according to depth.

## Open a source, then create a layer

Keep the files together. [ShapefileSource](../../../../WinUIEx.Maps.Extras/ShapefileSource.cs) reads geometry from `.shp`, record offsets from `.shx`, attributes from `.dbf` and checks the WGS 84 coordinate system in `.prj`. A spatial index narrows the search for each tile.

```csharp
var source = await Task.Run(
    () => new ShapefileSource(path, "CONTOUR", token), token);
var layer = new ShapefileLayer(source, UsgsBathymetry.Style)
{
    TileSize = 256, MaxSourceZoom = 12,
};
Map.Layers.Add(layer);
```

Here `path` is the `.shp` file. Open the source on a worker, then create the [ShapefileLayer](../../../../WinUIEx.Maps.Extras/ShapefileLayer.cs) on the UI thread. [UsgsBathymetry.OpenAsync](UsgsBathymetry.cs) also downloads and extracts the dataset on first use.

## Turn one attribute into several drawing rules

`CONTOUR` is the field used by the [style](UsgsBathymetry.cs). [VectorStyleBuilder](../../../../WinUIEx.Maps.Extras/VectorStyleBuilder.cs) builds separate `Line` rules for major contours, minor contours and the coastline. `In` filters choose records by depth, `Zoom` varies the line width and `LineLabel` combines the field value with a unit. The zero contour follows the coast, so the label rule excludes it.

Open **Edit Map Style** and change the coastline color. The [page](ShapefilePage.xaml.cs) passes `layer.SetStyle` to the [editor](../../StyleEditor), so the edit changes presentation without rewriting any files in the dataset. Tap a line to see the other direction: the [attribute overlay](../FeatureAttributesOverlay.xaml.cs) identifies the drawn feature and calls `GetFeatureAsync` to read its attributes.

![Shapefiles sample](https://github.com/user-attachments/assets/28a21437-c41a-421f-9b56-7568bba23dcd)
