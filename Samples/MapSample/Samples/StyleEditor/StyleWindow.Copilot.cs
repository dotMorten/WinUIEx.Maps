using Microsoft.Copilot;
using Microsoft.UI.Xaml;
using System;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MapSample.Samples.StyleEditor;

public sealed partial class StyleWindow
{
    private async void Ask_Click(object sender, RoutedEventArgs e)
    {
        if (_turn is not null)
        {
            _turn.Cancel();
            return;
        }
        if (string.IsNullOrWhiteSpace(Prompt.Text))
            return;
        using var turn = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _turn = turn;
        string previous = _applied;
        Commands.IsEnabled = Prompt.IsEnabled = false;
        Ask.Content = "Cancel";
        AgentStatus.Text = "Waiting for Copilot...";
        try
        {
            var sources = _sources?.Invoke() ?? [];
            _document.AddFields(sources);
            var values = sources.Length == 0 ? null : new UniqueValuesTool(_document, sources, turn.Token);
            AgentStatus.Text = await _agent.RunAsync(Prompt.Text, _draft["layers"]!.ToJsonString(),
                _document.Schema(), values, InvokeMapAsync, turn.Token);
        }
        catch (OperationCanceledException) { AgentStatus.Text = "Copilot canceled."; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AgentStatus.Text = $"Copilot request failed ({ex.GetType().Name}). Check the CLI connection and try again.";
        }
        finally
        {
            turn.Cancel();
            _turn = null;
            if (previous != _applied)
            {
                _undo = previous;
                Undo.IsEnabled = true;
            }
            Commands.IsEnabled = Prompt.IsEnabled = true;
            Ask.Content = "Send";
        }
    }

    private Task<ToolResultObject> InvokeMapAsync(string action, string? changes, CancellationToken token)
    {
        var result = new TaskCompletionSource<ToolResultObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                if (action is "validate" or "apply")
                {
                    var draft = StyleDocument.Patch(_draft, changes);
                    if (action == "validate")
                    {
                        _document.Validate(draft);
                        result.SetResult(new() { ResultType = "success", TextResultForLlm = "Valid. Not applied." });
                        return;
                    }
                    await ApplyAsync(draft, token);
                    LoadDesigner(draft);
                }
                else if (action != "capture")
                    throw new InvalidDataException("Unknown map action.");
                AgentStatus.Text = "Capturing the rendered map for Copilot...";
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(25));
                // Let scene publication run before waiting for tile uploads and D3D readback.
                await Task.Delay(250, timeout.Token);
                using var frame = await _map.CaptureMapAsync(timeout.Token);
                using var stream = new InMemoryRandomAccessStream();
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
                encoder.SetSoftwareBitmap(frame);
                double scale = Math.Min(1, 1280d / Math.Max(frame.PixelWidth, frame.PixelHeight));
                encoder.BitmapTransform.ScaledWidth = (uint)Math.Max(1, Math.Round(frame.PixelWidth * scale));
                encoder.BitmapTransform.ScaledHeight = (uint)Math.Max(1, Math.Round(frame.PixelHeight * scale));
                await encoder.FlushAsync();
                using var reader = new DataReader(stream.GetInputStreamAt(0));
                byte[] png = new byte[checked((int)stream.Size)];
                await reader.LoadAsync((uint)png.Length);
                reader.ReadBytes(png);
                token.ThrowIfCancellationRequested();
                AgentStatus.Text = "Copilot is reviewing the map...";
                result.SetResult(new()
                {
                    ResultType = "success",
                    TextResultForLlm = action == "apply" ? "Validated and applied. Inspect the updated map." : "Current map.",
                    BinaryResultsForLlm = [new ToolBinaryResult
                    {
                        Type = ToolBinaryResultType.Image, MimeType = "image/png", Data = Convert.ToBase64String(png),
                    }],
                });
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { result.TrySetCanceled(token); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                result.SetResult(new() { ResultType = "failure", TextResultForLlm =
                    IsStyleError(ex) ? ex.Message : $"Map operation failed: {ex.GetType().Name}." });
            }
        }))
            result.SetCanceled();
        return result.Task.WaitAsync(token);
    }
}
