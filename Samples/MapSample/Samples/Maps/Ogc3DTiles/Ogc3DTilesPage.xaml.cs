using MapSample.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Threading.Tasks;
using Windows.Devices.Geolocation;
using Windows.Storage;
using WinUIEx.Maps;

namespace MapSample.Samples.Maps;

public sealed partial class Ogc3DTilesPage : Page
{
    private const string ArcGisServices = "https://tiles.arcgis.com/tiles/uujCiiEZAflDbdxE/arcgis/rest/services/";
    private const string TowerPath = "cfb746ade06198cbd4f20a7541c90ed2e4675d5d/Specs/Data/Cesium3DTiles/GaussianSplats/tower";
    private readonly Ogc3DTilesLayer _layer = new();

    public Ogc3DTilesPage()
    {
        InitializeComponent();
        Map.MapServiceToken = MapServiceTokenStore.Current;
        Map.MapStyle = string.IsNullOrWhiteSpace(Map.MapServiceToken) ? MapStyle.Blank : MapStyle.Satellite;
        BasemapNotice.IsOpen = Map.MapStyle == MapStyle.Blank;
        ScenePicker.SelectedIndex = 1;
        Map.Layers.Add(_layer);
    }

    private void ScenePicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        bool offline = ScenePicker.SelectedIndex >= 3;
        Downloads.Visibility = offline ? Visibility.Visible : Visibility.Collapsed;
        Uri? source = null;
        SavedTileset? download = null;
        switch (ScenePicker.SelectedIndex)
        {
            case 0:
                Map.Center = new Geopoint(new BasicGeoposition { Latitude = 39.744117, Longitude = -105.020489 });
                Map.ZoomLevel = 17;
                _layer.Attribution = "ArcGIS Reality";
                _layer.AttributionLink = new Uri("https://www.arcgis.com/home/item.html?id=a1edea97b7be4324b32bff4619595978");
                source = new Uri(ArcGisServices + "Denver_Mile_High_Stadium_Drone_3D_Gaussian_Splat/3DTilesServer/tileset.json");
                break;
            case 1:
                // Center on a populated detail tile in the 4647_52463 survey section.
                Map.Center = new Geopoint(new BasicGeoposition { Latitude = 47.371896, Longitude = 8.536963 });
                Map.ZoomLevel = 18;
                _layer.Attribution = "Data courtesy of Wingtra";
                _layer.AttributionLink = new Uri("https://www.arcgis.com/home/item.html?id=34215399d6f346f3a2328fa243c87fd7");
                source = new Uri(ArcGisServices + "Zurich_Drone_3D_Gaussian_Splat/3DTilesServer/tileset.json");
                break;
            case 2:
            case 3:
                Map.Center = new Geopoint(new BasicGeoposition { Latitude = 44.516825421, Longitude = -93.171520450 });
                Map.ZoomLevel = 20.5;
                _layer.Attribution = "CesiumJS Contributors";
                _layer.AttributionLink = new Uri($"https://github.com/CesiumGS/cesium/tree/{TowerPath}");
                source = new Uri($"https://raw.githubusercontent.com/CesiumGS/cesium/{TowerPath}/tileset.json");
                if (offline)
                    download = SavedTileset.Tower(ApplicationData.Current.LocalCacheFolder.Path, source);
                break;
            case 4:
                Map.Center = new Geopoint(new BasicGeoposition { Latitude = 62.58110458, Longitude = 9.03222501 });
                Map.ZoomLevel = 17;
                _layer.Attribution = "StatnettKart";
                download = SavedTileset.Archive(ApplicationData.Current.LocalCacheFolder.Path,
                    "Driva Bridge", "3f5ec74c4e664988ba2a5115e9e5cd9d", 38_811_852);
                break;
            case 5:
                Map.Center = new Geopoint(new BasicGeoposition { Latitude = 37.4324734, Longitude = -81.58404368 });
                Map.ZoomLevel = 18;
                _layer.Attribution = "justin_Region1";
                download = SavedTileset.Archive(ApplicationData.Current.LocalCacheFolder.Path,
                    "McDowell County Courthouse", "5fae51fb43bc462296fb86ff71ae2cd8", 40_342_868);
                break;
            default:
                return;
        }

        Map.Pitch = 55;
        Map.Heading = 20;
        if (download != null)
        {
            if (download.ItemLink != null)
                _layer.AttributionLink = download.ItemLink;
            SelectDownload(download);
        }
        else
            _layer.Source = source;
    }

    private void SelectDownload(SavedTileset scene)
    {
        void Refresh()
        {
            bool saved = scene.IsSaved;
            _layer.Source = saved ? new Uri(scene.LocalPath) : null;
            Downloads.Message = saved ? $"Using saved {scene.Name}." : scene.Hint;
            Downloads.SetActions(!saved, saved);
        }

        Downloads.Dataset = scene.Name;
        Downloads.Download = async token =>
        {
            ScenePicker.IsEnabled = false;
            try
            {
                Downloads.Message = $"Downloading {scene.Name}...";
                var progress = Downloads.Progress(token);
                await Task.Run(() => scene.DownloadAsync(progress, token), token);
                token.ThrowIfCancellationRequested();
                Refresh();
            }
            finally { ScenePicker.IsEnabled = true; }
        };
        Downloads.Delete = async () =>
        {
            ScenePicker.IsEnabled = false;
            _layer.Source = null;
            try { await Task.Run(scene.DeleteAsync); }
            finally
            {
                ScenePicker.IsEnabled = true;
                Refresh();
            }
        };
        Refresh();
    }
}
