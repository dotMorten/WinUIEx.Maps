using System.Text;
using System.Text.Json;
using WinUIEx.Maps.Rendering;

namespace WinUIEx.Maps.Benchmarks;

internal sealed record VectorTileBenchmarkFixture(
    TileId Id,
    byte[] Encoded,
    VectorTileFeatureCollection Features,
    VectorStyleAssets StyleAssets)
{
    internal static byte[] LoadEncoded(VectorTileFixture fixture)
    {
        string fileName = fixture switch
        {
            VectorTileFixture.NewYorkZ10 => "new-york-z10.pbf",
            VectorTileFixture.SeattleZ12 => "seattle-z12.pbf",
            VectorTileFixture.NewYorkZ14 => "new-york-z14.pbf",
            VectorTileFixture.TokyoZ16 => "tokyo-z16.pbf",
            _ => throw new ArgumentOutOfRangeException(nameof(fixture)),
        };
        string resourceName =
            $"{typeof(VectorTileBenchmarkFixture).Namespace}.Fixtures.{fileName}";
        using Stream stream = typeof(VectorTileBenchmarkFixture).Assembly
            .GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException(
                $"The embedded vector-tile fixture '{resourceName}' was not found.");
        using MemoryStream buffer = new();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    internal static VectorTileBenchmarkFixture Load(VectorTileFixture fixture, bool solidFillsOnly = false,
        bool zoomDependentBackground = false, bool buildings = false)
    {
        TileId id = fixture switch
        {
            VectorTileFixture.NewYorkZ10 => new(10, 301, 385),
            VectorTileFixture.SeattleZ12 => new(12, 656, 1430),
            VectorTileFixture.NewYorkZ14 => new(14, 4823, 6160),
            VectorTileFixture.TokyoZ16 => new(16, 58198, 25804),
            _ => throw new ArgumentOutOfRangeException(nameof(fixture)),
        };
        byte[] encoded = LoadEncoded(fixture);
        VectorTileFeatureCollection features = VectorTileDecoder.Decode(encoded);
        byte[] styleJson = CreateStyle(features, solidFillsOnly, zoomDependentBackground, buildings);
        if (buildings)
        {
            List<VectorTileFeature> mixed = [.. features.Features];
            VectorExtrusionBenchmarks.AddBuildings(mixed);
            features = new(mixed.ToArray());
        }
        VectorStyleAssets styleAssets = VectorStyleAssets.CreateForTest(
            MapStyle.Road,
            styleJson,
            "{}"u8.ToArray(),
            [0, 0, 0, 0],
            1,
            1);
        return new VectorTileBenchmarkFixture(
            id,
            encoded,
            features,
            styleAssets);
    }

    private static byte[] CreateStyle(VectorTileFeatureCollection features, bool solidFillsOnly,
        bool zoomDependentBackground, bool buildings)
    {
        StringBuilder layers = new();
        int order = 0;
        foreach (IGrouping<string, VectorTileFeature> sourceLayer in
            features.Features.GroupBy(
                feature => feature.SourceLayer,
                StringComparer.Ordinal))
        {
            string encodedName = JsonSerializer.Serialize(sourceLayer.Key);
            if (sourceLayer.Any(feature =>
                feature.GeometryType is
                    VectorTileGeometryType.Polygon or
                    VectorTileGeometryType.MultiPolygon))
            {
                AppendSeparator(layers);
                layers.Append(
                    $"{{\"id\":\"fill-{order++}\",\"type\":\"fill\"," +
                    $"\"source\":\"microsoft.base\",\"source-layer\":{encodedName}," +
                    "\"paint\":{" + (solidFillsOnly ? "\"fill-antialias\":false," : "") +
                    "\"fill-color\":\"#739b68\",\"fill-opacity\":0.65}}");
            }
            if (!solidFillsOnly && sourceLayer.Any(feature =>
                feature.GeometryType is
                    VectorTileGeometryType.LineString or
                    VectorTileGeometryType.MultiLineString))
            {
                AppendSeparator(layers);
                layers.Append(
                    $"{{\"id\":\"line-{order++}\",\"type\":\"line\"," +
                    $"\"source\":\"microsoft.base\",\"source-layer\":{encodedName}," +
                    "\"paint\":{\"line-color\":\"#375a7f\",\"line-width\":2}}");
            }
        }

        if (buildings)
        {
            AppendSeparator(layers);
            layers.Append("""
                {"id":"buildings","source":"microsoft.base","source-layer":"building",
                 "type":"fill-extrusion","paint":{"fill-extrusion-color":"#c7bda9","fill-extrusion-height":50}}
                """);
        }
        // Identical pixels, but the control must reevaluate its background at each zoom.
        string opacity = zoomDependentBackground ? """["interpolate",["linear"],["zoom"],0,1,24,1]""" : "1";
        return Encoding.UTF8.GetBytes(
            $$"""
            {
              "version": 8,
              "sources": {
                "microsoft.base": {
                  "type": "vector",
                  "url": "https://atlas.microsoft.com/map/tile?tilesetId=microsoft.base"
                }
              },
              "layers": [
                {
                  "id": "background",
                  "type": "background",
                  "paint": { "background-color": "#eef1f4", "background-opacity": {{opacity}} }
                }{{(layers.Length == 0 ? string.Empty : ",")}}
                {{layers}}
              ]
            }
            """);
    }

    private static void AppendSeparator(StringBuilder builder)
    {
        if (builder.Length != 0)
        {
            builder.Append(',');
        }
    }
}
