using MapSample.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Threading.Tasks;
using Windows.Devices.Geolocation;
using Windows.Security.Credentials;
using Windows.Storage;
using WinUIEx.Maps;

namespace MapSample.Samples.Maps;

public sealed partial class Ogc3DTilesPage : Page
{
    private const string ArcGisServices = "https://tiles.arcgis.com/tiles/uujCiiEZAflDbdxE/arcgis/rest/services/";
    private const string TowerPath = "cfb746ade06198cbd4f20a7541c90ed2e4675d5d/Specs/Data/Cesium3DTiles/GaussianSplats/tower";
    private const int GoogleScene = 6;
    private const string GoogleResource = "WinUIEx.Maps.MapSample.GoogleMapTiles";
    private const string GoogleAccount = "ApiKey";
    private readonly Ogc3DTilesLayer _layer = new();
    private bool _googleKeyHasText;

    public Ogc3DTilesPage()
    {
        InitializeComponent();
        Map.MapServiceToken = MapServiceTokenStore.Current;
        ScenePicker.SelectedIndex = 1;
        GoogleKey.PasswordChanged += GoogleKey_PasswordChanged;
        Map.Layers.Add(_layer);
    }

    private void ScenePicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Detach the old host before changing request credentials.
        _layer.Source = null;
        _layer.HttpRequestTransform = null;
        _layer.Attribution = string.Empty;
        _layer.AttributionLink = null;

        bool google = ScenePicker.SelectedIndex == GoogleScene;
        bool offline = ScenePicker.SelectedIndex is >= 3 and <= 5;
        Map.MapStyle = google || string.IsNullOrWhiteSpace(Map.MapServiceToken) ? MapStyle.Blank : MapStyle.Satellite;
        BasemapNotice.IsOpen = !google && Map.MapStyle == MapStyle.Blank;
        GooglePrompt.Visibility = google ? Visibility.Visible : Visibility.Collapsed;
        SetGoogleKey(string.Empty);
        GoogleFooter.Visibility = Visibility.Collapsed;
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
            case GoogleScene:
                Map.Center = new Geopoint(new BasicGeoposition { Latitude = 47.608, Longitude = -122.335 });
                Map.ZoomLevel = 17;
                SetGoogleError(null);
                try
                {
                    SetGoogleKey(new PasswordVault().Retrieve(GoogleResource, GoogleAccount).Password);
                }
                catch (Exception ex) when (ex.HResult == unchecked((int)0x80070490)) { } // No saved key.
                catch (Exception)
                {
                    SetGoogleError("Could not read the saved key. Enter it again.");
                }
                break;
            default:
                return;
        }

        Map.Pitch = 55;
        Map.Heading = 20;
        if (google)
        {
            string key = GoogleKey.Password.Trim();
            if (key.Length > 0)
                ApplyGoogleKey(key);
        }
        else if (download != null)
        {
            if (download.ItemLink != null)
                _layer.AttributionLink = download.ItemLink;
            SelectDownload(download);
        }
        else
            _layer.Source = source;
    }

    private void SetGoogleError(string? error)
    {
        GoogleMessage.Text = error ?? string.Empty;
        GoogleMessage.Visibility = string.IsNullOrEmpty(error) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SetGoogleKey(string key)
    {
        // Set the baseline before PasswordChanged so only a user clear removes the credential.
        _googleKeyHasText = key.Length > 0;
        GoogleKey.Password = key;
    }

    private void GoogleKey_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (ScenePicker.SelectedIndex != GoogleScene)
            return;

        bool hasText = GoogleKey.Password.Length > 0;
        bool cleared = _googleKeyHasText && !hasText;
        _googleKeyHasText = hasText;
        SetGoogleError(null);
        if (!cleared)
            return;

        _layer.Source = null;
        _layer.HttpRequestTransform = null;
        GoogleFooter.Visibility = Visibility.Collapsed;
        try
        {
            var vault = new PasswordVault();
            vault.Remove(vault.Retrieve(GoogleResource, GoogleAccount));
        }
        catch (Exception ex) when (ex.HResult == unchecked((int)0x80070490)) { } // Already absent.
        catch (Exception)
        {
            SetGoogleError("Could not remove the saved key. Try again.");
        }
    }

    private void LoadGoogle_Click(object sender, RoutedEventArgs e)
    {
        if (ScenePicker.SelectedIndex != GoogleScene)
            return;

        string key = GoogleKey.Password.Trim();
        if (key.Length == 0)
        {
            SetGoogleError("Enter a Google Maps API key.");
            return;
        }

        try
        {
            new PasswordVault().Add(new PasswordCredential(GoogleResource, GoogleAccount, key));
            SetGoogleError(null);
        }
        catch (Exception)
        {
            SetGoogleError("Could not save the key. Re-enter it next time.");
        }

        ApplyGoogleKey(key);
    }

    private void ApplyGoogleKey(string key)
    {
        _layer.Source = null;
        GoogleFooter.Visibility = Visibility.Visible;
        string parameter = "key=" + Uri.EscapeDataString(key);
        _layer.HttpRequestTransform = request =>
        {
            var uri = new UriBuilder(request.RequestUri);
            uri.Query = uri.Query.Length == 0 ? parameter : uri.Query + "&" + parameter;
            request.RequestUri = uri.Uri;
        };
        _layer.Source = new Uri("https://tile.googleapis.com/v1/3dtiles/root.json");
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
