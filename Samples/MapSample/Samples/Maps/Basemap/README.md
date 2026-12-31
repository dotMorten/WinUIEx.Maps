# Azure basemaps

`MapControl.MapStyle` selects the background map. The control draws that map **below** the layers you add to `MapControl.Layers`. Changing the style leaves the camera and your layer collection intact, so you can switch from streets to aerial imagery without rebuilding your overlays.

## Choose the background

Save an Azure Maps key on **Home**. The sample reads it from the app's settings and assigns it to `MapServiceToken`. In your own app, supply the key yourself; `MapServiceTokenStore` belongs to MapSample.

```csharp
Map.MapServiceToken = token;
Map.MapStyle = MapStyle.Road;
Map.ZoomLevel = 10;
```

Compare `Road` with `RoadRaster` at the same location. The former uses vector data, while the latter requests pre-rendered images. `SatelliteWithRoads` adds road context to aerial imagery. To use only your own layers, select `MapStyle.Blank`. It suppresses built-in Azure layers and needs no Azure key.

## Change the label language

The label selector uses the map's inherited WinUI `Language` property. A local value requests a particular language where the service has labels for it. To follow the surrounding UI again, **clear the local value** rather than assigning a hard-coded default:

```csharp
Map.Language = "fr-FR";
// When the user selects Inherit language:
Map.ClearValue(FrameworkElement.LanguageProperty);
```

See the [selectors in XAML](BasemapPage.xaml) and their [selection handlers](BasemapPage.xaml.cs).

![Azure basemaps sample](https://github.com/user-attachments/assets/a38aa4e0-0d56-46fa-8e67-83c6372be005)
