using WinUIEx.Maps.Rendering;
using Windows.Graphics.Imaging;
using Windows.Web.Http.Filters;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace WinUIEx.Maps.Tests;

[TestClass]
public sealed class AzureTileLayerTests
{
    [TestMethod]
    public void ConcurrentAzureRequestsHaveNoSharedDefaultHeaders()
    {
        using Windows.Web.Http.HttpClient client =
            AzureTileAcquisitionSession.CreateHttpClient();
        using Windows.Web.Http.HttpRequestMessage first = new(
            Windows.Web.Http.HttpMethod.Get, new Uri("https://example.com/first"));
        using Windows.Web.Http.HttpRequestMessage second = new(
            Windows.Web.Http.HttpMethod.Get, new Uri("https://example.com/second"));

        AzureTileAcquisitionSession.ApplyRequestHeaders(first, "test-token", "*/*");
        AzureTileAcquisitionSession.ApplyRequestHeaders(second, "", "application/json");
        first.Headers.UserAgent.Clear();

        Assert.AreEqual(0, client.DefaultRequestHeaders.Count);
        Assert.AreEqual("WinUIEx.Maps/1.0", second.Headers.UserAgent.ToString());
        Assert.AreEqual("test-token", first.Headers["subscription-key"]);
        Assert.IsFalse(second.Headers.ContainsKey("subscription-key"));
        Assert.AreEqual("application/json", second.Headers.Accept.ToString());
    }

    [TestMethod]
    public void AzureHttpClientReadsAndWritesTheResponseCache()
    {
        using HttpBaseProtocolFilter filter =
            AzureTileAcquisitionSession.CreateHttpFilter();

        Assert.AreEqual(
            HttpCacheReadBehavior.Default,
            filter.CacheControl.ReadBehavior);
        Assert.AreEqual(
            HttpCacheWriteBehavior.Default,
            filter.CacheControl.WriteBehavior);
    }

    [TestMethod]
    [DataRow(MapStyle.RoadRaster, 10, "microsoft.base.road")]
    [DataRow(MapStyle.GrayscaleDarkRaster, 10, "microsoft.base.darkgrey")]
    [DataRow(MapStyle.Satellite, 10, "microsoft.imagery")]
    [DataRow(MapStyle.RoadShadedReliefRaster, 10, "microsoft.base.road")]
    public void RasterStylesUseSupportedRasterTilesets(
        MapStyle style,
        int zoom,
        string expectedTileset)
    {
        Assert.AreSequenceEqual(new[] { expectedTileset }, AzureTileAcquisitionSession.GetTilesetIds(style, zoom));
    }

    [TestMethod]
    public void VectorStylesUseTheSharedAzureBaseTileset()
    {
        foreach (MapStyle style in Enum.GetValues<MapStyle>()
            .Where(AzureTileAcquisitionSession.IsVectorStyle))
        {
            Assert.AreSequenceEqual(
                style == MapStyle.SatelliteWithRoads
                    ? new[] { "microsoft.imagery", "microsoft.base" }
                    : style == MapStyle.RoadShadedRelief
                    ? new[] { "microsoft.terra.main", "microsoft.base" }
                    : style == MapStyle.Road
                    ? new[] { "microsoft.base", AzureRoadDetailAcquisitionSession.Tileset }
                    : new[] { "microsoft.base" },
                AzureTileAcquisitionSession.GetTilesetIds(style, 6));
            Assert.AreEqual(
                style is MapStyle.SatelliteWithRoads or MapStyle.RoadShadedRelief
                    ? LayerRenderKind.HybridTiles
                    : LayerRenderKind.VectorPoints,
                new AzureTileAcquisitionSession(style, "token").RenderKind);
        }
    }

    [TestMethod]
    public void LegacyStylesRetainRasterRendering()
    {
        foreach (MapStyle style in new[]
        {
            MapStyle.RoadRaster,
            MapStyle.GrayscaleDarkRaster,
            MapStyle.Satellite,
            MapStyle.RoadShadedReliefRaster,
        })
        {
            Assert.AreEqual(
                LayerRenderKind.RasterTiles,
                new AzureTileAcquisitionSession(style, "token").RenderKind);
        }
    }

    [TestMethod]
    public void ShadedReliefUsesRoadAndTerrainAtSupportedZooms()
    {
        Assert.AreSequenceEqual(
            new[] { "microsoft.base.road", "microsoft.terra.main" },
            AzureTileAcquisitionSession.GetTilesetIds(
                MapStyle.RoadShadedReliefRaster,
                6));
        Assert.AreSequenceEqual(
            new[] { "microsoft.base.road" },
            AzureTileAcquisitionSession.GetTilesetIds(
                MapStyle.RoadShadedReliefRaster,
                7));
    }

