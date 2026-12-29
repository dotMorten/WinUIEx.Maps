using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Windows.Graphics.Imaging;
using Windows.Web.Http.Filters;
using WinRtHttpClient = Windows.Web.Http.HttpClient;
using WinRtHttpCompletionOption = Windows.Web.Http.HttpCompletionOption;
using WinRtHttpMethod = Windows.Web.Http.HttpMethod;
using WinRtHttpRequestMessage = Windows.Web.Http.HttpRequestMessage;

namespace WinUIEx.Maps.Rendering;

/// <summary>
/// Hidden Azure base layer owned by <see cref="MapControl"/> and never exposed through
/// <see cref="MapControl.Layers"/>.
/// </summary>
/// <remarks>
/// The UI thread replaces this dependency object when map style or credential changes and
/// publishes it ahead of public layers. Its base and optional road-detail snapshots capture
/// style, credential, and language into immutable acquisition state so no background path
/// reads UI-thread properties.
/// </remarks>
internal sealed class AzureBaseTileLayer : AzureTileLayer
{
    private readonly long _roadDetailRuntimeId = AllocateRuntimeId();
    private readonly MapStyle _style;
    private readonly string _token;
    private readonly string? _language;
    private readonly AzureVectorStyleProvider? _vectorStyleProvider;

    /// <summary>
    /// Initializes the hidden base-map layer with the selected Azure style and the
    /// credential and language that will be captured by later acquisition snapshots.
    /// </summary>
    internal AzureBaseTileLayer(MapStyle style, string? token)
        : this(style, token, null)
    {
    }

    internal AzureBaseTileLayer(
        MapStyle style,
        string? token,
        string? language)
    {
        if (style == MapStyle.Blank)
        {
            throw new ArgumentOutOfRangeException(nameof(style));
        }
        _style = style;
        _token = token ?? string.Empty;
        _language = language;
        if (AzureTileAcquisitionSession.IsVectorStyle(style))
        {
            _vectorStyleProvider = new AzureVectorStyleProvider(style, _token);
        }
    }

    internal MapStyle Style => _style;

    /// <summary>
    /// Determines whether this layer already represents the requested style, credential, and
    /// language.
    /// </summary>
    internal bool Matches(
        MapStyle style,
        string? token,
        string? language) =>
        _style == style &&
        string.Equals(_token, token ?? string.Empty, StringComparison.Ordinal) &&
        string.Equals(_language, language, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Captures Azure style, authentication, and language into a worker-safe immutable
    /// session.
    /// </summary>
    /// <remarks>
    /// UI-thread-only. The returned session owns all data used by background requests and
    /// never reads this dependency object.
    /// </remarks>
    internal TileLayerSnapshot CreateSnapshot() =>
        Snapshot(
            new AzureTileAcquisitionSession(
                _style,
                _token,
                _vectorStyleProvider,
                _language));

    internal override IEnumerable<TileLayerSnapshot> CreateSnapshots(
        string token, string? language, DateTimeOffset now) => new[] { CreateSnapshot() };

    internal TileLayerSnapshot? CreateRoadDetailSnapshot() =>
        _style == MapStyle.Road
            ? Snapshot(new AzureRoadDetailAcquisitionSession(_token, _language),
                _roadDetailRuntimeId, minZoom: 5) with
                { MaxZoom = 14, FadeDuration = TimeSpan.Zero }
            : null;
}

/// <summary>
/// Immutable Azure acquisition state. All methods are worker-thread-safe and cancellation
/// aware; no method accesses the originating <see cref="AzureTileLayer"/>.
/// </summary>
/// <remarks>
/// <para>
/// Manager workers use this session to select style-specific source zooms, download bounded
/// tile responses, decode BGRA pixels, and optionally compose transparent terrain shading
/// over road tiles. Independent tiles may be acquired concurrently and all network, decode,
/// stitching, and composition stages observe cancellation.
/// </para>
/// <para>
/// Attribution requests run through the same worker lifetime, are sanitized to plain text,
/// and are returned for generation-checked dispatch rather than logged. The credential is
/// carried only in the subscription header and in the private in-process source key; URLs,
/// headers, service content, attribution text, and pixels are excluded from ETW.
/// </para>
/// </remarks>
internal sealed partial class AzureTileAcquisitionSession : RasterTileAcquisitionSession
{
    private const int EncodedTileOverheadAllowance = 1024 * 1024;
    private const string ApiVersion = "2024-04-01";
    private const string RoadTileset = "microsoft.base.road";
    private const string DarkGreyTileset = "microsoft.base.darkgrey";
    private const string ImageryTileset = "microsoft.imagery";
    private const string TerrainTileset = "microsoft.terra.main";
    private const string VectorTileset = "microsoft.base";
    private const int MaximumVectorTileZoom = 21;
    private const string VectorTileMediaType = "application/vnd.mapbox-vector-tile";
    private const int MaximumEncodedVectorTileBytes = 4 * 1024 * 1024;
    private const int MaximumAttributionBytes = 1024 * 1024;
    private const int MaximumErrorResponseBytes = 1024 * 1024;
    private static readonly Uri AzureBaseUri =
        new("https://atlas.microsoft.com/");
    private static readonly WinRtHttpClient HttpClient = CreateHttpClient();
    private readonly AzureSourceKey _sourceKey;
    private readonly MapStyle _style;
    private readonly string _token;
    private readonly string? _language;
    private readonly AzureVectorStyleProvider? _vectorStyleProvider;

