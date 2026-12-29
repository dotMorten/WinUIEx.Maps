using MapSample.Providers;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Threading.Tasks;
using Windows.Devices.Geolocation;
using Windows.Storage;
using WinUIEx.Maps.Extras;

namespace MapSample.Samples.CustomLocalData;

public sealed partial class ShapefilePage : Page
{
    public ShapefilePage()
    {
        InitializeComponent();
        Map.Tapped += AttributesOverlay.Map_Tapped;
        Map.Center = new Geopoint(new BasicGeoposition { Latitude = 18.7, Longitude = -66.5 });
        Map.ZoomLevel = 7;
        string cache = ApplicationData.Current.LocalCacheFolder.Path;
        Downloads.Configure("USGS bathymetry", "About 2.4 MB to download.",
            () => UsgsBathymetry.IsSaved(cache),
            async token =>
            {
                var source = await Task.Run(() => UsgsBathymetry.OpenAsync(cache, token), token);
                token.ThrowIfCancellationRequested();
                var layer = new ShapefileLayer(source, UsgsBathymetry.Style)
                {
                    TileSize = 256,
                    MaxSourceZoom = 12,
                    Attribution = "USGS Open-File Report 2005-1066",
                    AttributionLink = new Uri("https://pubs.usgs.gov/of/2005/1066/htmldocs/meta.htm"),
                };
                Map.Layers.Add(layer);
                Editor.Bind(Map, () => layer.StyleJson, layer.SetStyle, () => [source]);
            },
            () =>
            {
                Editor.Clear();
                AttributesOverlay.Clear();
                Map.Layers.Clear();
                return Task.Run(() => UsgsBathymetry.DeleteAsync(cache));
            });
    }
}
