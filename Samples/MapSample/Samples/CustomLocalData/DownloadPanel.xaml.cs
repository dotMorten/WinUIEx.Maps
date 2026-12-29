using Microsoft.Data.Sqlite;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MapSample.Samples.CustomLocalData;

public sealed partial class DownloadPanel : UserControl
{
    private CancellationTokenSource? _operation;
    private bool _canDownload;
    private bool _canDelete;

    public DownloadPanel()
    {
        InitializeComponent();
        Unloaded += (_, _) => _operation?.Cancel();
    }

    internal Func<CancellationToken, Task>? Download { get; set; }
    internal Func<Task>? Delete { get; set; }
    internal string Dataset { get; set; } = "";
    internal bool IsBusy => _operation is not null;
    internal string Message { set => Status.Text = value; }

    internal void Configure(string dataset, string hint, Func<bool> saved,
        Func<CancellationToken, Task> open, Func<Task> delete)
    {
        Dataset = dataset;
        Message = hint;
        bool opened = false;
        SetActions(true, false);
        Download = async token =>
        {
            Message = $"Opening {dataset}...";
            try
            {
                await open(token);
                opened = true;
                Message = $"Using saved {dataset}. Tap a feature to inspect its attributes.";
            }
            finally
            {
                SetActions(!opened, opened || saved());
            }
        };
        Delete = async () =>
        {
            opened = false;
            try
            {
                await delete();
                Message = hint;
            }
            finally
            {
                SetActions(true, saved());
            }
        };
        Loaded += async (_, _) =>
        {
            if (!opened && saved())
                await RunAsync(Download);
        };
    }

    internal void SetActions(bool canDownload, bool canDelete)
    {
        _canDownload = canDownload;
        _canDelete = canDelete;
        if (!IsBusy)
        {
            DownloadButton.Content = "Download";
            DownloadButton.Visibility = canDownload ? Visibility.Visible : Visibility.Collapsed;
            DeleteButton.Visibility = canDelete ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    internal IProgress<string> Progress(CancellationToken token) =>
        new Progress<string>(message => { if (_operation?.Token == token) Message = message; });

    internal (IProgress<double> Download, IProgress<double> Unzip) ShowProgress(CancellationToken token)
    {
        ProgressPanel.Visibility = Visibility.Visible;
        DownloadBar.IsIndeterminate = true;
        DownloadBar.Value = UnzipBar.Value = 0;
        return (new Progress<double>(value =>
        {
            if (_operation?.Token != token) return;
            DownloadBar.IsIndeterminate = false;
            DownloadBar.Value = value;
        }), new Progress<double>(value =>
        {
            if (_operation?.Token == token) UnzipBar.Value = value;
        }));
    }

    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        if (_operation is not null)
            _operation.Cancel();
        else if (Download is not null)
            await RunAsync(Download);
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || Delete is null)
            return;
        await RunAsync(async token =>
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "Delete download?",
                Content = $"Remove {Dataset} from this device? You can download it again later.",
                PrimaryButtonText = "Delete",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || token.IsCancellationRequested)
                return;
            Message = "Deleting download...";
            await Delete();
        }, deleting: true);
    }

    internal async Task RunAsync(Func<CancellationToken, Task> action, bool deleting = false)
    {
        if (IsBusy)
            return;
        using var operation = new CancellationTokenSource();
        _operation = operation;
        DownloadButton.Content = "Cancel";
        DownloadButton.Visibility = deleting ? Visibility.Collapsed : Visibility.Visible;
        DeleteButton.Visibility = Visibility.Collapsed;
        Busy.Visibility = Visibility.Visible;
        Busy.IsActive = true;
        try
        {
            await action(operation.Token);
        }
        catch (OperationCanceledException)
        {
            Message = operation.IsCancellationRequested ? "Loading canceled." : "Request timed out. Try again.";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or HttpRequestException or SqliteException or JsonException)
        {
            Message = deleting ? $"Could not delete download: {ex.Message}" : $"Could not load data: {ex.Message}";
        }
        finally
        {
            _operation = null;
            Busy.IsActive = false;
            Busy.Visibility = ProgressPanel.Visibility = Visibility.Collapsed;
            SetActions(_canDownload, _canDelete);
        }
    }
}
