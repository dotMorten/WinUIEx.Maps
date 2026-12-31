---
name: winuiex-maps-camera
description: Control WinUIEx.Maps camera position, two-way binding, zoom, rotation and tilt. Use for Bow animations, fitting geographic bounds, waiting for a view, or converting a map tap to coordinates.
---

# Move the displayed map

For a `WinUIEx.Maps.MapControl` named `Map`, set `Center` (`Geopoint`),
`ZoomLevel`, `Heading` and `Pitch` on the UI thread. Bind with `Mode=TwoWay`
when the view model must follow user input. Do not continuously write the initial
view back during a gesture.

Use one request for a coordinated change:

```csharp
using Windows.Devices.Geolocation;
using WinUIEx.Maps;

var paris = new Geopoint(new BasicGeoposition { Latitude = 48.8566, Longitude = 2.3522 });
bool displayed = await Map.TrySetViewAsync(paris, zoomLevel: 13, heading: 0,
    desiredPitch: 35, animation: MapAnimationKind.Bow);
if (!displayed)
    return; // A newer view can supersede this request.
```

- Use `MapAnimationKind.None` for an immediate change. Windows can suppress
  animation even when `Bow`, `Linear` or `Default` is requested.
- To fit a `GeoboundingBox bounds`, await `Map.TrySetViewBoundsAsync(bounds,
  new Microsoft.UI.Xaml.Thickness(48), MapAnimationKind.Default)`. The margin
  is inside the viewport. Do not calculate a flat zoom that ignores heading and pitch.
- A displayed camera does not guarantee that all tiles have finished loading.
  For a tap during motion, use `Map.TryGetLocationFromOffset(e.GetPosition(Map),
  out Geopoint location)` and check the result. This uses the displayed camera,
  not just the target properties.

Check a second request during animation, a tilted view and reduced motion.

[Camera guide](../../../docs/getting-started.md#7-await-a-camera-change) |
[View changes](../../../Samples/MapSample/Samples/Interaction/TrySetView/TrySetViewPage.xaml.cs) |
[Two-way binding](../../../Samples/MapSample/Samples/Interaction/CameraBinding/CameraBindingPage.xaml)
