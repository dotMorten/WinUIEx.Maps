# Camera binding

Use two-way binding when the map and another control should both be able to change the camera. `MapControl.Center`, `ZoomLevel`, `Heading` and `Pitch` are dependency properties. A gesture updates them just as a programmatic change does.

## Give both controls the same source

In [CameraBindingPage.xaml](CameraBindingPage.xaml), the slider and map bind to the same `CameraViewModel` instance. Here is the zoom path in isolation:

```xml
<Slider Minimum="0" Maximum="22"
        Value="{x:Bind ViewModel.ZoomLevel, Mode=TwoWay}" />
<map:MapControl ZoomLevel="{x:Bind ViewModel.ZoomLevel, Mode=TwoWay}" />
```

Move the slider and its `Value` updates the view model. The model raises `PropertyChanged`, so the map receives the new zoom. Zoom on the map and the same path runs in reverse. `Mode=TwoWay` matters on **both** bindings: `x:Bind` normally reads a value only once.

## Bind two sliders to one geographic point

`Center` is a `Geopoint`, but each coordinate slider edits a `double`. The [view model](CameraBindingPage.xaml.cs) handles that difference:

- A longitude or latitude edit constructs a new `Geopoint` from both coordinates and notifies the `Center` binding.
- A pan supplies a new `Center`. Its setter reads `Position`, updates both backing fields and notifies the coordinate and formatted text bindings. It avoids calling both coordinate setters, which would construct intermediate centers.

The model uses `ObservableObject.SetProperty` to skip unchanged values. It also normalizes headings so a complete turn returns to zero. The bindings work with `MapStyle.Blank` even if no Azure key is available.

![Camera binding sample](https://github.com/user-attachments/assets/b9cd1d8b-c7b1-4182-a75f-e34d27f7227b)
