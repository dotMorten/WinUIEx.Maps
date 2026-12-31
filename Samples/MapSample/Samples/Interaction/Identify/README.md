# Identify

Identification answers two questions: **what did the user point at**, and **what data describes it**? `MapControl.IdentifyAsync` returns a hit on a rendered feature. `GetFeatureAsync` resolves that hit to the underlying record when you need its attributes.

## Pick in screen coordinates

Use a point relative to the map, not the window or a longitude/latitude pair. In a `Tapped` handler:

```csharp
var hit = await Map.IdentifyAsync(e.GetPosition(Map), tolerance: 6);
if (hit is { } result && await result.GetFeatureAsync() is { } feature)
{
    foreach (var (key, value) in feature.Attributes)
        Attributes.Text += $"{key}: {value}\n";
}
```

`tolerance` is a search radius in device-independent pixels. Zero requires an exact hit. Within a larger radius, an exact hit wins, followed by the nearest painted feature, with drawing order breaking ties. A thick road can therefore be selected away from its centerline. Use `IdentifyAllAsync` to inspect overlapping features instead of choosing just one.

## Handle missing and superseded results

No hit, a hit whose feature is no longer available, and a feature with no attributes are different results. The [page](IdentifyPage.xaml.cs) handles each separately. In hover mode it finishes the active lookup, then processes only the latest queued pointer position. A new selection cancels obsolete work. Passing the same cancellation token to identification and feature retrieval prevents stale results from replacing a newer selection.

The sample reuses the [OpenStreetMap 3D vector layer](../../CustomOnlineData/OpenStreetMap3DVectorTiles). Raster pixels have no feature records. For a [map element](../MapElements), use `result.MapElement` to get the original object instead. See [Identify features and map elements](../../../../../docs/identify.md) for the full hit rules.

![Identify sample](https://github.com/user-attachments/assets/ad2ba0bc-b2bd-4ba6-9c9a-9b417fc55e43)
