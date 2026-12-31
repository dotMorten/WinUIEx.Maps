using Microsoft.UI.Xaml.Controls;

namespace MapSample.Samples.CustomLocalData;

public sealed partial class MBTilesPage : Page
{
    public MBTilesPage()
    {
        InitializeComponent();
        Viewer.Content = new NewYorkView(mbTiles: true);
    }
}
