# Tab lifecycle

`Loaded` and `Unloaded` describe a WinUI element's participation in the visual tree, not the lifetime of the C# object. A tab can stop displaying its content and later display the same `MapControl` again. Treating every `Loaded` as first-time initialization can duplicate layers and event subscriptions.

## Observe the map, not just the selected tab

The [page](TabLifecyclePage.xaml.cs) stores the map in a field. It attaches the event handlers and adds the control to its host once in the constructor:

```csharp
_map.Loaded += Map_Loaded;
_map.Unloaded += Map_Unloaded;
MapHost.Children.Add(_map);
```

**Switch tab** changes `LifecycleTabs.SelectedIndex`. The counters increment in the map's event handlers, not in the button handler. This lets you distinguish a change in selection from an actual load or unload of the map.

## Decide what should restart

The map pauses rendering and tile work when unloaded. If your app has its own timer or location feed, pause it separately and resume it when needed. Keep persistent configuration, such as layer creation and the initial camera, outside that restart path.

Configure an Azure Maps key on **Home** for the [factory's](../PerformanceMapFactory.cs) raster basemap. Pan away from the initial marker, switch tabs twice and compare the camera position and event counts. The page does not recreate the map or reset its center when you return.

![Tab lifecycle sample](https://github.com/user-attachments/assets/26aff4b6-11b5-4be0-a56a-91a024210ccb)
