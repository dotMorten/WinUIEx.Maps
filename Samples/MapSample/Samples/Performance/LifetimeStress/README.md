# Map lifetime stress test

Choose a map style and run continuously to create a new control every second. Watch the reported process memory as old maps are removed and collected. Try the blank style as a baseline before testing Azure imagery with a key configured on **Home**.

[LifetimeStressPage.xaml.cs](LifetimeStressPage.xaml.cs) manages the replacement cycle and memory measurements. [PerformanceMapFactory](../PerformanceMapFactory.cs) supplies the map configuration.

![Map lifetime stress test showing memory measurements](https://github.com/user-attachments/assets/d6ef003c-ba03-44b5-9132-254bea2329fd)
