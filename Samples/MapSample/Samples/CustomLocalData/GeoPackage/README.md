# GeoPackage

GeoPackage files can contain feature tables, tile imagery, or both. **WinUIEx.Maps.Extras** separates reading the database from displaying it. [GeoPackageSource](../../../../WinUIEx.Maps.Extras/GeoPackageSource.cs) describes the data available to tile requests. [GeoPackageLayer](../../../../WinUIEx.Maps.Extras/GeoPackageLayer.cs) connects the selected data to `MapControl.Layers`.

## Select the data the style needs

Choose **New York** in [GeoPackagePage](GeoPackagePage.xaml.cs). The [shared viewer](../NewYorkView.xaml.cs) opens the database and selects tables on a worker thread. Create and add the layer back on the UI thread:

```csharp
var source = await Task.Run(
    () => NewYorkData.OpenGeoPackage(path, status, token), token);
var layer = new GeoPackageLayer(source, NewYorkStyle.GeoPackage)
{
    TileSize = 512, MinSourceZoom = 13, MinZoom = 14, MaxSourceZoom = 20,
};
Map.Layers.Add(layer);
```

[NewYorkData.OpenGeoPackage](../../../Providers/NewYorkData.cs) is a sample helper. It calls `GeoPackageSource.Open` to read the catalog, then `SelectTables` to choose `multipolygons`, `lines` and the attributes used by the style. For buildings it computes a `height` attribute from `other_tags`. That lets an extrusion rule use a number instead of parsing tags while drawing.

`MinZoom` controls when the layer appears on the map. `MinSourceZoom` and `MaxSourceZoom` bound the tile levels the layer produces. A visible layer with missing features is a reason to check the style's `source-layer` names and selected fields, not just the zoom settings.

## Combine adjacent files

Choose **USGS** and download maps for a US location. [UsgsTopo](UsgsTopo.cs) opens each package with its geographic bounds. [UsgsTopoPage](UsgsTopoPage.xaml.cs) passes the collection to `new GeoPackageLayer(packages, styleJson)`. If a tile crosses a file boundary, the layer combines features from the intersecting packages into one tile. Adding a separate layer for every file is unnecessary.

[VectorStyleBuilder](../../../../WinUIEx.Maps.Extras/VectorStyleBuilder.cs) builds the initial JSON. The [style editor](../../StyleEditor) calls `SetStyle` to redraw the selected features. Changing the selection of files instead requires a new layer; the page carries the current `StyleJson` over to it. For a selected **raster** table, use `new GeoPackageLayer(source)` without a vector style.

![GeoPackage sample](https://github.com/user-attachments/assets/3c0e5444-6f90-4849-a7de-c94b96e9a463)