    /// <summary>
    /// Creates immutable Azure request state that can be shared by concurrent acquisition
    /// workers without consulting the originating UI object.
    /// </summary>
    /// <remarks>
    /// The credential is retained only for authenticated requests and equality matching; it
    /// must not be included in diagnostics or exception text.
    /// </remarks>
    internal AzureTileAcquisitionSession(MapStyle style, string token)
        : this(style, token, null)
    {
    }

    internal AzureTileAcquisitionSession(
        MapStyle style,
        string token,
        string? language)
        : this(
            style,
            token,
            IsVectorStyle(style)
                ? new AzureVectorStyleProvider(style, token)
                : null,
            language)
    {
    }

    /// <summary>
    /// Creates immutable Azure request state sharing a layer-owned style/sprite cache.
    /// </summary>
    internal AzureTileAcquisitionSession(
        MapStyle style,
        string token,
        AzureVectorStyleProvider? vectorStyleProvider,
        string? language)
    {
        _style = style;
        _token = token;
        _language = language;
        _vectorStyleProvider = vectorStyleProvider;
        _sourceKey = new AzureSourceKey(style, token, language);
    }

    internal string? Language => _language;

    internal override object SourceKey => _sourceKey;

    internal override RasterSourceKind SourceKind => RasterSourceKind.Azure;

    internal override LayerRenderKind RenderKind =>
        IsHybridStyle(_style)
            ? LayerRenderKind.HybridTiles
            : IsVectorStyle(_style)
                ? LayerRenderKind.VectorPoints
                : LayerRenderKind.RasterTiles;

    internal override int TileSize => IsVectorStyle(_style) ? 512 : 256;

    internal override int MinSourceZoom => 0;

    internal override int MaxSourceZoom => GetMaximumTileZoom(_style);

    internal override bool CanAcquire => !string.IsNullOrWhiteSpace(_token);

    internal override bool SupportsAttribution => true;

    internal override int TelemetryStyle => (int)_style;

    /// <summary>
    /// Selects the requested scene zoom, capped at the highest level supported by the style.
    /// </summary>
    internal override int GetSourceZoom(MapScene scene) =>
        Math.Clamp(CustomRasterTileAcquisitionSession.GetSourceZoom(scene.Zoom, TileSize), 0, MaxSourceZoom);

    /// <summary>
    /// Indicates that Azure base-map coverage is considered available for every valid tile.
    /// </summary>
    internal override bool IncludesTile(TileId id) => true;

    /// <summary>
    /// Downloads and decodes one Azure tile, compositing terrain shading over roads when the
    /// shaded-relief style requires both tilesets.
    /// </summary>
    /// <remarks>
    /// Runs on acquisition workers, performs no UI access, and observes cancellation during
    /// network, decode, and pixel-composition work.
    /// </remarks>
    internal override async Task<DecodedRasterTile> GetTileAsync(
        TileId id,
        CancellationToken cancellationToken)
    {
        if (IsVectorStyle(_style))
        {
            throw new InvalidOperationException(
                "Vector Azure styles must use vector tile acquisition.");
        }

        DecodedTile tile;
        if (_style == MapStyle.RoadShadedReliefRaster && id.Zoom <= 6)
        {
            int tileSize = GetStyleTileSize(_style, id.Zoom);
            Task<DecodedTile> roadsTask = GetTilePixelsAsync(
                id,
                RoadTileset,
                0,
                MapCamera.MaximumTileZoom,
                tileSize,
                BitmapAlphaMode.Ignore,
                _token,
                _language,
                cancellationToken);
            Task<DecodedTile> terrainTask = GetTilePixelsAsync(
                id,
                TerrainTileset,
                0,
                6,
                tileSize,
                BitmapAlphaMode.Straight,
                _token,
                _language,
                cancellationToken);
            await Task.WhenAll(terrainTask, roadsTask).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            DecodedTile roads = await roadsTask.ConfigureAwait(false);
            DecodedTile terrain = await terrainTask.ConfigureAwait(false);
            if (terrain.Width != roads.Width || terrain.Height != roads.Height)
            {
                throw new InvalidOperationException(
                    "Map style layers returned different tile dimensions.");
            }
            long compositeStarted = Stopwatch.GetTimestamp();
            tile = new DecodedTile(
                CompositePixels(roads.Pixels, terrain.Pixels, cancellationToken),
                terrain.Width,
                terrain.Height,
                Math.Max(roads.DownloadMilliseconds, terrain.DownloadMilliseconds),
                Math.Max(roads.DecodeMilliseconds, terrain.DecodeMilliseconds) +
                    Stopwatch.GetElapsedTime(compositeStarted).TotalMilliseconds);
        }
        else
        {
            (string tileset, int minimumZoom, int maximumZoom) =
                GetPrimaryTileset(_style);
            tile = await GetTilePixelsAsync(
                id,
                tileset,
                minimumZoom,
                maximumZoom,
                GetTileRequestSize(tileset),
                BitmapAlphaMode.Ignore,
                _token,
                _language,
                cancellationToken).ConfigureAwait(false);
        }

        return new DecodedRasterTile(
            id,
            tile.Pixels,
            tile.Width,
            tile.Height,
            tile.DownloadMilliseconds,
            tile.DecodeMilliseconds);
    }

