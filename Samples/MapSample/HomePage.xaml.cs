using MapSample.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Collections.Generic;
using Windows.UI.ViewManagement;

namespace MapSample;

internal sealed record FeaturedSample(string Tag, string Title, string Description)
{
    public string Thumbnail => $"ms-appx:///Assets/Featured/{Tag}.svg";
}

public sealed partial class HomePage : Page
{
    private List<FeaturedSample> FeaturedSamples { get; } =
    [
        new("openstreetmap-vector", "OpenStreetMap 3D", "Explore 3D buildings and edit a custom style for the vector tiles."),
        new("shapefiles", "Shapefiles", "Edit a custom style for ocean depth contours around Puerto Rico."),
        new("basemaps", "Azure basemaps", "Switch map styles and choose the language for place names."),
        new("elements", "Map elements", "Add pins and highlight lines and polygons on hover."),
        new("camera", "Camera binding", "Pan, zoom and tilt the map with two-way sliders."),
        new("stress", "Icon stress test", "Update 2,000 of 100,000 map icons at a time."),
    ];

    public HomePage()
    {
        InitializeComponent();
        UpdateTokenPanel();
    }

    private void Hero_Loaded(object sender, RoutedEventArgs e)
    {
        if (new UISettings().AnimationsEnabled)
            HeroFade.Begin();
    }

    private void Hero_Unloaded(object sender, RoutedEventArgs e) => HeroFade.Stop();

    private void Sample_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && Application.Current is App app)
            app.MainWindow?.SelectSample(tag);
    }

    private void SaveToken_Click(object sender, RoutedEventArgs e)
    {
        MapServiceTokenStore.Save(TokenInput.Password);
        UpdateTokenPanel();
        if (TokenPanel.IsExpanded)
            SaveStatus.Text = "Saved token removed";
    }

    private void UpdateTokenPanel()
    {
        string token = MapServiceTokenStore.Current;
        TokenInput.Password = token;
        TokenPanel.IsExpanded = string.IsNullOrWhiteSpace(token);
        SaveStatus.Text = TokenPanel.IsExpanded ? string.Empty : "Token saved";
    }
}
