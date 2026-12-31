# OpenStreetMap 3D vector tiles

Explore downtown Seattle with a tilted camera and extruded buildings. Select **Edit Map Style** to customize the OpenFreeMap Liberty style. No Azure Maps key is needed.

[CreateLayer](OpenStreetMap3DVectorTilesPage.xaml.cs) configures the SDK's `TileLayer` with vector tiles, style and attribution. The [Identify sample](../../Interaction/Identify) reuses it.

**WinUIEx.Maps.Extras:** The [shared editor](../../StyleEditor) references Extras for vector source metadata. The online tile layer itself uses only the core SDK.

![OpenStreetMap 3D vector tiles sample](https://github.com/user-attachments/assets/5fdb8d28-7d8f-4162-9d5d-7b370fbb52cf)
