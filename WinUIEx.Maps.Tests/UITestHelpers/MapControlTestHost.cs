using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Runtime.CompilerServices;
using Windows.Devices.Geolocation;

namespace WinUIEx.Maps.Tests.UITestHelpers;

public abstract class MapControlTestHost
{
    private static TitleBar _titleBar = null!;
    private FrameworkElement? _loadedElement;

    internal static Window Window { get; private set; } = null!;
    internal static ContentControl ContentHost { get; private set; } = null!;

    internal static void Initialize(Window window, TitleBar titleBar, ContentControl contentHost)
    {
        Window = window;
        _titleBar = titleBar;
        ContentHost = contentHost;
    }

    protected Task<MapControl> LoadMapControlAsync([CallerMemberName] string testName = "") =>
        LoadUIAsync(CreateMapControl(), testName);

    protected Task<MapControl> LoadMapControlAsync(
        BasicGeoposition initialCenter, double initialZoomLevel, [CallerMemberName] string testName = "")
    {
        MapControl map = CreateMapControl();
        map.MapStyle = MapStyle.Blank;
        map.Center = new Geopoint(initialCenter);
        map.ZoomLevel = initialZoomLevel;
        return LoadUIAsync(map, testName);
    }

    protected async Task<T> LoadUIAsync<T>(T element, [CallerMemberName] string testName = "")
        where T : FrameworkElement
    {
        ArgumentNullException.ThrowIfNull(element);
        if (ContentHost.Content is not null)
            throw new InvalidOperationException("The WinUI test host already contains UI.");

        _loadedElement = element;
        _titleBar.Subtitle = testName;
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnLoaded(object sender, RoutedEventArgs args) => loaded.TrySetResult();
        element.Loaded += OnLoaded;
        try
        {
            ContentHost.Content = element;
            if (!element.IsLoaded)
                await loaded.Task.WaitAsync(TimeSpan.FromSeconds(30));
            return element;
        }
        finally
        {
            element.Loaded -= OnLoaded;
        }
    }

    [TestCleanup]
    public async Task UnloadUIAsync()
    {
        if (_loadedElement is not { } element)
            return;

        _loadedElement = null;
        _titleBar.Subtitle = string.Empty;
        if (!ReferenceEquals(ContentHost.Content, element))
            return;

        var unloaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnUnloaded(object sender, RoutedEventArgs args) => unloaded.TrySetResult();
        element.Unloaded += OnUnloaded;
        try
        {
            bool wasLoaded = element.IsLoaded;
            ContentHost.Content = null;
            if (wasLoaded)
                await unloaded.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            element.Unloaded -= OnUnloaded;
        }
    }

    private static MapControl CreateMapControl() =>
        new()
        {
            Width = 640,
            Height = 480,
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent),
        };
}
