# MBTiles

Download New York vector tiles and change their appearance with **Edit Map Style**. The sample uses a local MBTiles archive rather than requesting each tile over HTTP.

[MBTilesPage](MBTilesPage.xaml.cs) selects the MBTiles path in the [shared New York viewer](../NewYorkView.xaml.cs). The [download code](../../../Providers/NewYorkData.cs) and [styles](../../../Providers/NewYorkStyle.cs) are shared with [GeoPackage](../GeoPackage).

**WinUIEx.Maps.Extras:** [MBTilesLayer](../../../../WinUIEx.Maps.Extras/MBTilesLayer.cs) reads the archive and applies the Shortbread style built with [VectorStyleBuilder](../../../../WinUIEx.Maps.Extras/VectorStyleBuilder.cs). The [style editor](../../StyleEditor) updates it in place.

![MBTiles sample](https://github.com/user-attachments/assets/ab1f8771-8657-4f07-98cb-73eba975ddd8)
