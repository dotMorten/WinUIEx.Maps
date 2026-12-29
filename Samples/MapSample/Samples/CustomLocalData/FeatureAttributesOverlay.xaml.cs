using Microsoft.Data.Sqlite;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using MapControl = WinUIEx.Maps.MapControl;

namespace MapSample.Samples.CustomLocalData;

public sealed partial class FeatureAttributesOverlay : UserControl
{
    private CancellationTokenSource? _pending;

    public FeatureAttributesOverlay()
    {
        InitializeComponent();
        Unloaded += (_, _) => Clear();
    }

    internal async void Map_Tapped(object sender, TappedRoutedEventArgs e)
    {
        Clear();
        var map = (MapControl)sender;
        if (map.Layers.Count == 0)
            return;

        using var request = new CancellationTokenSource();
        _pending = request;
        try
        {
            var hit = await map.IdentifyAsync(e.GetPosition(map), 6, request.Token);
            if (hit is not { } result)
                return;
            var feature = await result.GetFeatureAsync(request.Token);
            request.Token.ThrowIfCancellationRequested();
            if (feature is null)
                Show("Feature no longer available.");
            else if (feature.Attributes.Count == 0)
                Show("No attributes available.");
            else
                Show(string.Join(Environment.NewLine, feature.Attributes
                    .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => $"{pair.Key}: {Format(pair.Value)}")));
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            // Superseded by another tap, navigation, or a new data source.
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or SqliteException)
        {
            if (!request.IsCancellationRequested)
                Show($"Could not read attributes: {ex.Message}");
        }
        finally
        {
            if (_pending == request)
                _pending = null;
        }
    }

    private static string Format(object? value) => value switch
    {
        null => "(null)",
        byte[] bytes => $"({bytes.Length:N0} bytes)",
        _ => value.ToString() ?? string.Empty,
    };

    private void Show(string text)
    {
        Details.Text = text;
        Panel.Visibility = Visibility.Visible;
        Results.ChangeView(null, 0, null, true);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Clear();

    internal void Clear()
    {
        _pending?.Cancel();
        Panel.Visibility = Visibility.Collapsed;
        Details.Text = string.Empty;
    }
}
