using MapSample.Providers;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Web.Http;
using Windows.Web.Http.Filters;

namespace MapSample.Samples.Maps;

/// <summary>Downloads original 3D Tiles files to the sample's local cache without repackaging them.</summary>
internal sealed class SavedTileset
{
    private static readonly SemaphoreSlim CacheLock = new(1);
    private static readonly HttpClient Client = new(new HttpBaseProtocolFilter
    {
        AutomaticDecompression = true,
        CookieUsageBehavior = HttpCookieUsageBehavior.NoCookies,
    });
    private readonly record struct Resource(Uri Source, string File, int Size);
    private readonly Resource[] _resources;

    private SavedTileset(string name, string path, Uri? itemLink, params Resource[] resources)
    {
        Name = name;
        LocalPath = path;
        ItemLink = itemLink;
        _resources = resources;
    }

    internal static SavedTileset Archive(string cache, string name, string id, int size)
    {
        string path = Path.Combine(cache, id + ".3tz");
        return new(name, path, new Uri($"https://www.arcgis.com/home/item.html?id={id}"),
            new Resource(new Uri($"https://www.arcgis.com/sharing/rest/content/items/{id}/data"), path, size));
    }

    internal static SavedTileset Tower(string cache, Uri source)
    {
        string path = Path.Combine(cache, "CesiumJS-Tower");
        return new("CesiumJS Tower", path, null,
            new Resource(new Uri(source, "0/0.glb"), Path.Combine(path, "0", "0.glb"), 7_499_156),
            new Resource(source, Path.Combine(path, "tileset.json"), 1_322));
    }

    internal string Name { get; }
    internal string LocalPath { get; }
    internal Uri? ItemLink { get; }
    internal string Hint => $"Download {Name} ({_resources.Sum(r => r.Size) / 1e6:F1} MB) for offline use.";
    internal bool IsSaved => _resources.All(r => new FileInfo(r.File) is { Exists: true } file && file.Length == r.Size);

    internal Task DeleteAsync() => SavedDownload.DeleteAsync(CacheLock, _resources.Select(r => r.File).ToArray(),
        ItemLink is null ? Path.Combine(LocalPath, "0") : null);

    internal async Task DownloadAsync(IProgress<string> progress, CancellationToken token)
    {
        await CacheLock.WaitAsync(token);
        try
        {
            if (IsSaved)
                return;
            foreach (var resource in _resources)
            {
                string temp = resource.File + ".partial";
                Directory.CreateDirectory(Path.GetDirectoryName(resource.File)!);
                try
                {
                    await SaveAsync(resource, temp, progress, token);
                    token.ThrowIfCancellationRequested();
                    File.Move(temp, resource.File, overwrite: true);
                }
                finally { File.Delete(temp); }
            }
        }
        finally { CacheLock.Release(); }
    }

    private async Task SaveAsync(Resource resource, string temp, IProgress<string> progress, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        using var stream = await Client.GetInputStreamAsync(resource.Source).AsTask(deadline.Token);
        using var input = stream.AsStreamForRead();
        using var output = File.Create(temp);
        byte[] buffer = new byte[65536];
        int count;
        int percent = -1;
        while ((count = await input.ReadAsync(buffer, deadline.Token)) > 0)
        {
            if (output.Length + count > resource.Size)
                throw new InvalidDataException("The published dataset size has changed.");
            await output.WriteAsync(buffer.AsMemory(0, count), deadline.Token);
            int current = (int)(100 * output.Length / resource.Size);
            if (current != percent)
                progress.Report($"Downloading {Name}: {current}%");
            percent = current;
        }
        if (output.Length != resource.Size)
            throw new InvalidDataException("Incomplete or changed dataset.");
        if (ItemLink != null)
        {
            output.Position = 0;
            using var archive = new ZipArchive(output, ZipArchiveMode.Read);
            if (archive.GetEntry("tileset.json") is null)
                throw new InvalidDataException("Missing tileset.json.");
        }
    }
}
