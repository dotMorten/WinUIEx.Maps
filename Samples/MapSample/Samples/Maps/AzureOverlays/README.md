# Azure traffic and weather

`AzureTrafficLayer` and `AzureWeatherLayer` add time-dependent data above a basemap. Both use the `MapControl.MapServiceToken` configured on **Home**. The [page](AzureOverlaysPage.xaml) uses `MapStyle.GrayscaleDark` for contrast. `MapStyle.Blank` would suppress the Azure overlays as well as the basemap.

## Compose layers in drawing order

```csharp
var weather = new AzureWeatherLayer { Opacity = 0.65 };
var traffic = new AzureTrafficLayer { ShowIncidents = true };
Map.Layers.Add(weather);
Map.Layers.Add(traffic);
```

If both layers are visible, traffic draws above weather because it was added last. `Opacity` lets the basemap show through the imagery. The [navigation handler](AzureOverlaysPage.xaml.cs) sets `IsVisible` on each layer to show just the selected overlay.

## Traffic flow and incidents

`FlowStyle` changes how road conditions are represented. `ShowIncidents` controls a separate set of selectable incident markers. `MinIncidentZoom` defaults to 12: zooming out below that threshold hides incidents without turning off flow.

Subscribe to `traffic.IncidentTapped` to read the incident's `Description`, `Category`, `Magnitude` and optional `Delay`. Set `args.Handled = true` after handling the selection. This event, rather than the general vector feature identification API, is how the page gets incident details.

## Latest versus fixed weather

`Kind` selects imagery such as `WeatherLayerKind.Radar`. `Timestamp` controls whether the layer follows incoming observations:

```csharp
weather.Timestamp = DateTimeOffset.UtcNow.AddMinutes(-15); // Fixed time
weather.Timestamp = null;                                 // Follow latest
```

The first assignment computes a time **once**. It does not maintain a rolling 15-minute delay. Select **Latest** to resume automatic refresh.

![Traffic flow and incidents in Seattle](https://github.com/user-attachments/assets/5b942fc5-75e4-4d8c-bf2e-b91cc89e6535)

![Weather radar over the United States](https://github.com/user-attachments/assets/1ce9b4e8-6b77-4c96-b014-725a364d4bbe)
