using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Threading;
using System.Threading.Tasks;
using WinUIEx.Maps;
using WinUIEx.Maps.Extras;
using MapControl = WinUIEx.Maps.MapControl;

namespace MapSample.Samples.StyleEditor;

public sealed partial class StyleButton : Button
{
    private StyleWindow? _window;
    private MapControl? _map;
    private Func<CancellationToken, Task<string>>? _read;
    private Func<string, CancellationToken, Task>? _apply;
    private OnlineStyle? _online;
    private Func<IVectorStyleSource[]>? _sources;

    public StyleButton()
    {
        Content = "Edit Map Style";
        AutomationProperties.SetAutomationId(this, "EditMapStyle");
        HorizontalAlignment = HorizontalAlignment.Right;
        IsEnabled = false;
        Click += Open;
        Unloaded += (_, _) =>
        {
            _window?.Close();
            _online?.Reset();
        };
    }

    internal void Bind(MapControl map, Func<string> read, Action<string> apply, Func<IVectorStyleSource[]>? sources = null)
    {
        Clear();
        _map = map;
        _read = _ => Task.FromResult(read());
        _sources = sources;
        _apply = (text, _) =>
        {
            apply(text);
            return Task.CompletedTask;
        };
        IsEnabled = true;
    }

    internal void Bind(MapControl map, TileLayer layer)
    {
        Clear();
        _map = map;
        _online = new OnlineStyle(layer);
        _read = _online.ReadAsync;
        _apply = _online.ApplyAsync;
        IsEnabled = true;
    }

    internal void Clear()
    {
        _window?.Close();
        _map = null;
        _apply = null;
        _online?.Reset();
        _online = null;
        _read = null;
        _sources = null;
        IsEnabled = false;
    }

    private void Open(object sender, RoutedEventArgs e)
    {
        if (_window is null && _map is not null)
        {
            _window = new StyleWindow(_map, _sources, _read!, _apply!);
            _window.Closed += (_, _) => _window = null;
        }
        _window?.Activate();
    }
}
