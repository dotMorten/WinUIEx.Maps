# Current location

Windows supplies the device position. `MapControl` displays it. Keeping those responsibilities separate lets you decide when a new position should move the **marker** and when it should also move the **camera**.

## Get a position from Windows

[CurrentLocationPage.xaml.cs](CurrentLocationPage.xaml.cs) calls `Geolocator.RequestAccessAsync()` from the loaded page. Only an `Allowed` result starts tracking. A denied request is different from a request that times out: the former requires permission, while the latter means no position arrived in time.

The page subscribes to `PositionChanged` for ongoing updates and calls `GetGeopositionAsync` for an initial fix. It accepts a cached position up to five seconds old and waits up to 15 seconds. The event callbacks use `DispatcherQueue.TryEnqueue` to return to the UI thread before updating the map and status UI.

## Create the marker once

The page adds a `MapElementsLayer` above the raster tiles. `position.Coordinate.Point` is already a `Geopoint`, so it can be passed directly to `MapIcon`:

```csharp
Geopoint location = position.Coordinate.Point;
if (_currentLocation is null)
{
    _currentLocation = new MapIcon(_locationIcon, location);
    _locationLayer.MapElements.Add(_currentLocation);
    _ = Map.TrySetViewAsync(location, 15, null, null, MapAnimationKind.Bow);
}
else
{
    _currentLocation.Location = location;
}
```

Only the first fix moves the camera. Updating `Location` on later fixes keeps a single marker and lets the user pan away without the next update pulling the view back. When leaving the page, unsubscribe from `PositionChanged` and `StatusChanged` and ignore queued updates for the inactive page.

The screenshot uses a demonstration position at Seattle's Space Needle.

![Current location sample showing a demo position at the Space Needle in Seattle](https://github.com/user-attachments/assets/a1d552fd-339d-4656-b3bf-6b2c1a9c0f51)
