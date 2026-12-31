# Custom vector tiles

The same `TileLayer` used for raster sources can display Mapbox Vector Tile (MVT) PBF data.
Set both `TileUrl` and `StyleUrl`; no separate vector-layer type or renderer is required.
If your application supplies the data instead of a URL template, use
[`TileLayerBase`](#8-supply-your-own-tile-data) to return geometry, MVT bytes, or images.

## 1. Add a vector tile layer

Start with a blank map:

```xml
<maps:MapControl
    x:Name="Map"
    MapStyle="Blank" />
```

Configure an MVT endpoint and style:

```csharp
using WinUIEx.Maps;

TileLayer vectorLayer = new(
    new TileLayerOptions
    {
        TileUrl = "https://tiles.example.com/{z}/{x}/{y}.pbf",
        StyleUrl = "https://tiles.example.com/styles/road/style.json",
        TileSize = 512,
        MinSourceZoom = 0,
        MaxSourceZoom = 16,
    },
    id: "custom-vector")
{
    Attribution = "Example Maps",
    AttributionLink = new Uri("https://example.com/attribution"),
};

Map.Layers.Add(vectorLayer);
```

When `StyleUrl` is non-null, `TileUrl` is interpreted as an MVT PBF template. When
`StyleUrl` is null, the same layer is treated as a raster image source.

Use the tile size and zoom range documented by the service. For metadata-driven services,
read these values from the service instead of guessing.

## 2. Provide a compatible style

`StyleUrl` must return a Mapbox Style Specification JSON document. See the official
[Mapbox Style Specification](https://docs.mapbox.com/style-spec/guides/).

The style can reference:

- Sprite JSON and sprite atlas images.
- Glyph PBF range templates.
- Relative or absolute HTTP/HTTPS resource URLs.
- Source layers and properties contained in the MVT data.

For HTTP(S) styles, relative sprite and glyph URLs resolve from the style URL.
`StyleUrl` also accepts an absolute local file URI, for example
`new Uri(Path.GetFullPath("style.json")).AbsoluteUri`. Use UTF-8 JSON (at most 4 MiB).
A local style can reference absolute HTTP(S) URLs, local file URIs or paths relative to
the style file. For example, `"sprite": "icons/sprite"` loads `icons/sprite.json` and
`icons/sprite.png`, and `"glyphs": "fonts/{fontstack}/{range}.pbf"` loads ranges such
as `fonts/Roboto Regular/0-255.pbf`. Remote styles cannot read local files. `TileUrl` still requires
HTTP(S). Files are not watched: write a revised style to a new file and assign its URI
to `StyleUrl`. Keep the current file available while the layer is in use.

WinUIEx.Maps intentionally implements a subset of the Style Specification. It supports the
background, circle, fill, fill-extrusion, line, and symbol behavior used by its renderer, including many
expressions (including numeric `+` and `*`), legacy stop functions, text and icon tokens,
sprites, glyphs, collision, line
decorations, and common advanced line and symbol properties. Unsupported layer types,
properties, or expressions are skipped rather than treated as full Mapbox compatibility.
Test every style used by the application.

Use `["to-number", ["get", "height"], 0]` to convert a numeric string such as
`"45.8"` to a number. Unlike `number`, which checks the type, `to-number` tries
each input in order until conversion succeeds. A missing property, `null`, `false`,
or an empty string converts to zero; `true` converts to one. A string with units
such as `"45.8 m"` needs preprocessing or a fallback.

Classic `fill-extrusion` layers render depth-tested building roofs and walls using
meter-based height and base values, color, opacity, patterns, translation, vertical
gradients, and root style lighting. Labels and icons remain overlays. Terrain, shadows,
modern material effects, and timed paint transitions are not supported.

Symbols and complete labels may cross tile boundaries. Collision handling is shared across
the visible tiles, so `symbol-avoid-edges` is parsed for compatibility but its tile-local
restriction is ignored. This prevents city names and other labels from losing individual
letters or disappearing at tile edges as the map zooms or rotates. Viewport clipping and
the style's overlap, placement, and priority rules still apply.

Standalone point and line text draws above all tile layers, including opaque overlays,
but below map elements. When standalone labels collide, later layers take priority over
earlier ones, including the Azure base map. Icons, circles, and text grouped with an
icon (such as a road shield) stay in their original layer. Labels baked into raster
images cannot be separated. Use `MapStyle.Blank` when replacing the entire base map.

When zooming into unloaded areas, cached coarse fills and roads remain visible until
replacement coverage arrives. Previously drawn fallback geometry retains its last drawable
styling, while active tiles continue evaluating styles at the current zoom. Tile loading
continues during navigation; fallback retention does not increase the cache budgets.

## 3. Add headers and source limits

```csharp
TileLayer vectorLayer = new(new TileLayerOptions
{
    TileUrl = "https://tiles.example.com/{z}/{x}/{y}.pbf",
    StyleUrl = "https://tiles.example.com/styles/default.json",
    RequestHeaders = new Dictionary<string, string>
    {
        ["Authorization"] = $"Bearer {token}",
    },
    Bounds = new TileLayerBounds(-125, 24, -66, 50),
    TileSize = 512,
    MinSourceZoom = 0,
    MaxSourceZoom = 16,
    MinZoom = 3,
    MaxZoom = 20,
});
```

Headers are sent only to the origins explicitly configured by `TileUrl` and `StyleUrl`.
They are not automatically forwarded to a different origin referenced by a downloaded
style. Configure each provider architecture accordingly and never embed credentials in
committed URLs.

## 4. Switch styles at runtime

One vector source can use another compatible style:

```csharp
vectorLayer.StyleUrl =
    "https://tiles.example.com/styles/night/style.json";
```

Changing only `StyleUrl` keeps decoded vector tiles, including cached fallback levels.
The map loads the new style and its resources, prepares symbols from the retained
features, and reuses compatible line and polygon buffers for palette changes. A new
generation rejects obsolete requests. Changing the tile template, grid, bounds,
subdomains, or request headers invalidates the tile data.

Style documents, sprites, glyphs, and uncached tiles may still need network
requests. Built-in Azure basemaps reload tiles on style changes because the
requested style affects which features Azure returns.

You can also control the entire layer:

```csharp
vectorLayer.Opacity = 0.8;
vectorLayer.IsVisible = true;
vectorLayer.FadeDuration = TimeSpan.FromMilliseconds(200);
```

## 5. Discover configuration from service metadata

Some services publish their tile template, default style, tile dimensions, zoom levels,
attribution, and resource base URL as metadata. Fetch and validate that metadata before
constructing the layer:

```csharp
ServiceMetadata metadata = await LoadAndValidateMetadataAsync(
    serviceUrl,
    cancellationToken);

TileLayer layer = new(new TileLayerOptions
{
    TileUrl = metadata.TileTemplate,
    StyleUrl = metadata.DefaultStyleUrl,
    RequestHeaders = metadata.RequestHeaders,
    TileSize = metadata.TileSize,
    MinSourceZoom = metadata.MinZoom,
    MaxSourceZoom = metadata.MaxZoom,
})
{
    Attribution = metadata.Attribution,
    AttributionLink = metadata.AttributionLink,
};
```

Validation should include:

- Absolute HTTP/HTTPS service and resource URLs.
- Bounded metadata response size.
- Square, supported tile dimensions.
- A non-empty ordered zoom range.
- Correct resolution of relative tile, style, sprite, and glyph resources.
- Provider-specific authentication and attribution rules.

See the [ArcGIS vector tile sample](../Samples/WinUIEx.Maps.Extras/ArcGISTileLayer.cs)
and the [ArcGIS Vector Tile Service REST documentation](https://developers.arcgis.com/rest/services-reference/enterprise/vector-tile-service/).

## 6. Layer custom vectors over Azure

Custom vectors do not require `MapStyle.Blank`. They can render above an Azure base map:

```csharp
Map.MapServiceToken = azureMapsKey;
Map.MapStyle = MapStyle.GrayscaleLight;
Map.Layers.Add(vectorLayer);
```

Public layers retain collection order above the hidden Azure layer. Use a blank style only
when no Azure base map is wanted.

## 7. OpenStreetMap with 3D buildings

Use `TileLayer` with [OpenFreeMap](https://openfreemap.org/) and the Liberty style
to display OpenStreetMap data with 3D buildings. With `MapStyle.Blank`, no Azure
Maps token is required.

<img width="642" height="433" alt="Image" src="https://github.com/user-attachments/assets/a4c28949-4bac-467e-83d2-4b1841669a8e" />

Starting with the `Map` control above, configure the source:

```csharp

Map.Layers.Add(new TileLayer(
    new TileLayerOptions
    {
        TileUrl = "https://tiles.openfreemap.org/planet/20260913_164504_pt/{z}/{x}/{y}.pbf",
        StyleUrl = "https://tiles.openfreemap.org/styles/liberty",
        TileSize = 512,
        MaxSourceZoom = 14,
    },
    id: "openstreetmap-vector-sample")
{
    Attribution = "© OpenFreeMap · © OpenMapTiles · © OpenStreetMap contributors",
    AttributionLink = new Uri("https://openfreemap.org/"),
});
```

The tile template above points to a dated OpenFreeMap dataset. For a deployed
application, discover the current template and source limits from OpenFreeMap's
[TileJSON metadata](https://tiles.openfreemap.org/planet), following the metadata
validation guidance above, rather than assuming that dated endpoint is permanent.
Keep the provider and OpenStreetMap attribution visible.

See the [3D buildings sample](../Samples/MapSample/Samples/CustomOnlineData/OpenStreetMap3DVectorTiles/OpenStreetMap3DVectorTilesPage.xaml.cs).

## 8. Supply your own tile data

Derive from [`TileLayerBase`](../WinUIEx.Maps/TileLayerBase.cs) when tiles come from a
local file, a database, a custom transport, or a calculation. The map still schedules
requests, cancels obsolete work, caches results, and renders the layer in `Map.Layers`
order. You do not need to watch the camera or implement your own tile scheduler.

### Build vector geometry directly

This example draws a diagonal across each requested XYZ tile. The style's
`source-layer` must match the name passed to the builder.

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Geolocation;
using WinUIEx.Maps;

public sealed class TileDiagonalsLayer : TileLayerBase
{
    protected override string GetStyleJson() => """
        {
          "version": 8,
          "layers": [{
            "id": "diagonals", "type": "line", "source-layer": "diagonals",
            "paint": { "line-width": 2, "line-color": "#0078d4" }
          }]
        }
        """;

    protected override Func<TileRequest, CancellationToken, ValueTask>
        CreateTileRequestHandler() => static (request, token) =>
    {
        token.ThrowIfCancellationRequested();
        var bounds = request.Bounds;
        var builder = request.CreateVectorTileBuilder();
        builder.AddLine("diagonals", [
            new BasicGeoposition { Longitude = bounds.West, Latitude = bounds.North },
            new BasicGeoposition { Longitude = bounds.East, Latitude = bounds.South }
        ]);
        return ValueTask.CompletedTask;
    };
}
```

Add the layer on the UI thread, for example with `MapStyle.Blank`:

```csharp
Map.Layers.Add(new TileDiagonalsLayer { TileSize = 256, MaxSourceZoom = 16 });
```

For real data, use `request.Bounds` (west, south, east, north in degrees) to query a
spatial index. `request.Resolution` is projected meters per pixel. Pass geographic
coordinates to `AddPoint`, `AddLine`, or `AddPolygon`. Add multipart lines separately;
all three methods accept string attributes for styling and labels. Pass `null` for
the feature key when on-demand record lookup isn't needed. For each polygon,
pass the exterior ring first, then its holes. Add separate exteriors with separate
calls. The map finishes the builder when the handler returns.

### Choose one response per request

`GetStyleJson()` selects the format for the entire layer, not for individual tiles.
The default is `null` (raster). Return inline style JSON for vector data. Inline styles
use Windows fonts for text and do not download external glyphs or sprite atlases.

| Layer mode | Respond using [`TileRequest`](../WinUIEx.Maps/TileRequest.cs) |
| --- | --- |
| Vector | `request.CreateVectorTileBuilder()` for geometry **or** `request.SetVectorTile(bytes)` for an encoded MVT payload. |
| Raster | `request.SetImage(bytes)` for an encoded image matching `TileSize` by `TileSize` pixels. |
| Either | `request.SetEmpty()` for a known empty tile (transparent for raster). |

Creating a builder already counts as the response, even if you add nothing. Do not
call `SetEmpty()` afterward. Propagate errors and cancellation instead of caching them
as empty tiles. For example, a raster handler can capture a local directory and read
`{z}/{x}/{y}.png` asynchronously:

```csharp
public sealed class LocalPngLayer(string root) : TileLayerBase
{
    protected override Func<TileRequest, CancellationToken, ValueTask> CreateTileRequestHandler()
    {
        string folder = root;
        return async (request, token) =>
        {
            string path = System.IO.Path.Combine(folder, $"{request.Zoom}", $"{request.X}", $"{request.Y}.png");
            byte[] png = await System.IO.File.ReadAllBytesAsync(path, token);
            request.SetImage(png);
        };
    }
}
```

### Threading, coverage, and refresh

- `CreateTileRequestHandler()` and `GetStyleJson()` run on the UI thread. Capture
  immutable settings or a thread-safe reader, not the layer, the map, or other XAML objects.
- The returned delegate may run concurrently on workers. Honor its cancellation token
  during I/O and long loops. Never retain the request or builder after returning.
- Set `Bounds`, `MinSourceZoom`, and `MaxSourceZoom` to limit acquisition. Use
  `MinZoom` (inclusive) and `MaxZoom` (exclusive) for camera visibility. Avoid querying
  a detailed national dataset at world scale without a generalized overview.
- When only `GetStyleJson()` changes, call `NotifyStyleChanged()` on the UI thread.
  The map compares the new document with the current style. Literal solid background,
  fill, outline and line color edits with unchanged alpha can reuse
  tiles and GPU geometry. Changing an existing circle's paint or a symbol's `icon-image`
  re-evaluates symbols and collisions without rebuilding line or polygon geometry.
  Inline layers do not load external sprite sheets; use `circle` for a standalone marker.
  Other style edits invalidate the layer's tiles. If data
  or request handlers change, call `InvalidateTiles()` instead.

For optional on-demand lookup of source records by ID, see
[Implement a queryable TileLayerBase](identify.md#implement-a-queryable-tilelayerbase).

Sample providers (not included in the SDK):
[GeoPackage](../Samples/WinUIEx.Maps.Extras/GeoPackageLayer.cs),
[shapefile](../Samples/WinUIEx.Maps.Extras/ShapefileSource.cs), and
[MBTiles](../Samples/WinUIEx.Maps.Extras/MBTilesLayer.cs).

## Troubleshooting

- **Blank layer:** verify both `TileUrl` and `StyleUrl`, and check that PBF tiles are valid
  MVT data.
- **Wrong detail level:** use the service's actual `TileSize`, `MinSourceZoom`, and
  `MaxSourceZoom`.
- **Geometry renders but labels do not:** verify glyph and sprite resources, relative URL
  resolution, response permissions, and supported style expressions.
- **Some style layers are absent:** inspect unsupported Style Specification diagnostics and
  simplify or preprocess the style.
- **Assets return unauthorized:** remember that configured headers are not forwarded to
  unrelated origins referenced by the style.
- **Stale output after switching:** source changes are asynchronous; obsolete work is
  generation-checked and discarded.

Use the `WinUIEx-Maps-Rendering` EventSource for privacy-safe diagnosis. Vector events
separate tile acquisition, style assets, glyphs, symbols, geometry, cache reuse, and
unsupported style constructs without recording URLs, layer identifiers, properties, or
response content. See the repository's
[ETW diagnostics guide](../.github/skills/mapcontrol-etw-diagnostics/SKILL.md).
