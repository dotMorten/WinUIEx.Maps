using System.Text.Json.Nodes;

namespace MapSample.Samples.Maps;

// The subset of Style Spec used by the sample. Layers are drawn in declaration order.
internal sealed class VectorStyleBuilder
{
    private readonly JsonArray _layers = new();
    private readonly JsonObject _style;

    internal VectorStyleBuilder() => _style = new JsonObject { ["version"] = 8, ["layers"] = _layers };

    internal VectorStyleBuilder Fill(string source, string color)
    {
        var layer = AddLayer(source, source, "fill", 0, null);
        layer["paint"] = new JsonObject { ["fill-color"] = color };
        return this;
    }

    internal VectorStyleBuilder Line(string id, string source, JsonNode color, JsonNode width,
        int minZoom = 0, JsonArray? filter = null, double[]? dash = null,
        bool roundJoin = false, bool roundCap = false)
    {
        var layer = AddLayer(id, source, "line", minZoom, filter);
        var paint = new JsonObject { ["line-color"] = color, ["line-width"] = width };
        if (dash is not null)
        {
            var pattern = new JsonArray();
            foreach (double length in dash)
                pattern.Add((JsonNode)length);
            paint["line-dasharray"] = pattern;
        }
        if (roundJoin || roundCap)
        {
            var layout = new JsonObject();
            if (roundJoin)
                layout["line-join"] = "round";
            if (roundCap)
                layout["line-cap"] = "round";
            layer["layout"] = layout;
        }
        layer["paint"] = paint;
        return this;
    }

    internal VectorStyleBuilder LineLabel(string id, string source, JsonNode text, string color,
        string halo, double haloWidth, double size, double spacing, int minZoom, JsonArray? filter = null)
    {
        var layer = AddLayer(id, source, "symbol", minZoom, filter);
        layer["layout"] = new JsonObject
        {
            ["symbol-placement"] = "line",
            ["symbol-spacing"] = spacing,
            ["text-field"] = text,
            ["text-font"] = new JsonArray("Segoe UI"),
            ["text-size"] = size,
        };
        layer["paint"] = new JsonObject
        {
            ["text-color"] = color,
            ["text-halo-color"] = halo,
            ["text-halo-width"] = haloWidth,
        };
        return this;
    }

    private JsonObject AddLayer(string id, string source, string type, int minZoom, JsonArray? filter)
    {
        var layer = new JsonObject { ["id"] = id, ["type"] = type, ["source-layer"] = source };
        if (minZoom > 0)
            layer["minzoom"] = minZoom;
        if (filter is not null)
            layer["filter"] = filter;
        _layers.Add((JsonNode)layer);
        return layer;
    }

    internal string Build() => _style.ToJsonString();

    internal static JsonArray Get(string field) => new("get", field);
    internal static JsonArray HasText(string field) => new("!=", field, "");
    internal static JsonArray In(string field, params string[] values) => new(["in", field, .. values]);
    internal static JsonArray NotIn(string field, params string[] values) => new(["!in", field, .. values]);
    internal static JsonArray All(params JsonArray[] filters) => new(["all", .. filters]);
    internal static JsonArray Concat(params JsonNode[] parts) => new(["concat", .. parts]);

    internal static JsonArray Match(string field, JsonNode fallback, params (string Key, JsonNode Value)[] cases)
    {
        var expression = new JsonArray("match", Get(field));
        foreach (var (key, value) in cases)
        {
            expression.Add((JsonNode)key);
            expression.Add(value);
        }
        expression.Add(fallback);
        return expression;
    }

    internal static JsonArray Zoom(params (double Level, JsonNode Value)[] stops)
    {
        var expression = new JsonArray("interpolate", new JsonArray("linear"), new JsonArray("zoom"));
        foreach (var (level, value) in stops)
        {
            expression.Add((JsonNode)level);
            expression.Add(value);
        }
        return expression;
    }
}
