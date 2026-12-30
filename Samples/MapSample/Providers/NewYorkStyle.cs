using System.Text.Json.Nodes;
using static WinUIEx.Maps.Extras.VectorStyleBuilder;

namespace MapSample.Providers;

// Liberty-inspired cartography for BBBike's OSM tags and Shortbread source layers.
internal static class NewYorkStyle
{
    internal static readonly string GeoPackage = Build(false);
    internal static readonly string Shortbread = Build(true);

    private static string Build(bool shortbread)
    {
        var layers = new JsonArray();
        string roads = shortbread ? "streets" : "lines";
        string kind = shortbread ? "kind" : "highway";
        Fill("residential", "#e5e0dc", 0.7, "landuse", "residential", "commercial", "retail");
        Fill("industrial", "#e6e1e8", 0.7, "landuse", "industrial", "landfill", "quarry");
        Fill("farmland", "#eee8d5", 0.6, "landuse", "farmland", "farmyard");
        Fill("wood", "#a5d48d", 0.4, "landuse", "forest", "wood");
        Fill("grass", "#b0d59a", 0.3, "landuse", "grass", "meadow", "grassland");
        Fill("park", "#d8e8c8", 0.7, "leisure", "park", "garden", "recreation_ground");
        Fill("protected", "#d8e8c8", 0.15, "boundary", "protected_area", "national_park");
        Fill("cemetery", "#d6e1bd", 1, "landuse", "cemetery");
        Fill("hospital", "#ffddee", 1, "amenity", "hospital", "clinic");
        Fill("school", "#eceecc", 1, "amenity", "school", "college", "university", "kindergarten");
        Fill("pitch", "#dee3cd", 1, "leisure", "pitch", "playground", "stadium", "sports_centre");
        Fill("sand", "#f7efc3", 1, "natural", "beach", "sand");
        Fill("wetland", "#c8dfd5", 0.7, "natural", "wetland");
        if (shortbread)
        {
            Add("ocean", "ocean", "fill", new() { ["fill-color"] = "#9ebdff" });
            Add("water", "water_polygons", "fill", new() { ["fill-color"] = "#9ebdff" });
            Add("squares", "street_polygons", "fill", new() { ["fill-color"] = "#ffffff" });
        }
        else
        {
            Fill("forest", "#a5d48d", 0.4, "natural", "wood");
            Fill("scrub", "#b0d59a", 0.3, "natural", "heath", "scrub", "grassland");
            Fill("recreation", "#d8e8c8", 0.7, "landuse", "recreation_ground");
            Fill("graveyard", "#d6e1bd", 1, "amenity", "grave_yard");
            Fill("water", "#9ebdff", 1, "natural", "water", "bay");
            Fill("reservoir", "#9ebdff", 1, "landuse", "reservoir", "basin");
        }
        Fill("aeroway", "#e5e4e0", 0.7, "aeroway", "aerodrome", "apron", "helipad");
        Fill("parking", "#eeece8", 1, "amenity", "parking");
        Line("waterways", shortbread ? "water_lines" : "lines", "#a0c8f0", Zoom((8, 0.5), (13, 1), (20, 6)),
            shortbread ? null : HasText("waterway"));
        Line("railways", roads, "#bbbbbb", Zoom((12, 0.5), (20, 2)),
            In(shortbread ? "kind" : "railway", "rail", "light_rail", "tram", "narrow_gauge"));
        // Dense sidewalk networks are much cheaper as thin strokes than individual dashes.
        Line("paths", roads, "#ffffff", Width((14, 0.5), (20, 4)),
            In(kind, "path", "footway", "pedestrian", "steps", "cycleway", "bridleway"), 14);
        foreach (bool casing in new[] { true, false })
        {
            string suffix = casing ? ".casing" : ".fill";
            string minor = casing ? "#cfcdca" : "#ffffff";
            string major = casing ? "#e9ac77" : "#ffeeaa";
            Line("service" + suffix, roads, minor, casing ? Width((15, 1), (16, 4), (20, 11)) : Width((15.5, 0), (16, 2), (20, 7.5)),
                In(kind, "service", "track"), minZoom: 15);
            Line("minor" + suffix, roads, minor, casing ? Width((12, 0.5), (13, 1), (14, 4), (20, 20)) : Width((13.5, 0), (14, 2.5), (20, 18)),
                In(kind, "residential", "living_street", "unclassified", "unknown", "road"), minZoom: 12);
            Line("secondary" + suffix, roads, major, casing ? Width((8, 1.5), (20, 17)) : Width((6.5, 0), (8, 0.5), (20, 13)),
                In(kind, "tertiary", "tertiary_link", "secondary", "secondary_link"));
            Line("primary" + suffix, roads, major, MainRoad(casing), In(kind, "primary", "primary_link", "trunk", "trunk_link"));
            Line("motorway" + suffix, roads, casing ? "#e9ac77" : "#ffcc88", MainRoad(casing), In(kind, "motorway", "motorway_link"));
        }
        if (shortbread)
            Add("building", "buildings", "fill", new() { ["fill-color"] = "#dcdad6" });
        else
            Add("building", "multipolygons", "fill-extrusion", new()
            {
                ["fill-extrusion-color"] = "#dcdad6",
                ["fill-extrusion-height"] = new JsonArray("to-number", new JsonArray("get", "height"), 9),
            }, NotIn("building", "", "no"));
        Add("street-names", shortbread ? "street_labels" : "lines", "symbol",
            new() { ["text-color"] = "#765d4b", ["text-halo-color"] = "#ffffff", ["text-halo-width"] = 1.5 },
            All(HasText("name"), In(kind, "residential", "unclassified", "tertiary", "secondary", "primary", "trunk", "motorway")),
            new()
            {
                ["symbol-placement"] = "line", ["symbol-spacing"] = 350, ["text-field"] = "{name}",
                ["text-font"] = new JsonArray("Segoe UI"), ["text-size"] = Zoom((12, 10), (16, 12), (20, 14)),
            }, 12);
        return new JsonObject { ["version"] = 8, ["layers"] = layers }.ToJsonString();

        static JsonArray MainRoad(bool casing) => casing
            ? Width((5, 0.4), (6, 0.7), (7, 1.75), (20, 22)) : Width((5, 0), (7, 1), (20, 18));

        static JsonArray Width(params (double Level, JsonNode Value)[] stops)
        {
            var expression = Zoom(stops);
            expression[1] = new JsonArray("exponential", 1.2);
            return expression;
        }

        void Fill(string id, string color, double opacity, string field, params string[] values)
        {
            string source = !shortbread ? "multipolygons" : field == "amenity" ? "sites" : "land";
            Add(id, source, "fill", new() { ["fill-color"] = color, ["fill-opacity"] = opacity },
                In(shortbread ? "kind" : field, values));
        }

        void Line(string id, string source, string color, JsonArray width, JsonArray? filter = null, int minZoom = 0)
        {
            var paint = new JsonObject { ["line-color"] = color, ["line-width"] = width };
            Add(id, source, "line", paint, filter, new() { ["line-join"] = "bevel" }, minZoom);
        }

        void Add(string id, string source, string type, JsonObject paint, JsonArray? filter = null, JsonObject? layout = null, int minZoom = 0)
        {
            var layer = new JsonObject { ["id"] = id, ["source-layer"] = source, ["type"] = type, ["paint"] = paint };
            // MSAA covers the edges. Implicit one-pixel outlines would force the entire
            // solid fill batch to be tessellated again at every fractional zoom.
            if (type == "fill")
                paint["fill-antialias"] = false;
            if (minZoom > 0)
                layer["minzoom"] = minZoom;
            if (filter is not null)
                layer["filter"] = filter;
            if (layout is not null)
                layer["layout"] = layout;
            layers.Add((JsonNode)layer);
        }
    }
}