    [TestMethod]
    public void RoadOverlayAlphaCompositesOverTerrain()
    {
        byte[] terrain = [20, 40, 60, 255];
        byte[] roads = [220, 140, 100, 128];

        byte[] result = AzureTileAcquisitionSession.CompositePixels(terrain, roads);

        Assert.AreSequenceEqual(new byte[] { 120, 90, 80, 255 }, result);
    }

    [TestMethod]
    public void RoadOverlayCompositionStopsBeforeAllocatingObsoleteResult()
    {
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();

        Assert.ThrowsExactly<OperationCanceledException>(() =>
            AzureTileAcquisitionSession.CompositePixels(
                new byte[256 * 256 * 4],
                new byte[256 * 256 * 4],
                cancellation.Token));
    }

    [TestMethod]
    public void ScaledTileUsesScaledPixelDimensions()
    {
        BitmapTransform transform = new()
        {
            ScaledWidth = 128,
            ScaledHeight = 128,
        };

        Assert.AreEqual(
            (128u, 128u),
            AzureTileAcquisitionSession.GetDecodedDimensions(256, 256, transform));
    }

    [TestMethod]
    public void SatelliteUsesItsNativeMaximumTileLevel()
    {
        Assert.AreEqual(19, AzureTileAcquisitionSession.GetMaximumTileZoom(MapStyle.Satellite));
        Assert.AreEqual(
            21,
            AzureTileAcquisitionSession.GetMaximumTileZoom(MapStyle.Road));
        Assert.AreEqual(
            19,
            AzureTileAcquisitionSession.GetMaximumTileZoom(
                MapStyle.SatelliteWithRoads));
    }

    [TestMethod]
    [DataRow(0d, 0)]
    [DataRow(9.99, 8)]
    [DataRow(10d, 9)]
    [DataRow(10.99, 9)]
    [DataRow(11d, 10)]
    [DataRow(22d, 21)]
    public void AzureVectorSourceUses512PixelZoomConvention(double displayZoom, int sourceZoom)
    {
        AzureTileAcquisitionSession vector = new(MapStyle.Road, "token");
        MapScene scene = MapCamera.CreateScene(-122.33, 47.61, displayZoom, 640, 480);
        Assert.AreEqual(512, vector.TileSize);
        Assert.AreEqual(sourceZoom, vector.GetSourceZoom(scene));
        AzureTileAcquisitionSession raster = new(MapStyle.RoadRaster, "token");
        Assert.AreEqual(256, raster.TileSize);
        Assert.AreEqual(Math.Min(scene.TileZoom, raster.MaxSourceZoom), raster.GetSourceZoom(scene));
    }

    [TestMethod]
    public void AzureVectorSourceOverzoomsItsLastPopulatedTierAtDisplayZoom22()
    {
        AzureTileAcquisitionSession source = new(MapStyle.Road, "token");
        MapScene scene = MapCamera.CreateScene(-122.337, 47.6162, 22, 22, 256, 256, 0, 0);
        Assert.AreEqual(21, source.MaxSourceZoom);
        Assert.AreEqual(21, source.GetSourceZoom(scene));
        Assert.AreEqual(22, scene.Zoom);
    }

    [TestMethod]
    public void AzureVectorStylesUseMvtAcquisition()
    {
        MapStyle[] vectorStyles =
        [
            MapStyle.Road,
            MapStyle.GrayscaleDark,
            MapStyle.RoadShadedRelief,
            MapStyle.BlankAccessible,
            MapStyle.GrayscaleLight,
            MapStyle.Night,
            MapStyle.HighContrastDark,
            MapStyle.HighContrastLight,
            MapStyle.SatelliteWithRoads,
        ];

        foreach (MapStyle style in vectorStyles)
        {
            Assert.IsTrue(AzureTileAcquisitionSession.IsVectorStyle(style));
        }
        Assert.IsFalse(AzureTileAcquisitionSession.IsVectorStyle(MapStyle.Blank));
        Assert.IsFalse(
            AzureTileAcquisitionSession.IsVectorStyle(MapStyle.RoadRaster));
        Assert.IsFalse(
            AzureTileAcquisitionSession.IsVectorStyle(
                MapStyle.GrayscaleDarkRaster));
        Assert.IsFalse(
            AzureTileAcquisitionSession.IsVectorStyle(
                MapStyle.RoadShadedReliefRaster));
        Assert.IsFalse(AzureTileAcquisitionSession.IsVectorStyle(MapStyle.Satellite));
        Assert.IsTrue(
            AzureTileAcquisitionSession.IsHybridStyle(
                MapStyle.SatelliteWithRoads));
        Assert.AreEqual(
            21,
            AzureTileAcquisitionSession.GetMaximumTileZoom(MapStyle.HighContrastDark));
    }

