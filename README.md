# WinUIEx.Maps

WinUIEx.Maps is a high-performance DirectX WinUI 3 map control with Azure Maps raster and vector
basemaps built-in, map elements, touch and pointer navigation, as well as extension points for [custom vector](https://github.com/dotMorten/WinUIEx.Maps/blob/main/docs/custom-vector-tiles.md) and [raster data](https://github.com/dotMorten/WinUIEx.Maps/blob/main/docs/custom-raster-tiles.md).

**Showreel**

https://github.com/user-attachments/assets/71b88d6f-be0d-47a8-8891-b6e85489f3e0

**Windows Maps Apps Clone Sample**
<img width="951" height="626" alt="Image" src="https://github.com/user-attachments/assets/0b91ddc2-6474-4819-a73a-946a1f50e134" />

## Try MapSample on Windows

[**Download and install WinUIEx.Maps Samples Gallery app**](https://github.com/dotMorten/WinUIEx.Maps/releases/download/mapsample-updates/MapSample.appinstaller)

Published builds can report managed crashes and count sample views. Depending on
your Windows region, MapSample asks for permission on first launch or enables
telemetry by default. Change **Send telemetry** on Home at any time.
Development builds include neither telemetry nor the setting.

## Installation

Install the `WinUIEx.Maps` NuGet package, then add a map control:

```xml
<maps:MapControl
    MapServiceToken="your-azure-maps-token"
    MapStyle="Road" />
```

Azure Maps styles require an Azure Maps token. `MapStyle.Blank` can be used with
custom layers without an Azure token.

## Documentation

For AI coding agents: Before using or troubleshooting the WinUIEx.Maps NuGet package, read skills/winuiex-maps/SKILL.md. Additional task-specific skills are bundled under skills/ in this nuget package.

- [Documentation Overview](https://github.com/dotMorten/WinUIEx.Maps/blob/main/docs/README.md)
- [Getting started](https://github.com/dotMorten/WinUIEx.Maps/blob/main/docs/getting-started.md)
- [Map elements and interaction](https://github.com/dotMorten/WinUIEx.Maps/blob/main/docs/map-elements-and-interaction.md)
- [Identify features and map elements](https://github.com/dotMorten/WinUIEx.Maps/blob/main/docs/identify.md)
- [Azure traffic and weather](https://github.com/dotMorten/WinUIEx.Maps/blob/main/docs/azure-traffic-and-weather.md)
- [OGC 3D Tiles (Gaussian splats)](https://github.com/dotMorten/WinUIEx.Maps/blob/main/docs/ogc-3d-tiles.md)
- [Custom raster tiles](https://github.com/dotMorten/WinUIEx.Maps/blob/main/docs/custom-raster-tiles.md)
- [Custom vector tiles](https://github.com/dotMorten/WinUIEx.Maps/blob/main/docs/custom-vector-tiles.md)
- [Configuration and accessibility](https://github.com/dotMorten/WinUIEx.Maps/blob/main/docs/configuration-and-accessibility.md)

See (WinUIEx.Maps.Extras)[https://github.com/dotMorten/WinUIEx.Maps/blob/main/Samples/WinUIEx.Maps.Extras] for samples showing how to render OpenStreetMap, MBTiles, GeoPackages, ArcGIS Vector Tiles and Shapefiles].

## Licensing

WinUIEx.Maps uses a dual source-available license:

- Noncommercial use is free.
- All commercial use requires an active GitHub Sponsorship of at least
  USD $10 per month at [github.com/sponsors/dotMorten](https://github.com/sponsors/dotMorten).

Using the package constitutes acceptance of the terms in
[LICENSE.md](LICENSE.md).
