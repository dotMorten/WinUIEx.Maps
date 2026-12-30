using System;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using WinUIEx.Maps.Extras;

namespace MapSample.Providers;

internal static partial class NewYorkData
{
    private const string GeoPackageUrl = "https://data.bbbike.org/osm/geopackage/region/north-america/us/new-york/new-york.osm.geopackage.zip";
    private const string MBTilesUrl = "https://data.bbbike.org/osm/mbtiles/region/north-america/us/new-york/new-york.osm.mbtiles-shortbread.zip";
    private static readonly HttpClient Client = new();
    private static readonly SemaphoreSlim CacheLock = new(1);

    internal static Task DeleteAsync(string path) => SavedDownload.DeleteAsync(CacheLock, [path + ".zip", path]);

    internal static async Task EnsureFileAsync(string path, IProgress<double> download,
        IProgress<double> unzip, IProgress<string> status, CancellationToken token)
    {
        await CacheLock.WaitAsync(token);
        try
        {
            if (File.Exists(path))
                return;
            bool mbTiles = path.EndsWith(".mbtiles", StringComparison.OrdinalIgnoreCase);
            string zip = path + ".zip";
            if (!File.Exists(zip))
            {
                status.Report("Downloading from BBBike...");
                using var response = await Client.GetAsync(mbTiles ? MBTilesUrl : GeoPackageUrl,
                    HttpCompletionOption.ResponseHeadersRead, token);
                response.EnsureSuccessStatusCode();
                using var input = await response.Content.ReadAsStreamAsync(token);
                await SaveAsync(input, zip, response.Content.Headers.ContentLength, 3L << 30, download, token);
            }
            download.Report(100);
            status.Report("Extracting New York...");
            try
            {
                using var archive = ZipFile.OpenRead(zip);
                var entry = archive.GetEntry(mbTiles ? "new-york-mbtiles-shortbread/new-york.mbtiles" : "new-york-geopackage/new-york.gpkg")
                    ?? throw new InvalidDataException("The expected New York database is missing from the archive.");
                using var input = entry.Open();
                await SaveAsync(input, path, entry.Length, 8L << 30, unzip, token);
            }
            catch (InvalidDataException)
            {
                File.Delete(zip);
                throw;
            }
            File.Delete(zip);
        }
        finally
        {
            CacheLock.Release();
        }
    }

    internal static GeoPackageSource OpenGeoPackage(string path, IProgress<string> status, CancellationToken token)
    {
        var catalog = GeoPackageSource.Open(path, token: token);
        if (!catalog.HasIndex)
            catalog.BuildIndex(status, token);
        // Route relations repeat entire networks in every intersecting tile. Draw their
        // individual ways instead, and omit the unstyled nodes and relation collections.
        return catalog.SelectTables([
            new("multipolygons", Attributes: ["landuse", "natural", "leisure", "amenity", "building", "aeroway", "boundary"])
            {
                MinimumSize = 0.5,
                ComputedAttributes = [new("height", "other_tags", ExtractBuildingHeight)],
            },
            new("lines", Attributes: ["highway", "waterway", "railway", "name"]) { MinimumSize = 0.5 },
        ], token: token);
    }

    // Publish only complete files. A canceled extraction can reuse the finished ZIP.
    private static async Task SaveAsync(Stream input, string path, long? length, long limit,
        IProgress<double> progress, CancellationToken token)
    {
        if (length > limit)
            throw new InvalidDataException("The New York download or package exceeds the sample size limit.");
        string temporary = path + ".partial";
        try
        {
            using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None,
                4096, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                byte[] buffer = new byte[128 * 1024];
                long total = 0;
                int last = -1;
                int read;
                while ((read = await input.ReadAsync(buffer, token)) != 0)
                {
                    total += read;
                    if (total > limit)
                        throw new InvalidDataException("The New York download or package exceeds the sample size limit.");
                    await output.WriteAsync(buffer.AsMemory(0, read), token);
                    if (length is > 0)
                    {
                        int percent = (int)(total * 100 / length.Value);
                        if (percent != last)
                            progress.Report(last = percent);
                    }
                }
                if (total == 0 || (length.HasValue && total != length))
                    throw new InvalidDataException("Incomplete New York download or extraction.");
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, path);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
