# Remove and reinsert

Removing a `MapControl` from `Panel.Children` detaches the control from that host. It does **not** clear `MapControl.Layers` or remove the page's reference to the object. This distinction matters when a pane closes temporarily but the user expects to return to the same view.

## Retain one instance

[RemoveReinsertPage.xaml.cs](RemoveReinsertPage.xaml.cs) creates `_map` once with [PerformanceMapFactory](../PerformanceMapFactory.cs). Toggle **Map inserted** to run the two operations at different times on the UI thread:

```csharp
// When the pane closes:
MapHost.Children.Remove(_map);

// When it opens again:
if (!MapHost.Children.Contains(_map))
    MapHost.Children.Add(_map);
```

The membership check avoids adding the same child twice. It is especially useful during initialization because setting the toggle's initial state can also run the checked handler.

## What survives detachment?

When unloaded, the map pauses rendering and uploads. Once detached from its `XamlRoot`, it can release resources it can rebuild. Retaining the control preserves the application's camera and layer configuration; it does not promise that every graphics resource remains allocated.

Set an Azure Maps key on **Home**, zoom the road map and toggle it off and on. Compare this with [reparenting](../Reparent), where the destination is another host, and [lifetime stress](../LifetimeStress), where the page drops its reference and creates a different map.

![Remove and reinsert sample](https://github.com/user-attachments/assets/1345f8d6-1387-49d5-a144-7cd4cb5a693e)
