# Icon stress test

`MapIcon` is a lightweight map element, not a XAML control for each point. That distinction lets the sample display 100,000 locations using a small set of shared `FontIcon` visuals. Zoom in to see individual symbols and watch their positions and appearances change.

## Separate visual creation from data creation

The [page](StressTestPage.xaml.cs) creates the `IconElement` objects on the UI thread. A worker then builds the array of `MapIcon` instances, assigning a location and a reference to an existing visual to each. It does not read or modify XAML properties on the worker.

```csharp
IconElement[] visuals = CreateStressIconElements();
var icons = await Task.Run(() => CreateStressIcons(visuals, token));
if (icons is null || token.IsCancellationRequested)
    return;

_stressLayer.MapElements.AddRange(icons);
Map.Layers.Add(_stressLayer);
```

The continuation runs on the UI thread. `AddRange` populates the collection in one batch before the layer is attached. Sharing an `IconElement` lets the map reuse its rasterized appearance instead of treating every point as a different image.

## Update properties without rebuilding the collection

Each cycle makes 2,000 random selections. The worker assigns a new `Location` and switches `IconElement` to another already-created visual. It can update these lightweight element properties off the UI thread. **Collection changes and XAML access still belong on the UI thread.** For example, swapping an icon reference is different from changing a `FontIcon`'s `Glyph` on the worker.

The loop checks for cancellation between updates and during its 16 ms wait. That wait paces the producer; it does not guarantee a particular frame rate. Stopping cancels the work, removes the stress layer and clears its elements without removing the underlying tile layer.

![Map with the 100,000-icon stress test running](https://github.com/user-attachments/assets/63b47a80-77a4-4362-aa1a-a2054fb76275)
