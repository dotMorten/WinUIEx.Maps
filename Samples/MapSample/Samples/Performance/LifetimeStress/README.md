# Map lifetime stress test

This sample measures what happens when the application repeatedly **replaces** a `MapControl`. Unlike [remove and reinsert](../RemoveReinsert), it does not retain the old map for reuse. The distinction is important: `Unloaded` is a visual-tree event, while garbage collection depends on whether an object is still reachable.

## Follow one replacement cycle

The [loop](LifetimeStressPage.xaml.cs) creates a map with [PerformanceMapFactory](../PerformanceMapFactory.cs), adds it to `MapHost.Children` and lets it run for a second. Before creating the next instance, it removes the old child and clears the local reference:

```csharp
MapHost.Children.Remove(map);
map = null;
await Task.Yield();
CollectReleasedMaps();
```

Yielding gives the UI thread an opportunity to process queued work. `CollectReleasedMaps` forces a collection, waits for pending finalizers and collects again. This is a diagnostic technique to make iterations easier to compare, **not** a cleanup pattern for application navigation. An event subscription or a running task that still references a map can keep it alive regardless of collection.

## Interpret the readings

| Reading | What it measures |
| --- | --- |
| `Process.WorkingSet64` | Physical memory currently resident for the process, including shared pages. |
| `Process.PrivateMemorySize64` | Memory allocated exclusively to the process, not necessarily all resident. |
| `GC.GetTotalMemory(false)` | An estimate of managed heap usage, not native graphics allocations. |

Start with `MapStyle.Blank` to establish a baseline. Then compare the custom OpenStreetMap layer with Azure imagery using a key configured on **Home**. Compare trends after warm-up at the same point in each cycle. A large working set alone does not prove that old maps are still referenced, and these process counters do not measure GPU memory directly.

![Map lifetime stress test showing memory measurements](https://github.com/user-attachments/assets/d6ef003c-ba03-44b5-9132-254bea2329fd)