    /// <summary>
    /// Loads the matching style/sprite assets and decodes one Azure base-map vector tile.
    /// </summary>
    internal override async Task<DecodedVectorTile> GetVectorTileAsync(
        TileId id,
        CancellationToken cancellationToken)
    {
        if (!IsVectorStyle(_style))
        {
            throw new InvalidOperationException(
                "Raster Azure styles must use raster tile acquisition.");
        }

        long downloadStarted = Stopwatch.GetTimestamp();
        Task<VectorStyleAssets> styleAssetsTask = (_vectorStyleProvider ??
            throw new InvalidOperationException(
                "The vector Azure style has no asset provider."))
            .GetAssetsAsync(cancellationToken);
        VectorStyleAssets? reliefAssets = _style == MapStyle.RoadShadedRelief
            ? await styleAssetsTask.ConfigureAwait(false) : null;
        DecodedTile? imagery = _style == MapStyle.RoadShadedRelief
            ? await GetReliefTileAsync(id, reliefAssets!.Relief, cancellationToken).ConfigureAwait(false)
            : IsHybridStyle(_style)
            ? await GetHybridImageryTileAsync(id, cancellationToken)
            : null;
        VectorStyleAssets styleAssets = reliefAssets ?? await styleAssetsTask.ConfigureAwait(false);
        PooledByteBuffer encoded;
        try
        {
            encoded = await GetVectorTileBytesAsync(
                    id,
                    styleAssets.AzureBaseTileParameters,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (AzureMapsRequestException exception) when (IsHybridStyle(_style))
        {
            exception.DiagnosticExceptionType =
                "AzureMapsHybridVectorRequestException";
            throw;
        }
        VectorTileFeatureCollection features;
        using (encoded)
        {
            features = VectorTileDecoder.Decode(
                encoded.Memory.Span,
                cancellationToken, id);
        }
        double downloadMilliseconds =
            Stopwatch.GetElapsedTime(downloadStarted).TotalMilliseconds -
            (imagery?.DecodeMilliseconds ?? 0);
        long decodeStarted = Stopwatch.GetTimestamp();
        VectorSpriteTextureData[] spriteTextures =
            await styleAssets.PrepareTexturesAsync(
                    features,
                    id.Zoom,
                    cancellationToken)
                .ConfigureAwait(false);
        DecodedRasterTile? background = imagery is null
            ? null
            : new DecodedRasterTile(
                id,
                imagery.Value.Pixels,
                imagery.Value.Width,
                imagery.Value.Height,
                imagery.Value.DownloadMilliseconds,
                imagery.Value.DecodeMilliseconds)
            { TextureTransform = imagery.Value.TextureTransform };
        return new DecodedVectorTile(
            id,
            features,
            styleAssets,
            spriteTextures,
            background,
            downloadMilliseconds,
            Stopwatch.GetElapsedTime(decodeStarted).TotalMilliseconds +
                (imagery?.DecodeMilliseconds ?? 0));
    }

    private async Task<DecodedTile> GetHybridImageryTileAsync(
        TileId id,
        CancellationToken cancellationToken)
    {
        try
        {
            // Vector tiles cover a 512-pixel world. Preserve the satellite detail
            // by stitching the corresponding 256-pixel imagery descendants.
            return await GetZoomedOutTilePixelsAsync(
                    id,
                    ImageryTileset,
                    Math.Min(id.Zoom + 1, 19),
                    512,
                    BitmapAlphaMode.Ignore,
                    _token,
                    _language,
                    cancellationToken,
                    sourceTileSize: 256)
                .ConfigureAwait(false);
        }
        catch (AzureMapsRequestException exception)
        {
            exception.DiagnosticExceptionType =
                "AzureMapsHybridImageryRequestException";
            throw;
        }
    }

    private async Task<DecodedTile> GetReliefTileAsync(
        TileId id, AzureRasterStyle? relief, CancellationToken cancellationToken)
    {
        // Keep the existing atomic hybrid admission/commit even where the style
        // hides terrain. No terrain request is needed above its display maxzoom.
        if (relief is null || id.Zoom >= relief.MaxZoom || id.Zoom + 1 <= relief.MinZoom)
            return new DecodedTile(new byte[4], 1, 1, 0, 0);
        const int maximumZoom = 6;
        int difference = Math.Max(0, id.Zoom - maximumZoom);
        int scale = 1 << difference;
        TileId parent = new(Math.Min(id.Zoom, maximumZoom), id.X / scale, id.Y / scale);
        DecodedTile terrain = await DownloadAndDecodeTileAsync(parent, TerrainTileset, 512,
            BitmapAlphaMode.Straight, new BitmapTransform(), _token, _language, cancellationToken).ConfigureAwait(false);
        if (difference == 0)
            return terrain;
        long cropStarted = Stopwatch.GetTimestamp();
        var crop = CropReliefTile(new(parent, terrain.Pixels, terrain.Width, terrain.Height, 0, 0), id);
        return terrain with
        {
            Pixels = crop.Pixels, Width = crop.Width, Height = crop.Height,
            TextureTransform = crop.TextureTransform,
            DecodeMilliseconds = terrain.DecodeMilliseconds + Stopwatch.GetElapsedTime(cropStarted).TotalMilliseconds,
        };
    }

    internal static DecodedRasterTile CropReliefTile(DecodedRasterTile terrain, TileId id)
    {
        int scale = 1 << (id.Zoom - terrain.Id.Zoom);
        // Use the decoded dimensions, not the requested size: the current service
        // returns 256px terrain even for a 512px request.
        uint width = terrain.Width / (uint)scale;
        uint height = terrain.Height / (uint)scale;
        if (width == 0 || height == 0)
            throw new InvalidDataException("Azure terrain exceeds supported overzoom.");
        int x = (id.X % scale) * (int)width;
        int y = (id.Y % scale) * (int)height;
        // Bilinear filtering needs the adjacent ancestor texel on every interior
        // edge. Tight crops clamp there, changing the function during replacement.
        int left = Math.Max(0, x - 1), top = Math.Max(0, y - 1);
        int right = Math.Min((int)terrain.Width, x + (int)width + 1);
        int bottom = Math.Min((int)terrain.Height, y + (int)height + 1);
        int paddedWidth = right - left, paddedHeight = bottom - top;
        byte[] pixels = new byte[checked(paddedWidth * paddedHeight * 4)];
        for (int row = 0; row < paddedHeight; row++)
        {
            terrain.Pixels.AsSpan(((top + row) * (int)terrain.Width + left) * 4, paddedWidth * 4)
                .CopyTo(pixels.AsSpan(row * paddedWidth * 4));
        }
        return terrain with
        {
            Id = id, Pixels = pixels, Width = (uint)paddedWidth, Height = (uint)paddedHeight,
            TextureTransform = new System.Numerics.Vector4(
                width / (float)paddedWidth, height / (float)paddedHeight,
                (x - left) / (float)paddedWidth, (y - top) / (float)paddedHeight),
        };
    }

    private Task<PooledByteBuffer> GetVectorTileBytesAsync(
        TileId id,
        string generationParameters,
        CancellationToken cancellationToken) =>
        GetTileBytesAsync(
            BuildTileRequestPath(id, VectorTileset, _language, apiVersion: "2.1") + generationParameters,
            _token, VectorTileMediaType, MaximumEncodedVectorTileBytes,
            cancellationToken);

    internal static async Task<PooledByteBuffer> GetTileBytesAsync(
        string path,
        string token,
        string acceptMediaType,
        int maximumBytes,
        CancellationToken cancellationToken,
        bool revalidate = false)
    {
        using Windows.Web.Http.HttpResponseMessage response = await SendAsync(
            path,
            token,
            acceptMediaType,
            cancellationToken,
            revalidate).ConfigureAwait(false);
        await EnsureSuccessAsync(
            response,
            "tile",
            cancellationToken).ConfigureAwait(false);
        return await WinRtHttpContentReader.ReadBoundedAsync(
                response.Content,
                maximumBytes,
                cancellationToken)
            .ConfigureAwait(false);
    }

    internal static string BuildTileRequestPath(
        TileId id,
        string tileset,
        string? language,
        int? tileSize = null,
        DateTimeOffset? timestamp = null,
        string apiVersion = ApiVersion)
    {
        string path = FormattableString.Invariant(
            $"map/tile?api-version={Uri.EscapeDataString(apiVersion)}&tilesetId={Uri.EscapeDataString(tileset)}&zoom={id.Zoom}&x={id.X}&y={id.Y}");
        if (tileSize is int size)
            path += "&tileSize=" + size.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (timestamp is DateTimeOffset time)
            path += "&timeStamp=" + Uri.EscapeDataString(time.UtcDateTime.ToString(
                "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", System.Globalization.CultureInfo.InvariantCulture));
        return AddLanguageToQuery(path, language);
    }

    /// <summary>
    /// Retrieves, sanitizes, and combines attribution text for every tileset used at a zoom
    /// level.
    /// </summary>
    /// <remarks>
    /// The request credential is sent only in the subscription header and is never included
    /// in the returned attribution or diagnostics.
    /// </remarks>
    internal override async Task<string?> GetAttributionAsync(
        int zoom,
        CancellationToken cancellationToken)
    {
        string[] tilesets = GetTilesetIds(_style, zoom);
        string[] values = await Task.WhenAll(
            tilesets.Select(tileset => GetAttributionForTilesetAsync(
                _token,
                tileset,
                NormalizeTilesetZoom(tileset, zoom),
                cancellationToken))).ConfigureAwait(false);

        return string.Join(
            " ",
            values
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.Ordinal));
    }

    internal static string? GetRequestLanguage(string? language) =>
        string.IsNullOrWhiteSpace(language)
            ? null
            : language.Trim();

    internal static string AddLanguageToQuery(
        string path,
        string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return path;
        }

        char separator = path.Contains('?', StringComparison.Ordinal)
            ? '&'
            : '?';
        return $"{path}{separator}language={Uri.EscapeDataString(language)}";
    }

