# Identify

Tap a building, road, icon or label to inspect its OpenStreetMap attributes. Adjust the tolerance, switch between the top hit and all nearby features, or identify as the pointer moves.

[IdentifyPage.xaml.cs](IdentifyPage.xaml.cs) calls `IdentifyAsync` or `IdentifyAllAsync`, then `GetFeatureAsync` to read attributes. It reuses the core `TileLayer` from [OpenStreetMap 3D](../../CustomOnlineData/OpenStreetMap3DVectorTiles).

![Identify sample](https://github.com/user-attachments/assets/ad2ba0bc-b2bd-4ba6-9c9a-9b417fc55e43)
