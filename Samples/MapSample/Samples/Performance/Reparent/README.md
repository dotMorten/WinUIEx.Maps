# Reparent a map

When a layout moves from a preview pane to a detail pane, the same `MapControl` can move with it. WinUI allows a `UIElement` to have only one visual parent at a time. **Remove it from the old host before adding it to the new one.**

## Move the control, not its data

The two columns in [ReparentPage.xaml](ReparentPage.xaml) contain different hosts. Changing `Grid.Column` would reposition a child within one grid; here the child actually changes parents.

```csharp
var current = _isOnLeft ? LeftHost : RightHost;
var destination = _isOnLeft ? RightHost : LeftHost;
current.Children.Remove(_map);
destination.Children.Add(_map);
_isOnLeft = !_isOnLeft;
```

Do both operations on the UI thread. The page retains `_map`, so there is no need to copy the camera, recreate layers or resubscribe to map events. Load and unload notifications can occur during a move; an unload alone does not mean the application has finished using that control.

## Exercise repeated moves

Configure an Azure Maps key on **Home** for the [road map](../PerformanceMapFactory.cs). Pan the map and select **Move once**. The same view should appear in the opposite host. **Move continuously** repeats the operation at half-second intervals. The [page](ReparentPage.xaml.cs) uses a cancellable delay so stopping the loop or navigating away does not leave a background task moving the control.

![Reparent a map sample](https://github.com/user-attachments/assets/3784a3ed-4e44-4197-9f77-e8bd7d9026ff)