    /// <summary>
    /// Returns the Azure tileset identifiers required to render a style at the specified
    /// zoom.
    /// </summary>
    internal static string[] GetTilesetIds(MapStyle style, int zoom)
    {
        if (style == MapStyle.Blank)
        {
            return [];
        }
        if (IsHybridStyle(style))
        {
            return style == MapStyle.RoadShadedRelief
                ? zoom < 15 ? [TerrainTileset, VectorTileset] : [VectorTileset]
                : [ImageryTileset, VectorTileset];
        }
        if (IsVectorStyle(style))
        {
            if (style == MapStyle.Road && zoom is >= 4 and < 13)
                return [VectorTileset, AzureRoadDetailAcquisitionSession.Tileset];
            return [VectorTileset];
        }
        if (style == MapStyle.RoadShadedReliefRaster && zoom <= 6)
        {
            return [RoadTileset, TerrainTileset];
        }
        return [GetPrimaryTileset(style).Tileset];
    }

    /// <summary>
    /// Gets the pixel dimension requested from a tileset, accounting for terrain's larger
    /// source tiles.
    /// </summary>
    internal static int GetTileRequestSize(string tileset) =>
        tileset == TerrainTileset ? 512 : 256;

    /// <summary>
    /// Gets the decoded pixel dimension expected for a map style at a zoom level.
    /// </summary>
    internal static int GetStyleTileSize(MapStyle style, int zoom) =>
        style == MapStyle.RoadShadedReliefRaster && zoom <= 6 ? 512 : 256;

