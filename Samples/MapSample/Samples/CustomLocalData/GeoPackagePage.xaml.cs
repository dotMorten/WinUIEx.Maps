using Microsoft.UI.Xaml.Controls;

namespace MapSample.Samples.CustomLocalData;

public sealed partial class GeoPackagePage : Page
{
    private NewYorkView? _newYork;
    private UsgsTopoPage? _usgs;

    public GeoPackagePage()
    {
        InitializeComponent();
        Dataset.SelectedIndex = 0;
    }

    private void Dataset_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Dataset.SelectedIndex == 0)
            Viewer.Content = _newYork ??= new NewYorkView(mbTiles: false);
        else if (Dataset.SelectedIndex == 1)
            Viewer.Content = _usgs ??= new UsgsTopoPage();
    }
}
