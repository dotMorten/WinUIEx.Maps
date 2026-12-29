using MapSample.Samples.CustomOnlineData;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Geolocation;
using Windows.Foundation;
using WinUIEx.Maps;

namespace MapSample.Samples.Interaction;

public sealed partial class IdentifyPage : Page
{
    private CancellationTokenSource? _pending;
    private Point? _nextHover;
    private bool _hovering;

    public IdentifyPage()
    {
        InitializeComponent();
        Map.Center = new Geopoint(new BasicGeoposition { Longitude = -122.33, Latitude = 47.61 });
        Map.ZoomLevel = 16;
        Map.Layers.Add(OpenStreetMap3DVectorTilesPage.CreateLayer());
        Unloaded += (_, _) => _pending?.Cancel();
    }

    private async void Map_Tapped(object sender, TappedRoutedEventArgs e) =>
        await IdentifyAsync(e.GetPosition(Map), hover: false);

    private async void Map_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (IdentifyOnMove.IsChecked != true || e.Pointer.PointerDeviceType != PointerDeviceType.Mouse ||
            e.Pointer.IsInContact)
            return;

        var point = e.GetCurrentPoint(Map).Position;
        if (_hovering)
            _nextHover = point;
        else
            await IdentifyAsync(point, hover: true);
    }

    private void Map_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse)
            StopHover();
    }

    private void IdentifyOnMove_Unchecked(object sender, RoutedEventArgs e) => StopHover();

    private void StopHover()
    {
        if (_hovering)
        {
            _hovering = false;
            _nextHover = null;
            _pending?.Cancel();
        }
    }

    private async Task IdentifyAsync(Point point, bool hover)
    {
        _pending?.Cancel();
        using var request = new CancellationTokenSource();
        _pending = request;
        _hovering = hover;
        if (!hover)
        {
            Status.Text = "Identifying...";
            Attributes.Text = string.Empty;
        }
        try
        {
            // Finish the current lookup before sampling the latest position, even on a cold map.
            while (true)
            {
                _nextHover = null;
                await ShowResultsAsync(point, request.Token);
                request.Token.ThrowIfCancellationRequested();
                if (_nextHover is not { } next)
                    break;
                point = next;
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            // Selection changed, hover stopped, or the page unloaded.
        }
        finally
        {
            if (_pending == request)
            {
                _pending = null;
                _hovering = false;
            }
        }
    }

    private async Task ShowResultsAsync(Point point, CancellationToken token)
    {
        IReadOnlyList<MapIdentifyResult> hits;
        if (AllHits.IsChecked == true)
            hits = await Map.IdentifyAllAsync(point, Tolerance.Value, token);
        else
        {
            var hit = await Map.IdentifyAsync(point, Tolerance.Value, token);
            hits = hit is { } result ? new[] { result } : Array.Empty<MapIdentifyResult>();
        }
        token.ThrowIfCancellationRequested();
        string status = hits.Count switch
        {
            0 => "No feature found",
            1 => "1 feature",
            _ => $"{hits.Count} features",
        };
        var text = new StringBuilder();
        foreach (var hit in hits)
        {
            if (text.Length > 0)
                text.AppendLine();
            var feature = await hit.GetFeatureAsync(token);
            if (feature is null)
            {
                text.AppendLine("Feature no longer available.");
                continue;
            }
            var attributes = feature.Attributes;
            text.AppendLine(attributes.TryGetValue("name", out var name) && name is not null ? name.ToString() : "Unnamed feature");
            if (attributes.Count == 0)
                text.AppendLine("No attributes in this tile.");
            foreach (var (key, value) in attributes.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                text.AppendLine($"{key}: {value}");
        }
        token.ThrowIfCancellationRequested();
        Status.Text = status;
        string details = text.ToString();
        if (Attributes.Text != details)
        {
            Attributes.Text = details;
            Results.ChangeView(null, 0, null, true);
        }
    }
}
