# Shapefiles

Download USGS bathymetric contours around Puerto Rico. Tap a contour to inspect its attributes, or open **Edit Map Style** to customize how ocean depths appear.

[UsgsBathymetry.cs](UsgsBathymetry.cs) prepares the shapefile and initial style. [ShapefilePage.xaml.cs](ShapefilePage.xaml.cs) connects the layer to the [attribute overlay](../FeatureAttributesOverlay.xaml.cs) and [style editor](../../StyleEditor).

**WinUIEx.Maps.Extras:** [ShapefileSource](../../../../WinUIEx.Maps.Extras/ShapefileSource.cs) opens the contour data, [VectorStyleBuilder](../../../../WinUIEx.Maps.Extras/VectorStyleBuilder.cs) builds the contour style and [ShapefileLayer](../../../../WinUIEx.Maps.Extras/ShapefileLayer.cs) renders it on the map.

![Shapefiles sample](https://github.com/user-attachments/assets/28a21437-c41a-421f-9b56-7568bba23dcd)
