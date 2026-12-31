---
name: winuiex-maps-identify
description: Identify rendered features and map elements in WinUIEx.Maps. Use for tap or hover picking, touch tolerance, overlapping layers, feature attributes and geographic geometry from TileLayer, TileLayerBase or MapElementsLayer.
---

# Identify what is under the pointer

Call on the UI thread. Pass a control-relative point in DIPs, not geographic
coordinates. For a `Tapped` handler on a `MapControl` named `Map`:

```csharp
var point = e.GetPosition(Map);
var hit = await Map.IdentifyAsync(point, tolerance: 8);
if (hit is { } result)
{
    if (result.MapElement is { } element)
        SelectElement(element);
    else if (await result.GetFeatureAsync() is { } feature &&
             feature.Attributes.TryGetValue("name", out var name) && name is not null)
        ShowName(name.ToString());
}
```

- Prefer `IdentifyAsync` for a single selection or hover. It returns `null` on
  a miss. Use `IdentifyAllAsync` for a list, nearest first and topmost first
  for ties. Multiple paints of one tile feature do not produce extra results.
- `tolerance` defaults to 1 DIP. Use 0 for exact coverage. Increase it for
  touch, not to compensate for symbol size or stroke width. Transparent gaps
  can expose lower features.
- For `PointerMoved`, use `e.GetCurrentPoint(Map).Position` and pass
  `cancellationToken:`. Cancel earlier work and discard stale completions.
  No enable flag, tile download or GPU readback is needed.
- `Layer` is the public layer. For `MapElementsLayer` use the original
  `MapElement`. Read attributes and geometry from `MapFeature`, not the hit.
  Do not assume a `name`
  or use tile fragments as stable identifiers.
- Tile-only features have the available tile attributes and null geometry.
  Never expose clipped or simplified tile fragments as original geometry.
- For explicit selection use `await hit.GetFeatureAsync(token)`. Without a lookup
  it completes synchronously with the hit data. A missing record returns null;
  a feature with null geometry still has attributes. Do not fetch on hover.
  Match `MapFeature.Geometry` or `element.GetGeometry()` by type. Use
  `MapPointGeometry.Point`, `MapMultiPointGeometry.Points`, `MapPolylineGeometry.Paths`,
  `MapPolygonGeometry.Parts`, or `MapGeometryCollection.Geometries`. Preserve holes
  with `new MapPolygon(area)` and use a separate `MapPolyline` per path.
- For custom sources override `CreateFeatureRequestHandler` and supply optional
  `TileFeatureId` keys to the builder. Separate file/table ID spaces with `Source`.
  Return one full record or null per requested ID. Never capture XAML objects.
  Raster and built-in Azure layers are excluded.

[Identify guide and cancellation example](../../../docs/identify.md) |
[OpenStreetMap identify sample](../../../Samples/MapSample/Samples/Interaction/Identify/IdentifyPage.xaml.cs) |
[Map element interactions](../../../Samples/MapSample/Samples/Interaction/MapElements/MapElementsPage.xaml.cs) |
[Custom tile data](../../../docs/custom-vector-tiles.md#8-supply-your-own-tile-data)
