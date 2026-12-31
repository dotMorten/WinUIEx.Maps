---
name: winuiex-maps-raster-tiles
description: Add HTTP image tiles to WinUIEx.Maps. Use for XYZ, TMS, quadkey, OpenStreetMap, geographic coverage, attribution, flipped rows or missing raster tiles.
---

# Configure a raster TileLayer

Use `MapStyle.Blank` for a standalone custom basemap. For an overlay, keep the
existing basemap and add the layer below any application markers. Replace the
example template and attribution with the provider's published values:

```csharp
using WinUIEx.Maps;

var imagery = new TileLayer(new TileLayerOptions
{
    TileUrl = "https://tiles.example.com/{z}/{x}/{y}.png",
    TileSize = 256,
    MaxSourceZoom = 18
})
{
    Attribution = "Example Maps",
    AttributionLink = new System.Uri("https://example.com/attribution")
};
Map.Layers.Add(imagery);
```

Leave `StyleUrl` null. Use absolute HTTP(S) templates, preferably HTTPS.
For files or a database, use `TileLayerBase` instead of a `file:` URL.

If tiles are missing or misplaced, check in this order:

1. Match `TileSize` to the actual square image dimensions. A mismatch rejects
   the image and the size also affects source zoom selection.
2. XYZ rows start at the top. Set `IsTMS = true` for bottom-up rows. For other
   services check whether the template needs `{quadkey}` or `{bbox-epsg-3857}`.
3. Set `MinSourceZoom` and `MaxSourceZoom` to available levels. To keep scaling
   the last level, don't set `MaxZoom` to that level: the display interval is
   `MinZoom <= zoom < MaxZoom`.
4. Check `TileLayerBounds(west, south, east, north)` in degrees. A single
   bounds value cannot cross the antimeridian.

Keep attribution visible. Before using public OpenStreetMap servers, check the
usage policy linked in the guide, including identification and caching. Don't
bulk download or prefetch from them.

[Raster guide and provider policy](../../../docs/custom-raster-tiles.md) |
[OpenStreetMap sample](../../../Samples/MapSample/Samples/CustomOnlineData/OpenStreetMap/OpenStreetMapPage.xaml.cs)
