using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WinUIEx.Maps;
using WinUIEx.Maps.Extras;
using static WinUIEx.Maps.Extras.VectorStyleBuilder;

namespace MapSample.Providers;

internal sealed record UsgsProduct(string Path, string Name, Uri? Uri, TileLayerBounds Bounds);

internal sealed record UsgsTopo(double West, double South, double East, double North)
{
    internal const int MaximumPackages = 64;
    private const long CacheLimit = 8L << 30;
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false });
    private static readonly SemaphoreSlim CacheLock = new(1);

    internal static Task DeleteAsync(ImmutableArray<UsgsProduct> products) =>
        SavedDownload.DeleteAsync(CacheLock, products.Select(p => p.Path).ToArray());

    private static readonly ImmutableArray<GeoPackageTable> Layers =
    [
        new("Elev_Contour", MinZoom: 12, FilterBelowZoom: 15, "FCode", [10102, 10105],
            ["FCode", "ContourElevation", "ContourUnits"]),
        new("NHDFlowline", Attributes: ["GNIS_Name"]),
        new("Trans_RoadSegment", MinZoom: 10, FilterBelowZoom: 12, "tnmfrc", [1, 2, 3], ["tnmfrc", "name"]),
        new("Trans_TrailSegment", MinZoom: 13, Attributes: ["name"]),
    ];

    internal static readonly string Style = new VectorStyleBuilder()
        .Line("intermediate-contours", "Elev_Contour", "#b18054", 0.8, minZoom: 15,
            filter: NotIn("FCode", "10102", "10105"), dash: [8, 4])
        .Line("index-contours", "Elev_Contour", "#935329", 1.5, minZoom: 12,
            filter: In("FCode", "10102", "10105"))
        .Line("streams", "NHDFlowline", "#0072c2",
            width: Zoom((10, 2), (15, Match("GNIS_Name", 3.5, ("", 2.5))), (18, 5)), roundJoin: true)
        .Line("trails", "Trans_TrailSegment", "#0d7744", 2, minZoom: 13)
        .Line("road-casing", "Trans_RoadSegment", "#675c50",
            width: Zoom((10, 2), (15, Match("tnmfrc", 5, ("1", 9), ("2", 8), ("3", 7))), (18, 14)),
            roundJoin: true, roundCap: true)
        .Line("roads", "Trans_RoadSegment",
            color: Match("tnmfrc", "#fffcf4", ("1", "#ffc66b"), ("2", "#ffdf9c")),
            width: Zoom((10, 1), (15, Match("tnmfrc", 3, ("1", 7), ("2", 6), ("3", 5))), (18, 12)),
            roundJoin: true, roundCap: true)
        .LineLabel("road-names", "Trans_RoadSegment", Get("name"), "#382f27", "#fffdf7",
            haloWidth: 1.2, size: 12, spacing: 320, minZoom: 13, filter: HasText("name"))
        .LineLabel("water-names", "NHDFlowline", Get("GNIS_Name"), "#005693", "#f2fbff",
            haloWidth: 1.5, size: 12, spacing: 380, minZoom: 12, filter: HasText("GNIS_Name"))
        .LineLabel("trail-names", "Trans_TrailSegment", Get("name"), "#075632", "#f6fff5",
            haloWidth: 1.3, size: 11, spacing: 350, minZoom: 14, filter: HasText("name"))
        .LineLabel("contour-elevations", "Elev_Contour",
            text: Concat(Get("ContourElevation"), Match("ContourUnits", "", ("1", " ft"))),
            color: "#80441d", halo: "#fffaf1", haloWidth: 1.2, size: 10, spacing: 480, minZoom: 14,
            filter: All(In("FCode", "10102", "10105"), HasText("ContourElevation")))
        .Build();

    internal bool FitsGrid => (Math.Ceiling(East * 8) - Math.Floor(West * 8)) *
        (Math.Ceiling(North * 8) - Math.Floor(South * 8)) <= MaximumPackages;

    internal bool Intersects(TileLayerBounds bounds) =>
        West < bounds.East && East > bounds.West && South < bounds.North && North > bounds.South;

    internal bool IsCoveredBy(ImmutableArray<UsgsProduct> products)
    {
        // A USGS 7.5-minute quadrangle spans one eighth of a degree.
        for (double x = Math.Floor(West * 8); x < East * 8; x++)
        for (double y = Math.Floor(South * 8); y < North * 8; y++)
        {
            double longitude = (x + 0.5) / 8, latitude = (y + 0.5) / 8;
            if (!products.Any(p => p.Bounds.West <= longitude && p.Bounds.East >= longitude &&
                p.Bounds.South <= latitude && p.Bounds.North >= latitude))
                return false;
        }
        return true;
    }

    private static string Title(string name) =>
        name.Replace("VECTOR_", "").Replace("_7_5_Min_GPKG", "").Replace('_', ' ');

    internal static async Task<ImmutableArray<UsgsProduct>> ReadCacheAsync(string folder, CancellationToken token)
    {
        await CacheLock.WaitAsync(token);
        try
        {
            if (!Directory.Exists(folder))
                return [];

            var products = ImmutableArray.CreateBuilder<UsgsProduct>();
            foreach (string path in Directory.EnumerateFiles(folder, "*.gpkg"))
            {
                token.ThrowIfCancellationRequested();
                // Administrative layers can span an entire state. Only use the displayed tables.
                using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false,
                }.ToString());
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = """
                    SELECT min(min_x), min(min_y), max(max_x), max(max_y)
                    FROM gpkg_contents
                    WHERE data_type = 'features' AND srs_id IN (4269, 4326)
                      AND table_name IN ('Elev_Contour', 'NHDFlowline', 'Trans_RoadSegment', 'Trans_TrailSegment')
                    HAVING min(min_x) < max(max_x) AND min(min_y) < max(max_y)
                       AND min(min_x) >= -180 AND max(max_x) <= 180
                       AND min(min_y) >= -85.05112878 AND max(max_y) <= 85.05112878
                    """;
                using var reader = command.ExecuteReader();
                if (reader.Read())
                {
                    var bounds = new TileLayerBounds(reader.GetDouble(0), reader.GetDouble(1),
                        reader.GetDouble(2), reader.GetDouble(3));
                    products.Add(new(path, Title(Path.GetFileNameWithoutExtension(path)), null, bounds));
                }
            }
            return products.ToImmutable();
        }
        finally
        {
            CacheLock.Release();
        }
    }

    internal async Task<ImmutableArray<UsgsProduct>> PreviewAsync(string folder, CancellationToken token)
    {
        string bbox = FormattableString.Invariant($"{West},{South},{East},{North}");
        string url = "https://tnmaccess.nationalmap.gov/api/v1/products?" +
            $"datasets=Combined%20Vector&prodFormats=GeoPackage&bbox={bbox}&max={MaximumPackages + 1}";
        using var catalog = JsonDocument.Parse(await Client.GetByteArrayAsync(url, token));
        var root = catalog.RootElement;
        if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array ||
            !root.TryGetProperty("total", out var total) || total.ValueKind != JsonValueKind.Number ||
            !total.TryGetInt32(out int count) || count < 0)
            throw new InvalidDataException("Unexpected USGS catalog response.");
        if (count > MaximumPackages)
            throw new InvalidDataException($"Found {count} quadrangles. Zoom in to select up to {MaximumPackages}.");
        if (items.GetArrayLength() != count)
            throw new InvalidDataException("Incomplete USGS catalog response.");

        var products = ImmutableArray.CreateBuilder<UsgsProduct>(count);
        foreach (var item in items.EnumerateArray())
        {
            if (!item.TryGetProperty("downloadURL", out var link) || link.ValueKind != JsonValueKind.String
                || !Uri.TryCreate(link.GetString(), UriKind.Absolute, out var uri)
                || uri.Scheme != "https" || uri.Host != "prd-tnm.s3.amazonaws.com"
                || !uri.AbsolutePath.StartsWith("/StagedProducts/TopoMapVector/", StringComparison.Ordinal)
                || !uri.AbsolutePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Unexpected USGS download location.");

            if (!item.TryGetProperty("boundingBox", out var box) || box.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Missing quadrangle bounds.");
            double Edge(string key) => box.TryGetProperty(key, out var value) &&
                value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double number)
                    ? number : throw new InvalidDataException("Missing quadrangle coordinate.");
            try
            {
                var bounds = new TileLayerBounds(Edge("minX"), Edge("minY"), Edge("maxX"), Edge("maxY"));
                string name = Path.GetFileNameWithoutExtension(uri.AbsolutePath);
                string path = Path.Combine(folder, name + ".gpkg");
                products.Add(new(path, Title(name), File.Exists(path) ? null : uri, bounds));
            }
            catch (ArgumentOutOfRangeException ex)
            {
                throw new InvalidDataException("Invalid quadrangle bounds.", ex);
            }
        }
        return products.MoveToImmutable();
    }

    internal static async Task<ImmutableArray<GeoPackageSource>> LoadAsync(
        ImmutableArray<UsgsProduct> products, ImmutableArray<GeoPackageSource> active,
        IProgress<string> progress, CancellationToken token)
    {
        var packages = ImmutableArray.CreateBuilder<GeoPackageSource>(products.Length);
        var pinned = products.Select(p => p.Path).Concat(active.Select(p => p.Path))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        await CacheLock.WaitAsync(token);
        try
        {
            foreach (var product in products)
            {
                token.ThrowIfCancellationRequested();
                string label = $"{product.Name} ({packages.Count + 1} of {products.Length})";
                if (File.Exists(product.Path))
                    File.SetLastWriteTimeUtc(product.Path, DateTime.UtcNow);
                else if (product.Uri is null)
                    throw new FileNotFoundException("The saved quadrangle is no longer available. Download this area again.");
                else
                {
                    progress.Report($"Downloading {label}…");
                    await DownloadAsync(product, pinned, token);
                }

                progress.Report($"Checking {label}…");
                try
                {
                    packages.Add(GeoPackageSource.Open(product.Path, product.Bounds, Layers, token: token));
                }
                catch (SqliteException ex) when (ex.SqliteErrorCode is 11 or 26 &&
                    !active.Any(p => p.Path == product.Path))
                {
                    File.Delete(product.Path);
                    throw;
                }
            }
        }
        finally
        {
            CacheLock.Release();
        }
        return packages.MoveToImmutable();
    }

    private static async Task DownloadAsync(UsgsProduct product, HashSet<string> pinned, CancellationToken token)
    {
        string path = product.Path;
        var directory = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        using var response = await Client.GetAsync(product.Uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is not (>= 1 and <= 256 * 1024 * 1024))
            throw new InvalidDataException("Missing archive size or archive larger than 256 MiB.");

        await using var zip = new FileStream(path + ".zip", FileMode.Create, FileAccess.ReadWrite,
            FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        await response.Content.CopyToAsync(zip, timeout.Token);
        zip.Position = 0;
        using var archive = new ZipArchive(zip, ZipArchiveMode.Read, leaveOpen: true);
        var entry = archive.Entries.FirstOrDefault(e => e.Name.EndsWith(".gpkg", StringComparison.OrdinalIgnoreCase));
        if (entry is null || entry.Length is <= 0 or > 1L << 30)
            throw new InvalidDataException("Missing GeoPackage or package larger than 1 GiB.");

        var files = directory.GetFiles("*.gpkg").OrderBy(f => f.LastWriteTimeUtc).ToArray();
        long needed = files.Sum(f => f.Length) + entry.Length - CacheLimit;
        foreach (var file in files)
        {
            if (needed <= 0)
                break;
            if (pinned.Contains(file.FullName))
                continue;
            needed -= file.Length;
            file.Delete();
        }
        if (needed > 0)
            throw new InvalidDataException("Not enough cache space for this selection. Try a smaller area.");

        string temp = path + ".part";
        try
        {
            await using (var output = File.Create(temp))
            using (var input = entry.Open())
            {
                await input.CopyToAsync(output, token);
                if (output.Length != entry.Length)
                    throw new InvalidDataException("Incomplete GeoPackage.");
            }
            File.Move(temp, path);
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
