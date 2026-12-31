using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using WinUIEx.Maps.Extras;
using static WinUIEx.Maps.Extras.VectorStyleBuilder;

namespace MapSample.Providers;

internal static class UsgsBathymetry
{
    private const string Name = "bathy_500m";
    private const string Url = "https://pubs.usgs.gov/of/2005/1066/data/bathymetry/bathy_500m/bathy_500m.zip";
    private const string ArchiveHash = "075B5424EB1852ABBCD4DC9C318FFCCF6B274B4EEDD1E18DDB3C53D896E50376";
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        MaxResponseContentBufferSize = 4 * 1024 * 1024,
    };
    private static readonly SemaphoreSlim CacheLock = new(1);
    private static readonly string[] Suffixes = [".shp", ".shx", ".sbn", ".sbx", ".dbf", ".prj", "_metadata.txt"];

    internal static bool IsSaved(string cache) => Directory.Exists(Path.Combine(cache, Name));

    internal static Task DeleteAsync(string cache)
    {
        string folder = Path.Combine(cache, Name);
        return SavedDownload.DeleteAsync(CacheLock, Suffixes.Select(s => Path.Combine(folder, Name + s)).ToArray(), folder);
    }

    internal static readonly string Style = new VectorStyleBuilder()
        .Line("minor", Name, "#6ab2cd", Zoom((5, 0.6), (9, 1.3)), minZoom: 6,
            filter: In("CONTOUR", "-500", "-1500", "-2500", "-3500", "-4500", "-5500", "-6500", "-7500", "-8500"))
        .Line("major", Name, "#15769b", Zoom((5, 0.9), (9, 2)),
            filter: In("CONTOUR", "-1000", "-2000", "-3000", "-4000", "-5000", "-6000", "-7000", "-8000"))
        .Line("coast", Name, "#195744", Zoom((5, 1.5), (9, 3)), filter: In("CONTOUR", "0"))
        .LineLabel("depth", Name, Concat(Get("CONTOUR"), " m"), "#124467", "#f8fdff", 1.3, 12, 340, 7,
            NotIn("CONTOUR", "0"))
        .Build();

    internal static async Task<ShapefileSource> OpenAsync(string cache, CancellationToken token)
    {
        string folder = Path.Combine(cache, Name);
        await CacheLock.WaitAsync(token);
        try
        {
            if (!Directory.Exists(folder))
                await DownloadAsync(folder, token);
            return new ShapefileSource(Path.Combine(folder, Name + ".shp"), "CONTOUR", token);
        }
        finally
        {
            CacheLock.Release();
        }
    }

    private static async Task DownloadAsync(string folder, CancellationToken token)
    {
        byte[] bytes = await Client.GetByteArrayAsync(Url, token);
        if (Convert.ToHexString(SHA256.HashData(bytes)) != ArchiveHash)
            throw new InvalidDataException("The USGS bathymetry archive has changed.");
        using var archive = new ZipArchive(new MemoryStream(bytes));
        string staging = folder + "." + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(staging);
        try
        {
            foreach (string suffix in Suffixes)
            {
                string file = Name + suffix;
                var entry = archive.GetEntry(file) ?? throw new InvalidDataException($"Missing {file}.");
                using var input = entry.Open();
                await using var output = File.Create(Path.Combine(staging, file));
                await input.CopyToAsync(output, token);
            }
            token.ThrowIfCancellationRequested();
            Directory.Move(staging, folder);
        }
        finally
        {
            if (Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
        }
    }
}
