# Map elements

Use `MapElementsLayer` for objects your app owns, such as a location marker, route or service area. Add the layer to `Map.Layers` after the tile layer so its elements draw above the map. Add individual objects to **`layer.MapElements`**, not to the XAML visual tree.

## Choose the geometry

- `MapIcon` pairs an `IconElement` with a geographic `Location`. Multiple markers can share one visual.
- `MapPolyline.Path` is an ordered `Geopath`. `StrokeColor` and `StrokeThickness` control how the line is drawn.
- `MapPolygon.Paths` accepts multiple rings. The sample adds an outer boundary and an inner ring to leave a hole in the fill.

## Convert a tap into a location

`Tapped` gives a screen position. `TryGetLocationFromOffset` projects it onto the map using the current camera. Check the return value before creating a marker:

```csharp
var point = e.GetPosition(Map);
if (Map.TryGetLocationFromOffset(point, out Geopoint location))
{
    _elementsLayer.MapElements.Add(new MapIcon(_locationIcon, location));
    e.Handled = true;
}
```

## Respond to the element under the pointer

The [page](MapElementsPage.xaml.cs) subscribes once to `PointerEntered`, `PointerExited` and `RightTapped` on the layer. `e.MapElement` identifies the actual object. On entry the sample temporarily raises its `ZIndex` within the layer and swaps the icon or changes the stroke. On exit it restores the previous values.

Right-click an icon and choose **Delete**. After confirmation, `MapElements.Remove(icon)` removes that exact instance. No coordinate search or layer rebuild is needed.

![Map elements sample](https://github.com/user-attachments/assets/79529afe-391a-4885-8498-3806bcae2874)
