---
name: winuiex-maps-elements
description: Add and update interactive WinUIEx.Maps pins, polylines and polygons. Use for MapIcon anchors, shared icon visuals, large marker collections, layer ordering, hover, taps and context menus.
---

# Add interactive map elements

Use a `MapElementsLayer` for application objects, not a tile source. Add it
after any tiles it must cover. Given `MapControl Map` and `Geopoint location`:

```csharp
using WinUIEx.Maps;

var pins = new MapElementsLayer();
Map.Layers.Add(pins);
var visual = new Microsoft.UI.Xaml.Controls.FontIcon { Glyph = "\uE707", FontSize = 28 };
var pin = new MapIcon(visual, location)
{
    NormalizedAnchorPoint = new Windows.Foundation.Point(0.5, 1)
};
pins.MapElements.Add(pin);
pins.Tapped += (_, e) =>
{
    if (e.MapElement is not MapIcon selected)
        return;
    selected.ZIndex = 1;
    e.Handled = true;
};
```

The anchor above places the bottom center at the coordinate. Share the same
unparented `IconElement` across identical icons to reuse its raster and texture.
Do not also place it in a XAML visual tree.

- Set `MapPolyline.Path` to a `Geopath` and choose `StrokeColor` and
  `StrokeThickness`. `StrokeDashed` enables the built-in dash pattern.
- For a `MapPolygon` use `Path` for one boundary or add contours to `Paths` for
  even-odd holes. Setting one form clears the other.
- Use `element.GetGeometry()` for an immutable snapshot, not a live binding.
  `new MapPolygon(area)` accepts `MapPolygonGeometry` including holes. Create
  one `MapPolyline` per `MapPolylineGeometry.Paths` entry.
- `ZIndex` orders elements within one layer only. `IsEnabled = false` removes
  an element from picking without hiding it. `IsVisible = false` hides it.
- Subscribe to events on the **layer**. Only the topmost eligible hit is reported.
  Use `e.MapElement` for identity and `e.Location` for the tap coordinate.
  Handle a consumed gesture so a map-level tap does not also add a pin.

Change attached collections and XAML visuals on the UI thread. Use `AddRange`
and `RemoveRange` for batches. Built-in lightweight element properties can
update from workers. Provide equivalent keyboard actions outside the map;
individual elements are not UI Automation children.

[Interaction guide](../../../docs/map-elements-and-interaction.md) |
[Elements sample](../../../Samples/MapSample/Samples/Interaction/MapElements/MapElementsPage.xaml.cs) |
[Icon stress sample](../../../Samples/MapSample/Samples/Performance/StressTest/StressTestPage.xaml.cs)