    /// <summary>
    /// Gets the highest source zoom available for the selected Azure map style.
    /// </summary>
    internal static int GetMaximumTileZoom(MapStyle style) =>
        style is MapStyle.Satellite or MapStyle.SatelliteWithRoads
            ? 19
            : IsVectorStyle(style) ? MaximumVectorTileZoom : MapCamera.MaximumTileZoom;

    /// <summary>
    /// Gets whether the selected style acquires Mapbox Vector Tile payloads.
    /// </summary>
    internal static bool IsVectorStyle(MapStyle style) =>
        style is MapStyle.Road or
            MapStyle.GrayscaleDark or
            MapStyle.RoadShadedRelief or
            MapStyle.BlankAccessible or
            MapStyle.GrayscaleLight or
            MapStyle.Night or
            MapStyle.HighContrastDark or
            MapStyle.HighContrastLight or
            MapStyle.SatelliteWithRoads;

    internal static bool IsHybridStyle(MapStyle style) =>
        style is MapStyle.SatelliteWithRoads or MapStyle.RoadShadedRelief;

    /// <summary>
    /// Maps public styles to the identifiers used by Azure Maps documentation and SDKs.
    /// </summary>
    internal static string GetAzureStyleName(MapStyle style) => style switch
    {
        MapStyle.RoadRaster => "road",
        MapStyle.GrayscaleDarkRaster => "grayscale_dark",
        MapStyle.Satellite => "satellite",
        MapStyle.RoadShadedReliefRaster => "road_shaded_relief",
        MapStyle.Blank => "blank",
        MapStyle.BlankAccessible => "blank_accessible",
        MapStyle.GrayscaleLight => "grayscale_light",
        MapStyle.Night => "night",
        MapStyle.HighContrastDark => "high_contrast_dark",
        MapStyle.HighContrastLight => "high_contrast_light",
        MapStyle.SatelliteWithRoads => "satellite_road_labels",
        MapStyle.Road => "road",
        MapStyle.GrayscaleDark => "grayscale_dark",
        MapStyle.RoadShadedRelief => "road_shaded_relief",
        _ => throw new ArgumentOutOfRangeException(nameof(style)),
    };

