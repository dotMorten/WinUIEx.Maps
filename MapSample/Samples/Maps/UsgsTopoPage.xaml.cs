using MapSample.Providers;
using MapSample.Services;
using Microsoft.Data.Sqlite;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Geolocation;
using Windows.Storage;
using WinUIEx.Maps;
using MapControl = WinUIEx.Maps.MapControl;

namespace MapSample.Samples.Maps;

public sealed partial class UsgsTopoPage : Page
{
    private ImmutableArray<GeoPackage> _packages = [];
    private readonly DispatcherTimer _viewTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private static readonly DependencyProperty[] CameraProperties =
        [MapControl.CenterProperty, MapControl.ZoomLevelProperty, MapControl.HeadingProperty, MapControl.PitchProperty];
    private readonly long[] _subscriptions = new long[CameraProperties.Length];
    private int _remainingChecks;
    private string _summary = "Source: USGS Topo Map Data and Topo Stylesheet. Colors are local to this sample.";
    private CancellationTokenSource? _load;

    public UsgsTopoPage()
    {
        InitializeComponent();
        Map.Tapped += AttributesOverlay.Map_Tapped;
        Map.MapServiceToken = MapServiceTokenStore.Current;
        if (string.IsNullOrWhiteSpace(Map.MapServiceToken))
            _summary = "Set an Azure Maps token on Home to see the background map.";
        Map.Center = new Geopoint(new BasicGeoposition { Longitude = -121.76, Latitude = 46.85 });
        Map.ZoomLevel = 15;
        Loaded += (_, _) =>
        {
            for (int i = 0; i < CameraProperties.Length; i++)
                _subscriptions[i] = Map.RegisterPropertyChangedCallback(CameraProperties[i], (_, _) => ViewChanged());
            ViewChanged();
        };
        Map.SizeChanged += (_, _) =>
        {
            if (IsLoaded)
                ViewChanged();
        };
        // The displayed corners can keep moving after the camera target changes.
        _viewTimer.Tick += (_, _) =>
        {
            UpdateSelection();
            if (--_remainingChecks == 0)
                _viewTimer.Stop();
        };
        Unloaded += (_, _) =>
        {
            _viewTimer.Stop();
            for (int i = 0; i < CameraProperties.Length; i++)
                Map.UnregisterPropertyChangedCallback(CameraProperties[i], _subscriptions[i]);
            _load?.Cancel();
        };
    }

    private void ViewChanged()
    {
        _remainingChecks = 8;
        if (!_viewTimer.IsEnabled)
            _viewTimer.Start();
    }

    private UsgsTopo? UpdateSelection()
    {
        const string zoomHint = "Zoom in to select up to 64 quadrangles.";
        if (Map.ZoomLevel < 10)
            return Disable(zoomHint);

        double west = 180, east = -180, south = 90, north = -90;
        foreach (double x in new[] { 0, Map.ActualWidth })
        foreach (double y in new[] { 0, Map.ActualHeight })
        {
            if (!Map.TryGetLocationFromOffset(new(x, y), out Geopoint location))
            {
                return Disable("Reduce the tilt so all four corners show ground.");
            }
            var point = location.Position;
            west = Math.Min(west, point.Longitude);
            east = Math.Max(east, point.Longitude);
            south = Math.Min(south, point.Latitude);
            north = Math.Max(north, point.Latitude);
        }

        var area = new UsgsTopo(west, south, east, north);
        if (!area.FitsGrid)
            return Disable(zoomHint);

        if (_load is null)
        {
            LoadArea.IsEnabled = true;
            Status.Text = _summary;
        }
        return area;

        UsgsTopo? Disable(string reason)
        {
            if (_load is null)
            {
                LoadArea.IsEnabled = false;
                Status.Text = reason;
            }
            return null;
        }
    }

    private async void LoadArea_Click(object sender, RoutedEventArgs e)
    {
        if (_load is not null)
        {
            _load.Cancel();
            return;
        }
        var area = UpdateSelection();
        if (area is null)
            return;

        using var load = new CancellationTokenSource();
        _load = load;
        LoadProgress.IsActive = true;
        LoadArea.Content = "Cancel";
        Status.Text = "Looking up USGS quadrangles…";
        IProgress<string> progress = new Progress<string>(message =>
        {
            if (_load == load)
                Status.Text = message;
        });
        try
        {
            string folder = Path.Combine(ApplicationData.Current.LocalCacheFolder.Path, "UsgsTopo");
            var products = await Task.Run(() => area.PreviewAsync(folder, load.Token));
            load.Token.ThrowIfCancellationRequested();
            if (products.IsEmpty)
            {
                _summary = "No USGS GeoPackages found here. Try another US area.";
                return;
            }
            int cached = await Task.Run(() => products.Count(p => File.Exists(p.Path)), load.Token);
            load.Token.ThrowIfCancellationRequested();
            string selection = products.Length <= 3
                ? string.Join(", ", products.Select(p => p.Name))
                : $"{products.Length} quadrangles";
            LoadProgress.IsActive = false;
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = $"Load {products.Length} USGS quadrangle(s)?",
                Content = $"{selection}\n{products.Length - cached} to download, {cached} cached. " +
                    "The 8 GiB cache keeps whole GeoPackages and evicts older, unused files.",
                PrimaryButtonText = cached == products.Length ? "Load cached data" : "Download and load",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                _summary = "Load canceled.";
                return;
            }
            LoadProgress.IsActive = true;
            var active = _packages;
            var packages = await Task.Run(() => UsgsTopo.LoadAsync(products, active, progress, load.Token));
            load.Token.ThrowIfCancellationRequested();
            var layer = new GeoPackageTileLayer(packages, UsgsTopo.Style)
            {
                TileSize = 256,
                MinZoom = 10,
                MinSourceZoom = 10,
                MaxSourceZoom = 18,
                FadeDuration = TimeSpan.Zero,
                Attribution = "USGS The National Map",
                AttributionLink = new Uri("https://www.usgs.gov/tools/download-data-maps-national-map"),
            };
            AttributesOverlay.Clear();
            if (_packages.IsEmpty)
                Map.Layers.Add(layer);
            else
                Map.Layers[0] = layer;
            _packages = packages;
            _summary = $"USGS: {selection}. {products.Length - cached} downloaded, {cached} from cache.";
        }
        catch (OperationCanceledException)
        {
            _summary = load.IsCancellationRequested ? "Load canceled." : "USGS request timed out. Try again.";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or HttpRequestException or SqliteException or JsonException)
        {
            _summary = $"Could not load this area: {ex.Message}";
        }
        finally
        {
            _load = null;
            LoadProgress.IsActive = false;
            LoadArea.Content = "Load this area";
            if (IsLoaded)
                UpdateSelection();
        }
    }
}
