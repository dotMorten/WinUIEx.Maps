---
name: winuiex-maps
description: Add WinUIEx.Maps MapControl to a C# WinUI 3 desktop app, choose a basemap and layers, or diagnose an initially blank map. For a specific task, use the matching feature skill.
---

# Start a WinUIEx.Maps map

Reference the `WinUIEx.Maps` NuGet package. Declare `xmlns:maps="using:WinUIEx.Maps"`
on the page and give the control space in a sized container:

```xml
<maps:MapControl x:Name="Map" MapStyle="Blank"
                 AutomationProperties.Name="Store locations" />
```

`Blank` draws only your public layers. It requires no Azure token and makes no
Azure tile or attribution requests. An empty `Layers` collection will look empty.
`BlankAccessible` is **not** a token-free substitute.

For an Azure basemap, set the key before switching styles. `Road` is the default
if the XAML omits `MapStyle`. In code-behind after `InitializeComponent()`:

```csharp
using WinUIEx.Maps;

Map.MapServiceToken = System.Environment.GetEnvironmentVariable("AZURE_MAPS_SUBSCRIPTION_KEY")
    ?? throw new System.InvalidOperationException("Configure an Azure Maps key.");
Map.MapStyle = MapStyle.Road;
```

Never commit or log the key. Set `Map.Language` for Azure localization. Use
`Satellite` for imagery alone or `SatelliteWithRoads` for imagery with labels.

## Choose a layer or interaction

These are sibling skills in this package, not extra dependencies.

| Task | Skill | Start with |
| --- | --- | --- |
| Bind, animate or fit a view | `winuiex-maps-camera` | `TrySetViewAsync` |
| Pins, paths, regions and element events | `winuiex-maps-elements` | `MapElementsLayer` |
| Identify features, inspect attributes or pick through layers | `winuiex-maps-identify` | `IdentifyAsync`, `IdentifyAllAsync` |
| Traffic, incidents and weather | `winuiex-maps-azure-overlays` | `AzureTrafficLayer`, `AzureWeatherLayer` |
| Image tile URLs | `winuiex-maps-raster-tiles` | `TileLayer` with `TileUrl` |
| MVT, styles and 3D buildings | `winuiex-maps-vector-tiles` | `TileLayer` with `StyleUrl` |
| Offline files, databases or generated tiles | `winuiex-maps-custom-data` | Derive from `TileLayerBase` |
| Keyboard, Narrator, contrast or text scaling | `winuiex-maps-accessibility` | Map automation properties and equivalent app UI |

On the UI thread, add layers to `Map.Layers` from bottom to top within each pass:
tiles, standalone vector text, then map elements. The optional Azure base comes first
in the tile and label passes. Changing `MapStyle` does not reorder the collection.
For missing content, check visibility, opacity, zoom limits and geographic coverage
before changing the camera or replacing layers.

[Getting started](../../../docs/getting-started.md) |
[Guide index](../../../docs/README.md) |
[Basemap sample](../../../Samples/MapSample/Samples/Maps/Basemap/BasemapPage.xaml.cs)
