using MapSample.Providers;
using Microsoft.UI.Xaml.Controls;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Geolocation;
using Windows.Storage;
using WinUIEx.Maps;
using WinUIEx.Maps.Extras;

namespace MapSample.Samples.CustomLocalData;

public sealed partial class NewYorkView : UserControl
{
    internal NewYorkView(bool mbTiles)
    {
        InitializeComponent();
        if (mbTiles)
            Description.Text = "New York OpenStreetMap data from BBBike. Shortbread vector tiles through source zoom 14.";
        else
            Map.Pitch = 45;
        Map.Center = new Geopoint(new BasicGeoposition { Longitude = -73.9857, Latitude = 40.7484 });
        Map.ZoomLevel = 16;
        Map.Tapped += AttributesOverlay.Map_Tapped;
        string path = Path.Combine(ApplicationData.Current.LocalFolder.Path, mbTiles ? "new-york.mbtiles" : "new-york.gpkg");
        Downloads.Configure(mbTiles ? "New York MBTiles" : "New York GeoPackage",
            mbTiles ? "About 300 MB to download." : "About 1.2 GB to download. Allow 5 GB for extraction plus space for the spatial index.",
            () => File.Exists(path) || File.Exists(path + ".zip"),
            token => OpenAsync(path, mbTiles, token),
            () =>
            {
                Editor.Clear();
                AttributesOverlay.Clear();
                Map.Layers.Clear();
                return Task.Run(() => NewYorkData.DeleteAsync(path));
            });
    }

    private async Task OpenAsync(string path, bool mbTiles, CancellationToken token)
    {
        var status = Downloads.Progress(token);
        if (!File.Exists(path))
        {
            var (download, unzip) = Downloads.ShowProgress(token);
            await Task.Run(() => NewYorkData.EnsureFileAsync(path, download, unzip, status, token));
            token.ThrowIfCancellationRequested();
        }
        TileLayerBase layer;
        if (mbTiles)
        {
            var tiles = new MBTilesLayer(path, NewYorkStyle.Shortbread) { MaxSourceZoom = 14 };
            Editor.Bind(Map, () => tiles.StyleJson, tiles.SetStyle);
            layer = tiles;
        }
        else
        {
            var source = await Task.Run(() => NewYorkData.OpenGeoPackage(path, status, token));
            token.ThrowIfCancellationRequested();
            var package = new GeoPackageLayer(source, NewYorkStyle.GeoPackage)
            {
                TileSize = 512, MinSourceZoom = 13, MinZoom = 14, MaxSourceZoom = 20,
            };
            Editor.Bind(Map, () => package.StyleJson!, package.SetStyle, () => [source]);
            layer = package;
        }
        layer.FadeDuration = TimeSpan.Zero;
        layer.Attribution = "© OpenStreetMap contributors";
        layer.AttributionLink = new Uri("https://www.openstreetmap.org/copyright");
        Map.Layers.Add(layer);
    }
}
