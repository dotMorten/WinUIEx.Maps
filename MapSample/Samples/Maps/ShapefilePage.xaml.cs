using MapSample.Providers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Geolocation;
using Windows.Storage;

namespace MapSample.Samples.Maps;

public sealed partial class ShapefilePage : Page
{
    private CancellationTokenSource? _load;

    public ShapefilePage()
    {
        InitializeComponent();
        Map.Tapped += AttributesOverlay.Map_Tapped;
        Map.Center = new Geopoint(new BasicGeoposition { Latitude = 18.7, Longitude = -66.5 });
        Map.ZoomLevel = 7;
        Unloaded += (_, _) => _load?.Cancel();
    }

    private async void LoadContours_Click(object sender, RoutedEventArgs e)
    {
        if (_load is not null)
        {
            _load.Cancel();
            return;
        }
        using var load = new CancellationTokenSource();
        _load = load;
        LoadContours.Content = "Cancel";
        LoadProgress.IsActive = true;
        Status.Text = "Opening USGS bathymetry...";
        try
        {
            string cache = ApplicationData.Current.LocalCacheFolder.Path;
            var source = await Task.Run(() => UsgsBathymetry.OpenAsync(cache, load.Token), load.Token);
            load.Token.ThrowIfCancellationRequested();
            Map.Layers.Add(new ShapefileTileLayer(source, UsgsBathymetry.Style)
            {
                Bounds = source.Bounds,
                TileSize = 256,
                MaxSourceZoom = 12,
                Attribution = "USGS Open-File Report 2005-1066",
                AttributionLink = new Uri("https://pubs.usgs.gov/of/2005/1066/htmldocs/meta.htm"),
            });
            LoadRow.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException)
        {
            Status.Text = load.IsCancellationRequested ? "Load canceled." : "USGS request timed out. Try again.";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or HttpRequestException)
        {
            Status.Text = $"Could not load contours: {ex.Message}";
        }
        finally
        {
            _load = null;
            LoadProgress.IsActive = false;
            LoadContours.Content = "Load contours";
        }
    }
}
