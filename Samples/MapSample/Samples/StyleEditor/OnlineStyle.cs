using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;
using WinUIEx.Maps;

namespace MapSample.Samples.StyleEditor;

internal sealed class OnlineStyle(TileLayer layer)
{
    private static readonly HttpClient Client = new() { MaxResponseContentBufferSize = StyleDocument.MaxBytes };
    private readonly string _original = layer.StyleUrl!;
    private string? _file;

    internal async Task<string> ReadAsync(CancellationToken token)
    {
        if (_file is not null)
            return await File.ReadAllTextAsync(_file, token);

        var style = StyleDocument.Parse(await Client.GetStringAsync(_original, token));
        // ArcGIS can serve a style from a directory endpoint rather than a JSON file.
        var uri = new Uri(_original);
        if (!uri.Segments[^1].Contains('.') && !uri.AbsolutePath.EndsWith('/'))
            uri = new UriBuilder(uri) { Path = uri.AbsolutePath + "/" }.Uri;
        foreach (string key in new[] { "sprite", "glyphs" })
        {
            if (style[key]?.GetValue<string>() is not { } value)
                continue;
            var resource = new Uri(uri, value);
            if (resource.Scheme is not ("http" or "https"))
                throw new InvalidDataException($"Unsupported {key} URL.");
            style[key] = resource.AbsoluteUri
                .Replace("%7B", "{", StringComparison.OrdinalIgnoreCase)
                .Replace("%7D", "}", StringComparison.OrdinalIgnoreCase);
        }
        return style.ToJsonString();
    }

    internal async Task ApplyAsync(string json, CancellationToken token)
    {
        string path = Path.Combine(ApplicationData.Current.TemporaryFolder.Path, $"style-{Guid.NewGuid():N}.json");
        string? previous = _file;
        try
        {
            await File.WriteAllTextAsync(path, json, token);
            token.ThrowIfCancellationRequested();
            layer.StyleUrl = new Uri(path).AbsoluteUri;
            _file = path;
        }
        finally
        {
            if (_file != path)
                File.Delete(path);
        }
        if (previous is not null)
            File.Delete(previous);
    }

    internal void Reset()
    {
        if (_file is null)
            return;
        if (layer.StyleUrl == new Uri(_file).AbsoluteUri)
            layer.StyleUrl = _original;
        File.Delete(_file);
        _file = null;
    }
}
