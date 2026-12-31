# GeoPackage

Choose a dataset in [GeoPackagePage](GeoPackagePage.xaml.cs):

- **New York** opens OpenStreetMap data in the [shared New York viewer](../NewYorkView.xaml.cs). See [NewYorkData](../../../Providers/NewYorkData.cs) for downloading and opening the file.
- **USGS** lets you pan to a US location and download topographic maps for that area. [UsgsTopoPage](UsgsTopoPage.xaml.cs) manages the displayed packages; [UsgsTopo](UsgsTopo.cs) finds and caches them.

**WinUIEx.Maps.Extras:** [GeoPackageSource](../../../../WinUIEx.Maps.Extras/GeoPackageSource.cs) reads local data and [GeoPackageLayer](../../../../WinUIEx.Maps.Extras/GeoPackageLayer.cs) displays one or more packages. [VectorStyleBuilder](../../../../WinUIEx.Maps.Extras/VectorStyleBuilder.cs) defines the initial styles. Use the [style editor](../../StyleEditor) to change how the features appear.

![GeoPackage sample](https://github.com/user-attachments/assets/3c0e5444-6f90-4849-a7de-c94b96e9a463)
