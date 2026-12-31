---
name: winuiex-maps-azure-overlays
description: Configure WinUIEx.Maps Azure traffic flow, incident taps, weather radar and infrared frames. Use for missing overlays, incident zoom thresholds, timestamps and live refresh.
---

# Layer Azure traffic and weather

Start with a configured `MapServiceToken` and a non-`Blank` `MapStyle`.
`Blank` suppresses **all** built-in Azure requests, not just the basemap.
These layers share the map's token, language and automatic attribution.

```csharp
using WinUIEx.Maps;

var weather = new AzureWeatherLayer { Kind = WeatherLayerKind.Radar, Opacity = 0.65 };
var traffic = new AzureTrafficLayer
{
    FlowStyle = TrafficFlowStyle.Relative,
    ShowIncidents = true,
    MinIncidentZoom = 12
};
Map.Layers.Add(weather);
Map.Layers.Add(traffic);
```

Add application pins afterward to draw them above both. Use `Absolute` for
measured speed, `Relative` for speed compared with free flow, and `Delay`
to emphasize congestion. Layer opacity fades incident icons as well as roads.

If flow appears without incidents, check `ShowIncidents` and `MinIncidentZoom`
before diagnosing authentication. The threshold is inclusive, defaults to 12
and affects incident requests, drawing and picking without hiding flow.

Handle `traffic.IncidentTapped` on the UI thread. Anchor a flyout at `e.Position`,
show available `e.Description` as plain text and set `e.Handled = true` when
consumed. Fields can be absent. Do not log tile-supplied descriptions.

For live weather leave `Timestamp` null. A `DateTimeOffset` selects a fixed
frame; advance it explicitly for playback. Live refresh stops while hidden,
fully transparent or unloaded. A failed refresh may leave earlier imagery
visible, so do not treat visible radar as proof of freshness.

[Azure overlay guide](../../../docs/azure-traffic-and-weather.md) |
[Traffic and weather sample](../../../Samples/MapSample/Samples/Maps/AzureOverlays/AzureOverlaysPage.xaml.cs)
