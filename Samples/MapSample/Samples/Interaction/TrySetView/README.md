# Set camera view

Use `MapControl.TrySetViewAsync` when you want to move the camera to a destination and know whether the map displayed it. Unlike [two-way camera binding](../CameraBinding), this API describes one transition with an awaitable result.

## Specify a target view

```csharp
var center = new Geopoint(new BasicGeoposition
{
    Latitude = 47.61, Longitude = -122.33,
});
bool displayed = await Map.TrySetViewAsync(
    center, zoomLevel: 13, heading: 0, desiredPitch: 35,
    animation: MapAnimationKind.Bow);
```

`center` sets the destination. Zoom controls scale, heading rotates the view and pitch tilts it away from looking straight down. Pass `null` for a camera component you want to keep. For example, `await Map.TrySetViewAsync(center)` changes only the center. A heading of `0` explicitly requests north up; it is not the same as `null`.

Choose `None` for an immediate change or compare `Default`, `Linear` and `Bow` for an animated change. Windows can disable animation, so do not use a fixed delay to guess when the view has arrived.

## Handle a second request

Start a transition and immediately choose another destination. The first call can return `false` if the second request replaces it before display. The result describes the camera request, not whether every tile has downloaded.

[TrySetViewPage.xaml.cs](TrySetViewPage.xaml.cs) increments a request version before each `await`. It updates the result label only if the version still matches afterward. This prevents an older completion from overwriting the status of a newer request.

![Set camera view after navigating to Seattle](https://github.com/user-attachments/assets/73837f2e-a124-45cc-af3a-b1e063e829e0)
