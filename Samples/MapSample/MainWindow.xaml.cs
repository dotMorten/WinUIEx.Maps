using MapSample.Samples.CustomLocalData;
using MapSample.Samples.CustomOnlineData;
using MapSample.Samples.Interaction;
using MapSample.Samples.Maps;
using MapSample.Samples.Performance;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.Graphics;

namespace MapSample;

public sealed partial class MainWindow : Window
{
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr window);

    public MainWindow()
    {
        WinUIEx.WindowManager.Get(this).PersistenceId = "MainWindow";
        InitializeComponent();
        AppWindow.SetIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppTitleBar.ActualThemeChanged += (_, _) => UpdateTitleBarTheme();
        UpdateTitleBarTheme();
        ResizeWindow(1280, 820);
        SampleNavigation.SelectedItem = HomeItem;
        Navigate("home", "Home");
    }

    private void UpdateTitleBarTheme() => AppWindow.TitleBar.PreferredTheme =
        AppTitleBar.ActualTheme == ElementTheme.Dark
            ? Microsoft.UI.Windowing.TitleBarTheme.Dark
            : Microsoft.UI.Windowing.TitleBarTheme.Light;

    private void ResizeWindow(double width, double height)
    {
        IntPtr window = Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        double scale = GetDpiForWindow(window) / 96d;
        AppWindow.Resize(new SizeInt32(
            (int)Math.Round(width * scale),
            (int)Math.Round(height * scale)));
    }

    private void AppTitleBar_PaneToggleRequested(TitleBar sender, object args) =>
        SampleNavigation.IsPaneOpen = !SampleNavigation.IsPaneOpen;

    internal void NavigateHome() => SampleNavigation.SelectedItem = HomeItem;

    internal void SelectSample(string tag)
    {
        foreach (var entry in SampleNavigation.MenuItems)
        {
            if (entry is NavigationViewItem item && item.Tag is string key && key == tag)
            {
                SampleNavigation.SelectedItem = item;
                return;
            }
        }
    }

    private void SampleNavigation_SelectionChanged(
        NavigationView sender,
        NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItemContainer is NavigationViewItem item &&
            item.Tag is string tag)
        {
            Navigate(tag, item.Content?.ToString() ?? string.Empty);
        }
    }

    private string? _currentSampleTag;

    private void Navigate(string tag, string title)
    {
        Type pageType = tag switch
        {
            "basemaps" => typeof(BasemapPage),
            "map-comparison" => typeof(MapComparisonPage),
            "azure-traffic" or "azure-weather" => typeof(AzureOverlaysPage),
            "openstreetmap" => typeof(OpenStreetMapPage),
            "arcgis-vector" => typeof(ArcGISVectorTilesPage),
            "3d-tiles" => typeof(Ogc3DTilesPage),
            "geopackage" => typeof(GeoPackagePage),
            "mbtiles" => typeof(MBTilesPage),
            "shapefiles" => typeof(ShapefilePage),
            "openstreetmap-vector" => typeof(OpenStreetMap3DVectorTilesPage),
            "elements" => typeof(MapElementsPage),
            "identify" => typeof(IdentifyPage),
            "camera" => typeof(CameraBindingPage),
            "set-view" => typeof(TrySetViewPage),
            "location" => typeof(CurrentLocationPage),
            "stress" => typeof(StressTestPage),
            "tab-lifecycle" => typeof(TabLifecyclePage),
            "remove-reinsert" => typeof(RemoveReinsertPage),
            "reparent" => typeof(ReparentPage),
            "lifetime-stress" => typeof(LifetimeStressPage),
            _ => typeof(HomePage),
        };
        if (SampleFrame.CurrentSourcePageType != pageType || _currentSampleTag != tag)
        {
            FrameworkElement? previousSample = SampleFrame.Content as FrameworkElement;
            if (previousSample is not null)
                previousSample.Unloaded += PreviousSample_Unloaded;
            if (SampleFrame.Navigate(pageType, tag))
            {
                _currentSampleTag = tag;
                SourceLink.NavigateUri = pageType == typeof(HomePage) ? null : GetSourceUri(pageType);
                SourceLink.Visibility = SourceLink.NavigateUri is null ? Visibility.Collapsed : Visibility.Visible;
#if MAPSAMPLE_TELEMETRY
                if (pageType != typeof(HomePage))
                    Services.Telemetry.SampleViewed(tag);
#endif
            }
            else if (previousSample is not null)
                previousSample.Unloaded -= PreviousSample_Unloaded;
        }
        AppTitleBar.Subtitle = title;
    }

    private static readonly string SourceRevision = GetSourceRevision();

    private static string GetSourceRevision()
    {
        // The .NET SDK appends the source commit to the informational version.
        string? version = typeof(MainWindow).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        string? commit = version?.Split('+', '.')[^1];
        return commit is { Length: 40 } && commit.All(Uri.IsHexDigit) ? commit : "main";
    }

    private static Uri GetSourceUri(Type pageType)
    {
        const string root = "https://github.com/dotMorten/WinUIEx.Maps/tree";
        // Samples/<category>/<name>/<name>Page.xaml keeps both page files in one GitHub view.
        string category = pageType.Namespace!["MapSample.Samples.".Length..];
        string name = pageType.Name[..^"Page".Length];
        return new Uri($"{root}/{SourceRevision}/Samples/MapSample/Samples/{category}/{name}");
    }

    private void PreviousSample_Unloaded(object sender, RoutedEventArgs e)
    {
        FrameworkElement previousSample = (FrameworkElement)sender;
        previousSample.Unloaded -= PreviousSample_Unloaded;
        // Wait for navigation and queued control unload handlers to release their references.
        previousSample.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            bool returningHome = SampleFrame.Content is HomePage;
            _ = Task.Run(() =>
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, true, true);
                GC.WaitForPendingFinalizers();
                // Only the sample host knows when all maps have been retired. Return unused
                // heap pages after their finalizers run, not during map-to-map navigation.
                GC.Collect(GC.MaxGeneration,
                    returningHome ? GCCollectionMode.Aggressive : GCCollectionMode.Forced,
                    blocking: true, compacting: true);
            });
        });
    }
}
