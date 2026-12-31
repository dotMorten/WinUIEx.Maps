# ArcGIS vector tiles

An ArcGIS `VectorTileServer` URL points to a service description, not an individual tile or a style. The sample uses that description to configure a `TileLayer`, then changes its appearance without switching data sources.

## Create a layer from metadata

**WinUIEx.Maps.Extras** provides [ArcGISTileLayer](../../../../WinUIEx.Maps.Extras/ArcGISTileLayer.cs), a subclass of the SDK's `TileLayer`. Call its asynchronous factory from the UI thread:

```csharp
var layer = await ArcGISTileLayer.CreateAsync(ArcGISTileLayer.DefaultServiceUrl);
Map.Layers.Add(layer);
var defaultStyle = layer.StyleUrl;
```

`CreateAsync` reads the tile template, default style, tile dimensions and levels of detail from the service. It checks that the tiles are square and derives `MinSourceZoom` and `MaxSourceZoom` from the advertised levels. The [page](ArcGISVectorTilesPage.xaml.cs) keeps the style picker disabled until a layer is available and reports initialization failures separately.

## Restyle the same features

```csharp
layer.StyleUrl = ArcGISTileLayer.NightStyleUrl;
// Restore the service's original style:
layer.StyleUrl = defaultStyle;
```

Changing `StyleUrl` replaces the drawing rules, not the camera or the layer's position in `Map.Layers`. **Default**, **Night** and **Modern Antique** target the same data. A style from an unrelated service may refer to source layers or fields that do not exist in these tiles.

**Edit Map Style** opens the [shared editor](../../StyleEditor). Before saving a local copy, [OnlineStyle](../../StyleEditor/OnlineStyle.cs) resolves relative sprite and glyph URLs against the original style location. Otherwise the renderer would look for those resources beside the temporary file.

![ArcGIS vector tiles sample](https://github.com/user-attachments/assets/87d0f623-281a-4cc0-b8e4-16ec720c09a8)
