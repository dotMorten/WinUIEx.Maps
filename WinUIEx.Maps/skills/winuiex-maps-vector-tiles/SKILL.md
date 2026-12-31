---
name: winuiex-maps-vector-tiles
description: Render and restyle hosted MVT/PBF vector tiles in WinUIEx.Maps. Use for Mapbox style JSON, missing labels or sprites, authenticated resources, OpenFreeMap and 3D building extrusions.
---

# Pair vector tiles with their style

Use `WinUIEx.Maps.TileLayer` with **both** URLs. A null `StyleUrl` selects
raster decoding even if the tile URL ends in `.pbf`. Replace these example
URLs, dimensions and zoom limits with the service metadata:

```csharp
using WinUIEx.Maps;

var streets = new TileLayer(new TileLayerOptions
{
    TileUrl = "https://tiles.example.com/{z}/{x}/{y}.pbf",
    StyleUrl = "https://tiles.example.com/styles/day/style.json",
    TileSize = 512,
    MaxSourceZoom = 14
});
Map.Layers.Add(streets);
```

Use `MapStyle.Blank` to replace Azure. Supply the provider's `Attribution`
and `AttributionLink`. Switch styles on the UI thread by assigning a compatible
URL to `streets.StyleUrl`; don't add a second opaque layer.
`StyleUrl` accepts a local `file:///` URI as well as HTTP(S). Local styles can
use relative or absolute local sprite and glyph paths. Remote styles cannot
load local files, and `TileUrl` still requires HTTP(S).

- **Background but no features:** compare each style `source-layer`, filter,
  property name and zoom range with the actual MVT schema. Unsupported style
  expressions or layer types can be skipped. Start with one unfiltered line or fill.
- **Missing text or icons:** resolve glyph ranges and sprite JSON/images relative
  to the style URL. `RequestHeaders` are limited to configured tile and style
  origins. Don't forward credentials to arbitrary origins named in downloaded JSON.
- **Flat buildings:** use classic `fill-extrusion` with height and base in meters.
  Check that the tiles contain building polygons at the current zoom, then pitch
  and rotate the camera to see walls. Extrusions do not provide terrain or shadows.

For generated geometry or local MVT bytes use `TileLayerBase` and inline style
JSON instead. The hosted style resource rules do not apply to inline styles.

[Vector style guide](../../../docs/custom-vector-tiles.md) |
[Style switching and ArcGIS Vector Tile Services](../../../Samples/MapSample/Samples/CustomOnlineData/ArcGISVectorTiles/ArcGISVectorTilesPage.xaml.cs) |
[3D buildings](../../../Samples/MapSample/Samples/CustomOnlineData/OpenStreetMap3DVectorTiles/OpenStreetMap3DVectorTilesPage.xaml.cs)
