# MBTiles

An MBTiles archive is a SQLite database of tiles that have already been cut to a grid. Unlike the [GeoPackage feature example](../GeoPackage), this sample does not need to select tables of roads or buildings and generate geometry for each request. It reads a vector tile by its grid coordinates and applies a style to the features inside it.

## Add an archive to the map

[MBTilesPage](MBTilesPage.xaml.cs) opens the [shared New York viewer](../NewYorkView.xaml.cs) in MBTiles mode. Once the [download helper](../../../Providers/NewYorkData.cs) has prepared the file, the viewer uses **WinUIEx.Maps.Extras**' [MBTilesLayer](../../../../WinUIEx.Maps.Extras/MBTilesLayer.cs):

```csharp
var tiles = new MBTilesLayer(path, NewYorkStyle.Shortbread)
{
    MaxSourceZoom = 14,
};
Map.Layers.Add(tiles);
```

`path` identifies the local database, not a tile URL. `MaxSourceZoom` matches the highest level in this archive. Use your archive's metadata rather than copying 14 to another dataset.

## How a tile request reaches SQLite

`MBTilesLayer` derives from `TileLayerBase`. Its request handler looks up `zoom_level`, `tile_column` and `tile_row`. The map counts rows from the top; standard MBTiles uses TMS rows counted from the bottom. At zoom `z` there are `2^z` rows, so the database row is `(1 << z) - 1 - y`. At zoom 2, map row 0 becomes database row 3.

The handler calls `SetEmpty()` for a missing tile or `SetVectorTile(...)` with the tile bytes after decompressing gzip if needed. The map handles vector rendering.

## Match the style to the archive

[NewYorkStyle.Shortbread](../../../Providers/NewYorkStyle.cs) uses [VectorStyleBuilder](../../../../WinUIEx.Maps.Extras/VectorStyleBuilder.cs) to target the archive's layer names and attributes. The [style editor](../../StyleEditor) reads `tiles.StyleJson` and calls `tiles.SetStyle(json)` on the UI thread. That changes how the map draws the data without modifying the database. A style for a different tile schema can leave features invisible even when the SQL query succeeds.

![MBTiles sample](https://github.com/user-attachments/assets/ab1f8771-8657-4f07-98cb-73eba975ddd8)
