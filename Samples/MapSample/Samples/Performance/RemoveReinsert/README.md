# Remove and reinsert

Toggle **Map inserted** to remove a map from the visual tree and add the same instance back. This isolates attachment and detachment from creating a new control.

[RemoveReinsertPage.xaml.cs](RemoveReinsertPage.xaml.cs) uses the shared [PerformanceMapFactory](../PerformanceMapFactory.cs). Configure an Azure Maps key on **Home** for the road map.

![Remove and reinsert sample](https://github.com/user-attachments/assets/1345f8d6-1387-49d5-a144-7cd4cb5a693e)