    /// <summary>
    /// Alpha-composites a straight-alpha BGRA overlay onto an opaque BGRA background.
    /// </summary>
    /// <remarks>
    /// The method periodically checks cancellation during the CPU-bound pixel loop and
    /// always produces an opaque output buffer.
    /// </remarks>
    internal static byte[] CompositePixels(
        byte[] background,
        byte[] overlay,
        CancellationToken cancellationToken = default)
    {
        if (background.Length != overlay.Length || background.Length % 4 != 0)
        {
            throw new ArgumentException("Tile pixel buffers must have matching BGRA dimensions.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        byte[] result = new byte[background.Length];
        for (int index = 0; index < result.Length; index += 4)
        {
            if ((index & 0xFFFF) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
            int alpha = overlay[index + 3];
            int inverseAlpha = 255 - alpha;
            result[index] = (byte)(((overlay[index] * alpha) + (background[index] * inverseAlpha) + 127) / 255);
            result[index + 1] = (byte)(((overlay[index + 1] * alpha) + (background[index + 1] * inverseAlpha) + 127) / 255);
            result[index + 2] = (byte)(((overlay[index + 2] * alpha) + (background[index + 2] * inverseAlpha) + 127) / 255);
            result[index + 3] = 255;
        }
        return result;
    }

    /// <summary>
    /// Requests attribution for one tileset and removes service-supplied HTML markup before
    /// exposing the text to the UI.
    /// </summary>
    internal static async Task<string> GetAttributionForTilesetAsync(
        string token,
        string tileset,
        int zoom,
        CancellationToken cancellationToken)
    {
        const string bounds = "-180,-85.05112878,180,85.05112878";
        string path = $"map/attribution?api-version={ApiVersion}&tilesetId={tileset}&zoom={zoom}&bounds={bounds}";
        using Windows.Web.Http.HttpResponseMessage response = await SendAsync(
            path,
            token,
            "*/*",
            cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, $"attribution '{tileset}'", cancellationToken).ConfigureAwait(false);
        using PooledByteBuffer content = await WinRtHttpContentReader.ReadBoundedAsync(
                response.Content,
                MaximumAttributionBytes,
                cancellationToken)
            .ConfigureAwait(false);
        AttributionResponse? attribution = JsonSerializer.Deserialize(
            content.Memory.Span,
            AzureJsonContext.Default.AttributionResponse);

        return string.Join(
            " ",
            attribution?.Copyrights?
                .Select(value => WebUtility.HtmlDecode(HtmlTagRegex().Replace(value, string.Empty)))
                .Where(value => !string.IsNullOrWhiteSpace(value))
            ?? []);
    }

    /// <summary>
    /// Resolves a requested tile to the tileset's supported zoom range and returns decoded
    /// pixels at the requested output size.
    /// </summary>
    private static async Task<DecodedTile> GetTilePixelsAsync(
        TileId requestedId,
        string tileset,
        int minimumZoom,
        int maximumZoom,
        int tileSize,
        BitmapAlphaMode alphaMode,
        string token,
        string? language,
        CancellationToken cancellationToken)
    {
        if (requestedId.Zoom < minimumZoom)
        {
            return await GetZoomedOutTilePixelsAsync(
                requestedId,
                tileset,
                minimumZoom,
                tileSize,
                alphaMode,
                token,
                language,
                cancellationToken).ConfigureAwait(false);
        }

        if (requestedId.Zoom > maximumZoom)
        {
            throw new ArgumentOutOfRangeException(
                nameof(requestedId),
                $"Tile zoom {requestedId.Zoom} exceeds the {tileset} maximum of {maximumZoom}.");
        }

        return await DownloadAndDecodeTileAsync(
            requestedId,
            tileset,
            tileSize,
            alphaMode,
            new BitmapTransform(),
            token,
            language,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Builds a tile below a tileset's minimum zoom by downloading, scaling, and stitching
    /// the minimum-zoom descendants that cover it.
    /// </summary>
    /// <remarks>
    /// Descendant downloads run concurrently; cancellation is rechecked while assembling
    /// their pixel buffers.
    /// </remarks>
    private static async Task<DecodedTile> GetZoomedOutTilePixelsAsync(
        TileId requestedId,
        string tileset,
        int minimumZoom,
        int tileSize,
        BitmapAlphaMode alphaMode,
        string token,
        string? language,
        CancellationToken cancellationToken,
        int? sourceTileSize = null)
    {
        int zoomDifference = minimumZoom - requestedId.Zoom;
        int tilesPerSide = 1 << zoomDifference;
        uint scaledSize = (uint)(tileSize / tilesPerSide);
        Task<DecodedTile>[] tasks = new Task<DecodedTile>[tilesPerSide * tilesPerSide];
        for (int y = 0; y < tilesPerSide; y++)
        {
            for (int x = 0; x < tilesPerSide; x++)
            {
                TileId sourceId = new(
                    minimumZoom,
                    (requestedId.X * tilesPerSide) + x,
                    (requestedId.Y * tilesPerSide) + y);
                BitmapTransform transform = new()
                {
                    ScaledWidth = scaledSize,
                    ScaledHeight = scaledSize,
                    InterpolationMode = BitmapInterpolationMode.Fant,
                };
                tasks[(y * tilesPerSide) + x] = DownloadAndDecodeTileAsync(
                    sourceId,
                    tileset,
                    sourceTileSize ?? tileSize,
                    alphaMode,
                    transform,
                    token,
                    language,
                    cancellationToken);
            }
        }

        DecodedTile[] sourceTiles = await Task.WhenAll(tasks).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        long stitchStarted = Stopwatch.GetTimestamp();
        byte[] result = new byte[tileSize * tileSize * 4];
        int sourceStride = (int)scaledSize * 4;
        int destinationStride = tileSize * 4;
        for (int y = 0; y < tilesPerSide; y++)
        {
            for (int x = 0; x < tilesPerSide; x++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                byte[] source = sourceTiles[(y * tilesPerSide) + x].Pixels;
                for (int row = 0; row < scaledSize; row++)
                {
                    Buffer.BlockCopy(
                        source,
                        row * sourceStride,
                        result,
                        (((y * (int)scaledSize) + row) * destinationStride) + (x * sourceStride),
                        sourceStride);
                }
            }
        }
        return new DecodedTile(
            result,
            (uint)tileSize,
            (uint)tileSize,
            sourceTiles.Max(tile => tile.DownloadMilliseconds),
            sourceTiles.Max(tile => tile.DecodeMilliseconds) +
                Stopwatch.GetElapsedTime(stitchStarted).TotalMilliseconds);
    }

    /// <summary>
    /// Downloads a bounded encoded tile response and decodes it to validated BGRA pixels
    /// using the supplied image transform and alpha mode.
    /// </summary>
    /// <remarks>
    /// The credential is carried only in the authenticated request header and is not placed
    /// in request paths, errors, or telemetry.
    /// </remarks>
    internal static async Task<DecodedTile> DownloadAndDecodeTileAsync(
        TileId id,
        string tileset,
        int tileSize,
        BitmapAlphaMode alphaMode,
        BitmapTransform transform,
        string token,
        string? language,
        CancellationToken cancellationToken,
        DateTimeOffset? timestamp = null,
        bool revalidate = false,
        bool requireExactDimensions = false)
    {
        long downloadStarted = Stopwatch.GetTimestamp();
        string path = BuildTileRequestPath(id, tileset, language, tileSize, timestamp);
        int maximumEncodedBytes = checked(
            (tileSize * tileSize * 4) + EncodedTileOverheadAllowance);
        using PooledByteBuffer encodedPixels = await GetTileBytesAsync(
                path, token, "*/*",
                maximumEncodedBytes,
                cancellationToken, revalidate)
            .ConfigureAwait(false);
        double downloadMilliseconds =
            Stopwatch.GetElapsedTime(downloadStarted).TotalMilliseconds;
        return await DecodeTilePixelsAsync(
            encodedPixels, tileSize, alphaMode, transform, downloadMilliseconds,
            cancellationToken, requireExactDimensions).ConfigureAwait(false);
    }

    internal static async Task<DecodedTile> DecodeTilePixelsAsync(
        PooledByteBuffer encodedPixels,
        int tileSize,
        BitmapAlphaMode alphaMode,
        BitmapTransform transform,
        double downloadMilliseconds,
        CancellationToken cancellationToken,
        bool requireExactDimensions = false)
    {
        long decodeStarted = Stopwatch.GetTimestamp();
        cancellationToken.ThrowIfCancellationRequested();
        using MemoryStream stream = encodedPixels.CreateReadStream();
        using Windows.Storage.Streams.IRandomAccessStream randomAccessStream = stream.AsRandomAccessStream();
        BitmapDecoder decoder = await BitmapDecoder
            .CreateAsync(randomAccessStream)
            .AsTask(cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0 ||
            decoder.PixelWidth > tileSize || decoder.PixelHeight > tileSize ||
            (requireExactDimensions &&
                (decoder.PixelWidth != tileSize || decoder.PixelHeight != tileSize)))
        {
            throw new InvalidDataException("Azure tile dimensions exceed the configured bounds.");
        }
        PixelDataProvider pixelData = await decoder
            .GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                alphaMode,
                transform,
                ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage)
            .AsTask(cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        byte[] pixels = pixelData.DetachPixelData();
        (uint width, uint height) = GetDecodedDimensions(
            decoder.PixelWidth,
            decoder.PixelHeight,
            transform);
        if (!MapRenderer.IsValidPixelBuffer(pixels, width, height))
        {
            throw new InvalidDataException(
                $"Decoded map tile dimensions {width}x{height} do not match its {pixels.Length} BGRA bytes.");
        }
        return new DecodedTile(
            pixels,
            width,
            height,
            downloadMilliseconds,
            Stopwatch.GetElapsedTime(decodeStarted).TotalMilliseconds);
    }

    /// <summary>
    /// Determines the decoder output dimensions from crop bounds, scaling, or the original
    /// bitmap size, in that precedence order.
    /// </summary>
    internal static (uint Width, uint Height) GetDecodedDimensions(
        uint sourceWidth,
        uint sourceHeight,
        BitmapTransform transform)
    {
        if (transform.Bounds.Width > 0 && transform.Bounds.Height > 0)
        {
            return (transform.Bounds.Width, transform.Bounds.Height);
        }

        return (
            transform.ScaledWidth == 0 ? sourceWidth : transform.ScaledWidth,
            transform.ScaledHeight == 0 ? sourceHeight : transform.ScaledHeight);
    }

    /// <summary>
    /// Maps a supported style to its primary tileset and source zoom limits.
    /// </summary>
    private static (string Tileset, int MinimumZoom, int MaximumZoom) GetPrimaryTileset(MapStyle style)
    {
        return style switch
        {
            MapStyle.RoadRaster => (RoadTileset, 0, MapCamera.MaximumTileZoom),
            MapStyle.GrayscaleDarkRaster =>
                (DarkGreyTileset, 0, MapCamera.MaximumTileZoom),
            MapStyle.Satellite => (ImageryTileset, 1, 19),
            MapStyle.RoadShadedReliefRaster =>
                (RoadTileset, 0, MapCamera.MaximumTileZoom),
            _ => throw new ArgumentOutOfRangeException(nameof(style)),
        };
    }

    /// <summary>
    /// Clamps an attribution zoom to the range accepted by the selected tileset.
    /// </summary>
    private static int NormalizeTilesetZoom(string tileset, int zoom)
    {
        return tileset switch
        {
            ImageryTileset => Math.Clamp(zoom, 1, 19),
            TerrainTileset => Math.Clamp(zoom, 0, 6),
            _ => Math.Clamp(zoom, 0, MapCamera.MaximumTileZoom),
        };
    }

    /// <summary>
    /// Downloads one bounded private styling asset, applying the subscription header only
    /// when a credential is available.
    /// </summary>
    internal static async Task<PooledByteBuffer> GetStyleAssetAsync(
        string path,
        string token,
        string acceptMediaType,
        int maximumBytes,
        CancellationToken cancellationToken)
    {
        using Windows.Web.Http.HttpResponseMessage response = await SendAsync(
            path,
            token,
            acceptMediaType,
            cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new AzureMapsRequestException(
                (HttpStatusCode)(int)response.StatusCode,
                $"Azure Maps style asset request failed with HTTP {(int)response.StatusCode} ({response.StatusCode}).");
        }
        return await WinRtHttpContentReader.ReadBoundedAsync(
                response.Content,
                maximumBytes,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<Windows.Web.Http.HttpResponseMessage> SendAsync(
        string path,
        string token,
        string acceptMediaType,
        CancellationToken cancellationToken,
        bool revalidate = false)
    {
        using WinRtHttpRequestMessage request = new(
            WinRtHttpMethod.Get,
            new Uri(AzureBaseUri, path));
        ApplyRequestHeaders(request, token, acceptMediaType, revalidate);
        return await HttpClient
            .SendRequestAsync(request, WinRtHttpCompletionOption.ResponseHeadersRead)
            .AsTask(cancellationToken)
            .ConfigureAwait(false);
    }

    internal static void ApplyRequestHeaders(
        WinRtHttpRequestMessage request,
        string token,
        string acceptMediaType,
        bool revalidate = false)
    {
        if (!string.IsNullOrWhiteSpace(token))
        {
            request.Headers.TryAppendWithoutValidation("subscription-key", token);
        }
        request.Headers.Accept.ParseAdd(acceptMediaType);
        request.Headers.UserAgent.ParseAdd(MapUserAgent.Default);
        if (revalidate)
        {
            // Live overlays keep stable service URLs but must not reuse a fresh cached frame.
            request.Headers.CacheControl.ParseAdd("no-cache");
        }
    }

    internal static WinRtHttpClient CreateHttpClient()
    {
        // WinRT default-header copying can race during concurrent SendRequestAsync calls.
        return new(CreateHttpFilter());
    }

    internal static HttpBaseProtocolFilter CreateHttpFilter()
    {
        HttpBaseProtocolFilter filter = new();
        filter.CacheControl.ReadBehavior = HttpCacheReadBehavior.Default;
        filter.CacheControl.WriteBehavior = HttpCacheWriteBehavior.Default;
        return filter;
    }

    /// <summary>
    /// Validates an Azure response and, on failure, extracts service error details without
    /// exposing request credentials.
    /// </summary>
    private static async Task EnsureSuccessAsync(
        Windows.Web.Http.HttpResponseMessage response,
        string resource,
        CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        string? serviceMessage = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using PooledByteBuffer content = await WinRtHttpContentReader.ReadBoundedAsync(
                    response.Content,
                    MaximumErrorResponseBytes,
                    cancellationToken)
                .ConfigureAwait(false);
            ErrorResponse? error = JsonSerializer.Deserialize(
                content.Memory.Span,
                AzureJsonContext.Default.ErrorResponse);
            serviceMessage = string.Join(
                " ",
                (error?.Error?.Details ?? [])
                    .Select(detail => detail.Message)
                    .Prepend(error?.Error?.Message)
                    .Where(message => !string.IsNullOrWhiteSpace(message))
                    .Distinct(StringComparer.Ordinal));
        }
        catch (JsonException)
        {
        }
        throw new AzureMapsRequestException(
            (HttpStatusCode)(int)response.StatusCode,
            $"Azure Maps {resource} request failed with HTTP {(int)response.StatusCode} ({response.StatusCode})." +
            (string.IsNullOrWhiteSpace(serviceMessage) ? string.Empty : $" {serviceMessage}"));
    }

    /// <summary>
    /// Creates the generated regular expression used to remove HTML tags from attribution
    /// strings.
    /// </summary>
    [GeneratedRegex("<[^>]+>", RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTagRegex();

    /// <summary>
    /// Models the Azure attribution response field consumed before HTML removal and UI
    /// dispatch.
    /// </summary>
    private sealed class AttributionResponse
    {
        [JsonPropertyName("copyrights")]
        public string[]? Copyrights { get; set; }
    }

    /// <summary>
    /// Models the top-level Azure service error response used to construct a request
    /// exception.
    /// </summary>
    private sealed class ErrorResponse
    {
        [JsonPropertyName("error")]
        public ErrorDetail? Error { get; set; }
    }

    /// <summary>
    /// Models a service error message and its nested details for failure interpretation.
    /// </summary>
    /// <remarks>Service text is not forwarded to ETW.</remarks>
    private sealed class ErrorDetail
    {
        [JsonPropertyName("message")]
        public string? Message { get; set; }

        [JsonPropertyName("details")]
        public ErrorDetail[]? Details { get; set; }
    }

    [JsonSerializable(typeof(AttributionResponse))]
    [JsonSerializable(typeof(ErrorResponse))]
    private sealed partial class AzureJsonContext : JsonSerializerContext;

    /// <summary>
    /// Combines style, credential, and language for private in-process equality and
    /// generation invalidation.
    /// </summary>
    /// <remarks>
    /// The credential-bearing key must never be logged. Its string representation is
    /// intentionally reduced to the type name.
    /// </remarks>
    private sealed record AzureSourceKey(
        MapStyle Style,
        string Token,
        string? Language)
    {
        /// <summary>
        /// Returns a non-sensitive diagnostic name without revealing the credential contained
        /// by this equality key.
        /// </summary>
        public override string ToString() => nameof(AzureSourceKey);
    }

    /// <summary>
    /// Carries a transient decoded BGRA buffer and dimensions between Azure decode,
    /// stitching, and composition stages.
    /// </summary>
    internal readonly record struct DecodedTile(
        byte[] Pixels,
        uint Width,
        uint Height,
        double DownloadMilliseconds,
        double DecodeMilliseconds)
    {
        internal System.Numerics.Vector4? TextureTransform { get; init; }
    }
}

/// <summary>
/// Represents an Azure Maps HTTP failure with the status code needed for sanitized scheduler
/// diagnostics.
/// </summary>
/// <remarks>
/// The exception message may include service-provided error detail for local failure
/// handling, but manager ETW paths emit only status, failure category, and exception type.
/// </remarks>
internal sealed class AzureMapsRequestException : Exception
{
    /// <summary>
    /// Initializes an Azure Maps request failure with its HTTP status and sanitized message.
    /// </summary>
    public AzureMapsRequestException(HttpStatusCode statusCode, string message)
        : base(message)
    {
        StatusCode = statusCode;
    }

    public HttpStatusCode StatusCode { get; }

    internal string DiagnosticExceptionType { get; set; } =
        nameof(AzureMapsRequestException);
}