    [TestMethod]
    [DataRow(MapStyle.RoadRaster, "road")]
    [DataRow(MapStyle.GrayscaleDarkRaster, "grayscale_dark")]
    [DataRow(MapStyle.RoadShadedReliefRaster, "road_shaded_relief")]
    [DataRow(MapStyle.Road, "road")]
    [DataRow(MapStyle.GrayscaleDark, "grayscale_dark")]
    [DataRow(MapStyle.Satellite, "satellite")]
    [DataRow(MapStyle.RoadShadedRelief, "road_shaded_relief")]
    [DataRow(MapStyle.Blank, "blank")]
    [DataRow(MapStyle.BlankAccessible, "blank_accessible")]
    [DataRow(MapStyle.GrayscaleLight, "grayscale_light")]
    [DataRow(MapStyle.Night, "night")]
    [DataRow(MapStyle.HighContrastDark, "high_contrast_dark")]
    [DataRow(MapStyle.HighContrastLight, "high_contrast_light")]
    [DataRow(MapStyle.SatelliteWithRoads, "satellite_road_labels")]
    public void PublicStylesMapToAzureStyleNames(
        MapStyle style,
        string expected)
    {
        Assert.AreEqual(expected, AzureTileAcquisitionSession.GetAzureStyleName(style));
    }

    [TestMethod]
    public void SatelliteRoadStyleAssetsUseServiceSlug()
    {
        AzureVectorStyleAssetPaths paths = AzureVectorStyleProvider.GetAssetPaths(
            MapStyle.SatelliteWithRoads);

        Assert.Contains("satellite_road_labels", paths.Style);
        Assert.Contains("satellite_road_labels", paths.SpriteIndex);
        Assert.Contains("satellite_road_labels", paths.SpriteImage);
        Assert.DoesNotContain("satellite_with_roads", paths.Style);
    }

    [TestMethod]
    [DataRow("fr-CA")]
    [DataRow("zh-Hant-TW")]
    [DataRow("eo")]
    public void FrameworkElementLanguageIsPassedThroughToAzure(
        string language)
    {
        Assert.AreEqual(
            language,
            AzureTileAcquisitionSession.GetRequestLanguage(
                language),
            ignoreCase: true);
    }

    [TestMethod]
    public void EmptyFrameworkElementLanguageUsesAzureDefault()
    {
        Assert.IsNull(AzureTileAcquisitionSession.GetRequestLanguage(null));
        Assert.IsNull(AzureTileAcquisitionSession.GetRequestLanguage(""));
        Assert.IsNull(AzureTileAcquisitionSession.GetRequestLanguage("  "));
    }

    [TestMethod]
    public void AzureLanguageIsAddedToTileQueryWhenPresent()
    {
        const string path = "map/tile?api-version=2024-04-01";

        Assert.AreEqual(
            $"{path}&language=fr",
            AzureTileAcquisitionSession.AddLanguageToQuery(path, "fr"));
        Assert.AreEqual(
            path,
            AzureTileAcquisitionSession.AddLanguageToQuery(path, null));
    }

    [TestMethod]
    public void StyleAndAuthenticationArePartOfImmutableSourceIdentity()
    {
        AzureTileAcquisitionSession original =
            new(MapStyle.Road, "token", "en-US");

        Assert.AreEqual(
            original.SourceKey,
            new AzureTileAcquisitionSession(
                MapStyle.Road,
                "token",
                "en-US").SourceKey);
        Assert.AreNotEqual(
            original.SourceKey,
            new AzureTileAcquisitionSession(
                MapStyle.Satellite,
                "token",
                "en-US").SourceKey);
        Assert.AreNotEqual(
            original.SourceKey,
            new AzureTileAcquisitionSession(
                MapStyle.Road,
                "replacement",
                "en-US").SourceKey);
        Assert.AreNotEqual(
            original.SourceKey,
            new AzureTileAcquisitionSession(
                MapStyle.Road,
                "token",
                "fr").SourceKey);
        Assert.DoesNotContain("token", original.SourceKey.ToString()!, StringComparison.Ordinal);
    }
}
