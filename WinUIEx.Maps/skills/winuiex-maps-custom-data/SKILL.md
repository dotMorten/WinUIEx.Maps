---
name: winuiex-maps-custom-data
description: Implement a WinUIEx.Maps TileLayerBase provider for offline files, GeoPackages, shapefiles, spatial databases or generated geometry. Use for TileRequest, VectorTileBuilder, cancellation and refreshing changed data.
---

# Supply tiles from application data

Derive from `WinUIEx.Maps.TileLayerBase` and add the instance to `Map.Layers`.
Set `Bounds` and source zoom limits to match the dataset. Use `MapStyle.Blank`
for a map that must not request Azure data. Let the map schedule and cache tiles.

`CreateTileRequestHandler()` runs on the UI thread. Snapshot immutable settings
there. The returned delegate runs concurrently on workers: don't capture the
layer, read dependency properties or share an unsafe database connection.

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using WinUIEx.Maps;

public sealed class LocalPngLayer(string root) : TileLayerBase
{
    protected override Func<TileRequest, CancellationToken, ValueTask> CreateTileRequestHandler()
    {
        string folder = root;
        return async (tile, token) =>
        {
            string path = System.IO.Path.Combine(folder, $"{tile.Zoom}", $"{tile.X}", $"{tile.Y}.png");
            tile.SetImage(await System.IO.File.ReadAllBytesAsync(path, token));
        };
    }
}
```

Choose **one response** per request:

- Default `GetStyleJson()` is null: use `SetImage` with an encoded square image
  matching `TileSize`.
- Return inline style JSON from `GetStyleJson()` for vectors. Use `SetVectorTile`
  for MVT bytes **or** `CreateVectorTileBuilder()` for geometry. The map completes
  the builder when the handler returns. Even an empty builder counts as a response.
- Use `SetEmpty()` for known gaps only. Propagate errors and cancellation.

For features, query a spatial index using `tile.Bounds` in geographic degrees.
Transform coordinates if the data uses a different CRS. Use `tile.Resolution`
(projected meters per pixel) to select detail. Check cancellation during long reads.
Match builder layer names to style `source-layer`. Call `AddPoint` per point,
`AddLine` per line part and `AddPolygon` per exterior with its holes following it.
Call protected `InvalidateTiles()` on the UI thread when data or style changes.

These providers are **sample code**, not package types. For shapefiles, the
SBN/SBX index finds candidates; SHX locates their records, not their geography.

[Handler and geometry guide](../../../docs/custom-vector-tiles.md#8-supply-your-own-tile-data) |
[GeoPackage provider](../../../Samples/WinUIEx.Maps.Extras/GeoPackageSource.cs), [layer](../../../Samples/WinUIEx.Maps.Extras/GeoPackageLayer.cs) and [page](../../../Samples/MapSample/Samples/CustomLocalData/UsgsTopoPage.xaml.cs) |
[Shapefile provider](../../../Samples/WinUIEx.Maps.Extras/ShapefileSource.cs), [layer](../../../Samples/WinUIEx.Maps.Extras/ShapefileLayer.cs) and [page](../../../Samples/MapSample/Samples/CustomLocalData/ShapefilePage.xaml.cs) |
[Style builder](../../../Samples/WinUIEx.Maps.Extras/VectorStyleBuilder.cs)
