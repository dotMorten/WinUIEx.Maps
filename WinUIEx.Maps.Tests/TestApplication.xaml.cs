global using Microsoft.VisualStudio.TestTools.UnitTesting.AppContainer;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;
using WinUIEx.Maps.Tests.UITestHelpers;

namespace WinUIEx.Maps.Tests;

public sealed partial class TestApplication : Application
{
    public TestApplication() => InitializeComponent();

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        // Native MSTest discovery checks for the test DLL relative to the working directory.
        Environment.CurrentDirectory = AppContext.BaseDirectory;
        UnhandledException += (_, e) => Console.Error.WriteLine($"{e.Message}: {e.Exception}");
        var titleBar = new TitleBar
        {
            Title = "UI Tests",
        };
        var contentHost = new ContentControl
        {
            Width = 640,
            Height = 480,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
        };
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition
        {
            Height = GridLength.Auto,
        });
        root.RowDefinitions.Add(new RowDefinition());
        root.Children.Add(titleBar);
        Grid.SetRow(contentHost, 1);
        root.Children.Add(contentHost);
        var window = new Window
        {
            Title = "UI Tests",
            Content = root,
        };
        window.ExtendsContentIntoTitleBar = true;
        window.SetTitleBar(titleBar);

        MapControlTestHost.Initialize(window, titleBar, contentHost);
        UITestMethodAttribute.DispatcherQueue = window.DispatcherQueue;
        window.Activate();
        double scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(window)) / 96d;
        window.AppWindow.Resize(new SizeInt32((int)(800 * scale), (int)(600 * scale)));
        window.AppWindow.Move(new PointInt32(40, 40));
        if (window.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
        {
            presenter.IsAlwaysOnTop = true;
        }
        try
        {
            Environment.ExitCode = await MicrosoftTestingPlatformApplication.RunAsync(
                Environment.GetCommandLineArgs()[1..]);
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            Environment.ExitCode = 1;
        }
        finally
        {
            window.Close();
            Exit();
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);
}
