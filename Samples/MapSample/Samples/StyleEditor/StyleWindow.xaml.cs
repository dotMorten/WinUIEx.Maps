using Microsoft.UI.Xaml;
using Microsoft.Windows.Storage.Pickers;
using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;
using WinUIEx.Maps;
using WinUIEx.Maps.Extras;

namespace MapSample.Samples.StyleEditor;

public sealed partial class StyleWindow : Window
{
    private readonly MapControl _map;
    private readonly Func<IVectorStyleSource[]>? _sources;
    private readonly Func<string, CancellationToken, Task> _apply;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly StyleAgent _agent = new();
    private CancellationTokenSource? _turn;
    private StyleDocument _document = null!;
    private string _applied = "";
    private string? _undo;

    internal StyleWindow(MapControl map, Func<IVectorStyleSource[]>? sources,
        Func<CancellationToken, Task<string>> read, Func<string, CancellationToken, Task> apply)
    {
        InitializeComponent();
        _map = map;
        _sources = sources;
        _apply = apply;
        var manager = WinUIEx.WindowManager.Get(this);
        manager.MinWidth = 660;
        manager.MinHeight = 480;
        manager.Width = 960;
        manager.Height = 760;
        Closed += async (_, _) =>
        {
            _lifetime.Cancel();
            await _agent.DisposeAsync();
        };
        Root.Loaded += async (_, _) =>
        {
            try
            {
                _applied = await read(_lifetime.Token);
                _document = new StyleDocument(_applied);
                _lifetime.Token.ThrowIfCancellationRequested();
                _document.AddFields(_sources?.Invoke() ?? []);
                LoadDesigner(_document.Original.DeepClone().AsObject());
                StyleStatus.Text = "Edit a layer, then choose Apply to update the map.";
                Commands.IsEnabled = true;
            }
            catch (Exception ex) when (IsStyleError(ex) || ex is System.Net.Http.HttpRequestException or OperationCanceledException)
            {
                StyleStatus.Text = $"Could not open the style: {ex.Message}";
                AgentStatus.Text = "Copilot needs an open style.";
                return;
            }
            try
            {
                await _agent.ConnectAsync(_lifetime.Token);
                Prompt.IsEnabled = Ask.IsEnabled = true;
                AgentStatus.Text = "Copilot connected";
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                AgentStatus.Text = $"Copilot unavailable ({ex.GetType().Name}). Install and sign in to Copilot CLI, then reopen the editor.";
            }
        };
    }

    private static bool IsStyleError(Exception ex) => ex is InvalidDataException or JsonException or
        InvalidOperationException or ArgumentException or FormatException or OverflowException or IOException or
        UnauthorizedAccessException or System.Runtime.InteropServices.COMException;

    private async Task ApplyAsync(JsonObject draft, CancellationToken token)
    {
        _document.Validate(draft);
        string json = draft.ToJsonString();
        await _apply(json, token);
        _applied = json;
        StyleStatus.Text = "Style applied.";
    }

    private async void Apply_Click(object sender, RoutedEventArgs e) => await ApplyManualAsync(false);

    private async void Undo_Click(object sender, RoutedEventArgs e) => await ApplyManualAsync(true);

    private async Task ApplyManualAsync(bool undo)
    {
        Commands.IsEnabled = false;
        Ask.IsEnabled = false;
        try
        {
            string previous = _applied;
            var draft = undo ? StyleDocument.Parse(_undo!) : _draft;
            await ApplyAsync(draft, _lifetime.Token);
            if (undo)
                LoadDesigner(draft);
            _undo = undo ? null : previous;
            Undo.IsEnabled = !undo;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (IsStyleError(ex)) { StyleStatus.Text = ex.Message; }
        finally
        {
            Commands.IsEnabled = true;
            Ask.IsEnabled = Prompt.IsEnabled;
        }
    }

    private async void Load_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker(AppWindow.Id);
            picker.FileTypeFilter.Add(".json");
            if (await picker.PickSingleFileAsync() is not { } file)
                return;
            if (new FileInfo(file.Path).Length > StyleDocument.MaxBytes)
                throw new InvalidDataException("Styles are limited to 4 MiB.");
            var draft = StyleDocument.Parse(await File.ReadAllTextAsync(file.Path));
            _document.Validate(draft);
            LoadDesigner(draft);
            StyleStatus.Text = "Loaded JSON. Choose Apply to update the map.";
        }
        catch (Exception ex) when (IsStyleError(ex)) { StyleStatus.Text = ex.Message; }
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _document.Validate(_draft);
            var picker = new FileSavePicker(AppWindow.Id) { SuggestedFileName = "style" };
            picker.FileTypeChoices.Add("JSON style", new[] { ".json" });
            if (await picker.PickSaveFileAsync() is not { } file)
                return;
            if (!Path.GetExtension(file.Path).Equals(".json", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Choose a .json file.");
            await File.WriteAllTextAsync(file.Path, _draft.ToString());
            StyleStatus.Text = "Saved JSON.";
        }
        catch (Exception ex) when (IsStyleError(ex)) { StyleStatus.Text = ex.Message; }
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var data = new DataPackage();
            data.SetText(_draft.ToString());
            Clipboard.SetContent(data);
            Clipboard.Flush();
            StyleStatus.Text = "Copied style JSON.";
        }
        catch (Exception ex) when (IsStyleError(ex)) { StyleStatus.Text = ex.Message; }
    }
}
