# 3D Tiles

Open **Maps → 3D Tiles** to explore the Zurich Gaussian splat survey. Choose **Denver – Mile High Stadium** to orbit the seating bowl or **CesiumJS Tower** to inspect a single object. The [page](Ogc3DTilesPage.xaml.cs) resets the camera and changes the source and credit on the same layer.

Save an Azure Maps key on **Home** before opening the page to show [satellite imagery](../Basemap) beneath the Gaussian splat scenes. The page uses `MapStyle.Satellite` with a key and `MapStyle.Blank` without one. The Azure key is assigned only to `Map.MapServiceToken`, never to the tileset URLs.

## Google Photorealistic 3D Tiles (optional, billable)

1. Enable the [Map Tiles API](https://developers.google.com/maps/documentation/tile/get-api-key) in a Google Cloud project with billing enabled. Restrict the key to that API.
2. Select **Google Maps 3D Tiles**, enter the key and choose **Set API Key**. This saves the key in Windows Credential Locker and refreshes the current view.
3. With a saved key, selecting this scene automatically loads Seattle and starts billable requests, even after restarting the app. Clear the field to unload the scene and delete the saved key.

This online-only scene shows a textured city mesh on `MapStyle.Blank`, even with an Azure key. The layer estimates local ground automatically as you travel. `MapControl` displays mesh copyright strings in its standard attribution area. The sample shows Google Maps branding below the map. Keep both visible and follow the [Map Tiles API policies](https://developers.google.com/maps/documentation/tile/policies), including restrictions on caching and offline use.

## Start with a tileset, not a tile template

Set `Ogc3DTilesLayer.Source` to the URI of a `tileset.json` document. Unlike an XYZ tile template, this document describes a hierarchy of spatial bounds and links to content or other tilesets. The root can describe the entire survey without containing anything to draw. As you zoom in, the renderer can request finer detail just for the visible area.

```csharp
var layer = new Ogc3DTilesLayer
{
    Source = tilesetUri,
    Attribution = credit,
    AttributionLink = itemUri,
};
Map.Layers.Add(layer);
```

The camera still needs to point at the scene. Denver uses the center of the root bounding box. Zurich opens at zoom 18 over a populated detail tile at **47.371896°, 8.536963°** rather than the center of the whole survey.

For Tower, the root box is in local coordinates: apply the root transform to the full center, including its 2,566.35 m local Z offset, before converting the Earth-centered point to WGS84 latitude and longitude. The result is **44.516825421°, −93.171520450°**. Zoom 20.5 frames this much smaller scene.

## Read a tileset from disk

Choose a **local** scene and select **Download** once. [SavedTileset](SavedTileset.cs) saves the publisher's original files in the app's local cache. Tower uses the original `tileset.json` and `0/0.glb` folder layout (7.5 MB). Driva Bridge and McDowell County Courthouse are complete, prebuilt `.3tz` archives. No tiles are generated or repackaged. Select a saved scene again to open it without downloading, or choose **Delete download** to remove it.

```csharp
layer.Source = new Uri(@"C:\Maps\Tower\tileset.json");
// Alternatively, open an archive directly without extracting it:
layer.Source = new Uri(@"C:\Maps\Driva.3tz");
```

For a directory or `.3tz` URI, the layer looks for `tileset.json` at the root. It resolves relative links against each containing manifest, including nested tilesets. Links must stay inside the directory or archive and cannot switch to a network service. The same camera, detail selection and glTF decoder apply as for HTTP sources. The saved 3D layer works offline; the separate Azure basemap still needs network access. Set `Map.MapStyle = MapStyle.Blank` to avoid basemap requests.

## What gives the scene depth?

Each splat represents a soft patch of color with a position, size, orientation and opacity. Viewed together, the overlapping patches reproduce surfaces. Unlike [extruded vector buildings](../../CustomOnlineData/OpenStreetMap3DVectorTiles), the stadium seats and walls do not come from height rules in a map style.

Tower stores 286,868 splats in one GLB. Its degree-three spherical harmonics let a splat’s color vary with the viewing direction. Orbit the tower to see how the view changes without loading a more detailed child tile.

The splat examples use SPZ-compressed Gaussian splats in glTF content. Support for this profile does not imply support for every 3D Tiles format. The layer aligns the survey to a flat map using one estimated ground elevation, so sloping streets may not line up everywhere.

## Data and credits

- [Denver Mile High Stadium](https://www.arcgis.com/home/item.html?id=a1edea97b7be4324b32bff4619595978) — ArcGIS Reality. The public item lists no specific terms of use.
- [Zurich](https://www.arcgis.com/home/item.html?id=34215399d6f346f3a2328fa243c87fd7) — Data courtesy of Wingtra. The item is marked “Public demo”.
- [CesiumJS Tower](https://github.com/CesiumGS/cesium/tree/cfb746ade06198cbd4f20a7541c90ed2e4675d5d/Specs/Data/Cesium3DTiles/GaussianSplats/tower) — CesiumJS Contributors. The sample uses a pinned revision of the CesiumJS test data. See the [repository license](https://github.com/CesiumGS/cesium/blob/cfb746ade06198cbd4f20a7541c90ed2e4675d5d/LICENSE.md).
- [Driva Bridge](https://www.arcgis.com/home/item.html?id=3f5ec74c4e664988ba2a5115e9e5cd9d) — StatnettKart, 38.8 MB.
- [McDowell County Courthouse](https://www.arcgis.com/home/item.html?id=5fae51fb43bc462296fb86ff71ae2cd8) — justin_Region1, 40.3 MB.

No datasets are bundled with the sample. Check the linked sources and applicable service terms before reusing the data.

**WinUIEx.Maps.Extras:** Not required. The source URLs, camera presets and credits belong to this sample. The core layer takes a standard `Uri` for both ArcGIS and GitHub-hosted tilesets.
