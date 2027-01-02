# OGC 3D Tiles

Use `Ogc3DTilesLayer` to display a georeferenced 3D scan on a `MapControl`.
Textured meshes drape imagery over triangles. Gaussian splats are soft, overlapping patches of color that reproduce the surfaces
of a scene when viewed together. Unlike extruded vector buildings, they do not
require a style that defines building heights.

## Display a tileset

Start with a [map named `Map`](getting-started.md). Set `Source` to the absolute
HTTP or HTTPS URI of the tileset manifest, not an XYZ URL template or an individual
`.glb` file. The manifest describes the bounds of each tile and links to its content
or to another tileset.

Adding the layer does **not** move the camera. Replace the example URI and coordinates
below with your manifest and a point inside your scan. Run this code on the UI thread.

```csharp
using Windows.Devices.Geolocation;
using WinUIEx.Maps;

Map.MapStyle = MapStyle.Blank;
Map.Center = new Geopoint(new BasicGeoposition
{
    Latitude = 47.371896,
    Longitude = 8.536963
});
Map.ZoomLevel = 18;
Map.Pitch = 45;

var scan = new Ogc3DTilesLayer
{
    Source = new Uri("https://example.com/survey/tileset.json")
};
Map.Layers.Add(scan);
```

`MapStyle.Blank` displays the scan without an Azure Maps key. To see imagery under
the scan, configure `MapServiceToken` and use `MapStyle.Satellite` instead.
Set `Attribution` and `AttributionLink` on the layer to credit the data provider.
The map automatically includes the `asset.copyright` strings from visible mesh
tiles in its attribution, ordered by the number of tiles crediting each source.

Set `HttpRequestTransform` before `Source` to modify each outgoing
`Windows.Web.Http.HttpRequestMessage`. For example, to add an API key header:

```csharp
scan.HttpRequestTransform = request => request.Headers.Append("X-Api-Key", apiKey);
```

For query-based authentication, assign a new `request.RequestUri` using
`UriBuilder`, preserving existing parameters. The callback runs synchronously
on worker threads and can be called concurrently. With a transform, only
same-origin HTTPS requests are allowed, redirects are rejected, and child links
inherit missing manifest parameters before the callback runs. Local files bypass
the callback. Clear `Source` and `HttpRequestTransform` before switching providers.

## Explore the scene

Hold **Shift** and drag with the left mouse button to orbit around the point
where you started the drag. Drag horizontally to rotate and upward to increase
pitch. Panning, orbiting and wheel zoom use the surface under the pointer, including
rooftops. For Gaussian splats, the map estimates surface depth from the opacity of
overlapping splats. Empty space falls back to the flat map plane.

As you zoom in, the layer requests finer detail for visible parts of the scene.
Coarser tiles remain visible while their replacements load. If the map looks empty,
check that the camera is over a populated part of the scan. The center of the
tileset's overall bounds may fall in a gap.

Like other [map layers](configuration-and-accessibility.md), the scan follows
`Map.Layers` order. Add a map elements layer after the scan to draw markers above
it. Use `IsVisible` to hide the scan or reduce `Opacity` to compare it with the
basemap.

## Open a local tileset

Change `Source` on the same layer to switch datasets. Use a file URI for a local
manifest, a directory, or a `.3tz` archive:

```csharp
scan.Source = new Uri(@"C:\Maps\Survey\tileset.json");
```

For a directory or archive, the layer looks for `tileset.json` at the root.
You can open an archive directly without extracting it:

```csharp
scan.Source = new Uri(@"C:\Maps\Survey.3tz");
```

Keep the original folder structure. Each local manifest resolves relative links
from its own location, and all links must stay inside the tileset directory or
archive. Use `MapStyle.Blank` to avoid network requests for an Azure basemap.
Set `scan.Source = null` to clear the scene without removing the layer.

## Supported content

The layer supports a subset of [OGC 3D Tiles 1.1](https://docs.ogc.org/cs/22-025r4/22-025r4.html):

- Explicit 1.0 or 1.1 hierarchies with oriented box bounds, `REPLACE` refinement, and
  links to external tilesets.
- Gaussian splats compressed with SPZ v3 in binary glTF (`.glb`) content.
- Opaque triangle meshes in `.glb` files with embedded PNG or JPEG base color textures.

Draco-only geometry, implicit tiling, `ADD` refinement, and picking individual
features are not supported. The layer estimates one ground elevation for the entire scan to
align it with the flat map. On sloping terrain, streets may not line up with the
basemap everywhere. For global mesh tilesets, the layer estimates ground from
nearby vertices and updates it after the center moves more than a kilometer.

See the [3D Tiles sample](../Samples/MapSample/Samples/Maps/Ogc3DTiles/README.md)
for working datasets, camera positions, and offline downloads.
