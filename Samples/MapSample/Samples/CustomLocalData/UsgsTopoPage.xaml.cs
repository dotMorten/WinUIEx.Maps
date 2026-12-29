using MapSample.Providers;
using MapSample.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Geolocation;
using Windows.Storage;
using WinUIEx.Maps;
using WinUIEx.Maps.Extras;
using MapControl = WinUIEx.Maps.MapControl;

namespace MapSample.Samples.CustomLocalData;

public sealed partial class UsgsTopoPage : Page
{
    private readonly string _folder = Path.Combine(ApplicationData.Current.LocalCacheFolder.Path, "UsgsTopo");
    private ImmutableArray<GeoPackageSource> _packages = [];
    private GeoPackageLayer? _layer;
    private ImmutableArray<UsgsProduct> _cache;
    private ImmutableArray<UsgsProduct> _visible = [];
    private readonly DispatcherTimer _viewTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private static readonly DependencyProperty[] CameraProperties =
        [MapControl.CenterProperty, MapControl.ZoomLevelProperty, MapControl.HeadingProperty, MapControl.PitchProperty];
    private readonly long[] _subscriptions = new long[CameraProperties.Length];

    public UsgsTopoPage()
    {
        InitializeComponent();
        Map.Tapped += AttributesOverlay.Map_Tapped;
        Map.MapServiceToken = MapServiceTokenStore.Current;
        Map.Center = new Geopoint(new BasicGeoposition { Longitude = -121.76, Latitude = 46.85 });
        Map.ZoomLevel = 15;
        Downloads.SetActions(false, false);
        Downloads.Message = "Opening saved maps...";
        Downloads.Download = DownloadAsync;
        Downloads.Delete = DeleteAsync;
        Loaded += (_, _) =>
        {
            for (int i = 0; i < CameraProperties.Length; i++)
                _subscriptions[i] = Map.RegisterPropertyChangedCallback(CameraProperties[i], (_, _) => ViewChanged());
            ViewChanged();
        };
        Map.SizeChanged += (_, _) => ViewChanged();
        _viewTimer.Tick += async (_, _) =>
        {
            if (Downloads.IsBusy)
                return;
            _viewTimer.Stop();
            var area = GetArea();
            if (area is null)
                return;
            if (_cache.IsDefault)
            {
                await Downloads.RunAsync(async token =>
                {
                    _cache = await Task.Run(() => UsgsTopo.ReadCacheAsync(_folder, token));
                    token.ThrowIfCancellationRequested();
                    await SelectAsync(area, token);
                });
            }
            else
            {
                await SelectAsync(area);
            }
        };
        Unloaded += (_, _) =>
        {
            _viewTimer.Stop();
            for (int i = 0; i < CameraProperties.Length; i++)
                Map.UnregisterPropertyChangedCallback(CameraProperties[i], _subscriptions[i]);
        };
    }

    private void ViewChanged()
    {
        if (!IsLoaded)
            return;
        _viewTimer.Stop();
        _viewTimer.Start();
    }

    private UsgsTopo? GetArea()
    {
        const string zoomHint = "Zoom in to select up to 64 quadrangles.";
        if (Map.ZoomLevel < 10)
            return Disable(zoomHint);

        double west = 180, east = -180, south = 90, north = -90;
        foreach (double x in new[] { 0, Map.ActualWidth })
        foreach (double y in new[] { 0, Map.ActualHeight })
        {
            if (!Map.TryGetLocationFromOffset(new(x, y), out Geopoint location))
                return Disable("Reduce the tilt so all four corners show ground.");
            var point = location.Position;
            west = Math.Min(west, point.Longitude);
            east = Math.Max(east, point.Longitude);
            south = Math.Min(south, point.Latitude);
            north = Math.Max(north, point.Latitude);
        }
        var area = new UsgsTopo(west, south, east, north);
        return area.FitsGrid ? area : Disable(zoomHint);

        UsgsTopo? Disable(string reason)
        {
            Downloads.SetActions(false, false);
            Downloads.Message = reason;
            return null;
        }
    }

    private async Task SelectAsync(UsgsTopo area, CancellationToken token = default)
    {
        _visible = [.. _cache.Where(p => area.Intersects(p.Bounds))];
        bool missing = !area.IsCoveredBy(_visible);
        Downloads.SetActions(missing, !_visible.IsEmpty);
        Downloads.Dataset = $"the {_visible.Length} saved USGS quadrangle(s) in this view";
        if (_visible.IsEmpty)
        {
            Downloads.Message = "Download topographic maps for the visible area.";
            return;
        }
        Downloads.Message = $"Using saved USGS maps: {Selection(_visible)}.";
        if (_visible.All(p => _packages.Any(active => active.Path == p.Path)))
            return;
        if (token.CanBeCanceled)
            await OpenAsync(_visible, token);
        else
            await Downloads.RunAsync(t => OpenAsync(_visible, t));
    }

    private async Task DownloadAsync(CancellationToken token)
    {
        var area = GetArea();
        if (area is null)
            return;
        Downloads.Message = "Looking up USGS quadrangles...";
        var products = await Task.Run(() => area.PreviewAsync(_folder, token));
        token.ThrowIfCancellationRequested();
        if (products.IsEmpty)
        {
            Downloads.Message = "No USGS GeoPackages found here. Try another US area.";
            return;
        }
        int missing = products.Count(p => p.Uri is not null);
        if (missing > 0)
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = $"Download {missing} USGS quadrangle(s)?",
                Content = $"{Selection(products)}\nThe 8 GiB cache evicts older, unused files.",
                PrimaryButtonText = "Download",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                Downloads.Message = "Download canceled.";
                return;
            }
        }
        _cache = default;
        await OpenAsync(products, token);
        ViewChanged();
    }

    private static string Selection(ImmutableArray<UsgsProduct> products) => products.Length <= 3
        ? string.Join(", ", products.Select(p => p.Name)) : $"{products.Length} quadrangles";

    private async Task OpenAsync(ImmutableArray<UsgsProduct> products, CancellationToken token)
    {
        var active = _packages;
        var progress = Downloads.Progress(token);
        var packages = await Task.Run(() => UsgsTopo.LoadAsync(products, active, progress, token));
        token.ThrowIfCancellationRequested();
        var layer = new GeoPackageLayer(packages, _layer?.StyleJson ?? UsgsTopo.Style)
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
        _layer = layer;
        if (_packages.IsEmpty)
        {
            Map.Layers.Add(layer);
            Editor.Bind(Map, () => _layer.StyleJson!, json => _layer.SetStyle(json), () => [.. _packages]);
        }
        else
            Map.Layers[0] = layer;
        _packages = packages;
        Downloads.Message = $"Using saved USGS maps: {Selection(products)}.";
    }

    private async Task DeleteAsync()
    {
        Editor.Clear();
        AttributesOverlay.Clear();
        Map.Layers.Clear();
        _layer = null;
        _packages = [];
        _cache = default;
        var visible = _visible;
        await Task.Run(() => UsgsTopo.DeleteAsync(visible));
        Downloads.SetActions(true, false);
        Downloads.Message = "Download topographic maps for the visible area.";
        ViewChanged();
    }
}
