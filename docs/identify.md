# Identify features and map elements

Use `MapControl.IdentifyAsync` to find the closest painted feature at a tap or
pointer position. Use `IdentifyAllAsync` to drill through overlapping layers.
Both methods work on the same map, without an enable flag.

| Layer | What a hit represents |
| --- | --- |
| [`MapElementsLayer`](map-elements-and-interaction.md) | The original `MapIcon`, `MapPolyline` or `MapPolygon` in `result.MapElement`. |
| [Vector `TileLayer`](custom-vector-tiles.md) | A decoded feature, including the attributes supplied by the tile service. |
| [Custom `TileLayerBase`](custom-vector-tiles.md#8-supply-your-own-tile-data) | A feature from local MVT bytes or geometry built with `VectorTileBuilder`. |

Raster images and built-in Azure layers do not participate. For Azure traffic
incidents use the [traffic layer's incident events](azure-traffic-and-weather.md).

## Identify a tap

Wire `Tapped="Map_Tapped"` on a `MapControl` named `Map`. Call the methods on
the UI thread using a point relative to the control, **not** a longitude/latitude
or a window-relative pointer position.

```csharp
private async void Map_Tapped(object sender, TappedRoutedEventArgs e)
{
    var hit = await Map.IdentifyAsync(e.GetPosition(Map), tolerance: 8);
    if (hit is not { } result)
    {
        Selection.Text = "No feature here";
        return;
    }

    if (result.MapElement is { } element)
        Selection.Text = element.GetType().Name;
    else if (await result.GetFeatureAsync() is { } feature)
        Selection.Text = feature.Attributes.TryGetValue("name", out var name)
            ? name?.ToString() ?? "Unnamed feature" : "Unnamed feature";
    else
        Selection.Text = "Feature no longer available";
}
```

The optional `tolerance` is a circular radius in device-independent pixels
(DIPs). It defaults to **1**. Use `0` for an exact hit, or increase it for touch.
An exact hit wins; otherwise the nearest painted sample wins. Ties prefer the
topmost draw. A wide stroke or large symbol can match away from its source
geometry. A transparent gap can expose a feature below it.

Standalone labels such as city names are selectable. When the same feature
also draws an icon, line, or polygon, its text and halo do not count as hits.
A tap on a road name can therefore select a feature underneath the letters.
The road itself still matches within the requested tolerance.

## Inspect all matches

```csharp
var hits = await Map.IdentifyAllAsync(point, tolerance: 4);
foreach (var hit in hits)
{
    if (hit.MapElement is MapIcon icon)
        ShowIconDetails(icon);
    else if (await hit.GetFeatureAsync() is { } feature)
        ShowAttributes(feature.Attributes);
}
```

The list is nearest first, then topmost first. No matches means an empty list.
Several style rules painting one decoded feature produce one result. Parts with
the same queryable key in the same provider source also produce one result,
even across tile boundaries. Without keys, separate tile records stay distinct.

- `Layer` is the public layer. Use `MapElement` to look up app-owned data for
  an element; the returned `MapFeature.Attributes` dictionary is empty.
- For tile-only features, `MapFeature.Attributes` contains case-sensitive tile keys and typed values. Use
  `TryGetValue` rather than assuming a schema. `VectorTileBuilder.AddLine`
  accepts string attributes. Unattributed parts of the same geometry kind and
  source layer can be grouped as one multipart feature within a tile.
- `MapFeature.Geometry` contains original geometry when available. **Tile-only
  features return null for geometry** because a tile can contain clipped or simplified parts.
  The OpenStreetMap sample exposes the tile attributes, not a lookup service
  for the original OpenStreetMap objects.

## Request original records on demand

Neither identify method performs a record lookup. For a selected hit, use:

```csharp
if (await hit.GetFeatureAsync(token) is { } feature)
{
    ShowDetails(feature.Attributes, feature.Geometry);
}
```

When a provider and record ID are available, `GetFeatureAsync` requests only the selected
record by ID. A missing record returns `null`; an existing record without
geometry returns a feature with `Geometry == null`. Cancellation and provider
errors propagate. Keep record I/O out of hover handlers.

Otherwise the call completes synchronously with the available data. Map
elements retain their original geometry snapshot. Tile-only features
have null geometry because a tile can contain clipped or simplified fragments.

## Work with original geometry

`MapFeature.Geometry` and `element.GetGeometry()` use the same immutable
`MapGeometry` types. `GetGeometry()` returns `null` for an empty or unsupported
element. It snapshots the current coordinates, not the element's style. `Bounds`
is a `GeoboundingBox` computed on first access.

| Type | Coordinates |
| --- | --- |
| `MapPointGeometry` | `Point` is a `Geopoint`. |
| `MapMultiPointGeometry` | `Points` contains the individual `Geopoint` values. |
| `MapPolylineGeometry` | `Paths` contains a `Geopath` per independent line part. |
| `MapPolygonGeometry` | `Parts` contains one `MapPolygonPart` per exterior ring, each with its own `InteriorRings`. |
| `MapGeometryCollection` | `Geometries` holds the components of a mixed feature. |

```csharp
switch (feature.Geometry)
{
    case MapPolygonGeometry area:
        highlights.MapElements.Add(new MapPolygon(area) { FillColor = Microsoft.UI.Colors.Gold });
        break;
    case MapPolylineGeometry line:
        foreach (var path in line.Paths)
            highlights.MapElements.Add(new MapPolyline { Path = path });
        break;
}
```

The polygon constructor uses the existing even-odd fill rule. When snapshotting
an element, nested rings become holes and islands become separate parts.
Contour order may change; intersecting contours are not split into new rings.

### Implement a queryable TileLayerBase

Override `CreateFeatureRequestHandler()` on the UI thread to return a
thread-safe worker callback, or leave the default `null`. Supply a `TileFeatureId`
to `VectorTileBuilder.AddPoint`, `AddLine` or `AddPolygon` only for queryable
records. For example:

```csharp
builder.AddLine("roads", positions, styleAttributes, new TileFeatureId(rowId));
```

The ID is private to the provider. Reuse it for all parts of a record. The
source defaults to the style source layer; pass a distinct `Source` for each
file/table if IDs overlap. `GetFeatureAsync` requests one ID, but `FeatureRequest`
supports multiple distinct `Ids` from one source. Call `SetFeature(id, feature)`
exactly once per ID in any order, or `SetFeature(id, null)` for a missing row.
Return original geometry or null, never tile fragments. Honor cancellation and
do not capture the layer.
Use stable keys for the lifetime of outstanding hits; do not reuse an ordinal
for a different record after replacing a file.

The [GeoPackage provider](../Samples/MapSample/Providers/GeoPackageTileLayer.cs)
uses parameterized `rowid IN (...)` batches per file and table. The
[Shapefile provider](../Samples/MapSample/Providers/ShapefileTileLayer.cs) seeks to
the matching SHX and DBF records. Both bypass tile simplification and clipping.

## Keep pointer queries responsive

Use the single-result method for hover. Cancel superseded requests and cancel
again when leaving the page. Only handle cancellation for your own request:

```csharp
private CancellationTokenSource? _hover;

private async void Map_PointerMoved(object sender, PointerRoutedEventArgs e)
{
    _hover?.Cancel();
    using var request = new CancellationTokenSource();
    _hover = request;
    try
    {
        var point = e.GetCurrentPoint(Map).Position;
        var hit = await Map.IdentifyAsync(point, cancellationToken: request.Token);
        if (!request.IsCancellationRequested)
            ShowHover(hit);
    }
    catch (OperationCanceledException) when (request.IsCancellationRequested) { }
    finally
    {
        if (_hover == request)
            _hover = null;
    }
}
```

Identify reconstructs coverage on demand from cached CPU data. It does not
fetch tiles or read back the GPU. The first request after navigation can cost
more than repeated queries on a stationary map. Larger radii examine more
pixels. A camera or layer change can invalidate an in-flight result; during
tile replacement or fades the reconstructed coverage can differ from the
last displayed frame.

Try **Interaction > Identify** in MapSample
([XAML](../Samples/MapSample/Samples/Interaction/IdentifyPage.xaml),
[code](../Samples/MapSample/Samples/Interaction/IdentifyPage.xaml.cs)). It displays
OpenStreetMap attributes included in OpenFreeMap tiles, not every tag in the
OpenStreetMap database.
