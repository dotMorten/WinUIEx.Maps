using System.Text.Json.Nodes;

namespace WinUIEx.Maps.Extras;

/// <summary>Builds a Style Spec version 8 document with layers drawn in declaration order.</summary>
public sealed class VectorStyleBuilder
{
    private readonly JsonArray _layers = new();
    private readonly JsonObject _style;

    /// <summary>Starts a style with no layers.</summary>
    public VectorStyleBuilder() => _style = new JsonObject { ["version"] = 8, ["layers"] = _layers };

    /// <summary>Adds a solid polygon fill using the source-layer name as the style layer ID.</summary>
    public VectorStyleBuilder Fill(string source, string color)
    {
        var layer = AddLayer(source, source, "fill", 0, null);
        layer["paint"] = new JsonObject { ["fill-color"] = color };
        return this;
    }

    /// <summary>Adds a line layer with constant or expression-based color and width, optional filtering and dash pattern.</summary>
    public VectorStyleBuilder Line(string id, string source, JsonNode color, JsonNode width,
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

    /// <summary>Adds repeated text labels that follow lines, with a halo and spacing in pixels.</summary>
    public VectorStyleBuilder LineLabel(string id, string source, JsonNode text, string color,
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

    /// <summary>Serializes the current style and its ordered layers to JSON.</summary>
    public string Build() => _style.ToJsonString();

    /// <summary>Creates an expression that reads a feature property.</summary>
    public static JsonArray Get(string field) => new("get", field);
    /// <summary>Creates a filter comparing a property against the empty string.</summary>
    public static JsonArray HasText(string field) => new("!=", field, "");
    /// <summary>Creates a filter accepting any of the specified property values.</summary>
    public static JsonArray In(string field, params string[] values) => new(["in", field, .. values]);
    /// <summary>Creates a filter excluding the specified property values.</summary>
    public static JsonArray NotIn(string field, params string[] values) => new(["!in", field, .. values]);
    /// <summary>Creates a filter requiring every supplied filter to match.</summary>
    public static JsonArray All(params JsonArray[] filters) => new(["all", .. filters]);
    /// <summary>Creates an expression joining literal text and expression results.</summary>
    public static JsonArray Concat(params JsonNode[] parts) => new(["concat", .. parts]);

    /// <summary>Maps a feature property to a result by key, using the fallback when no key matches.</summary>
    public static JsonArray Match(string field, JsonNode fallback, params (string Key, JsonNode Value)[] cases)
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

    /// <summary>Creates an expression that interpolates linearly between stops supplied in increasing zoom order.</summary>
    public static JsonArray Zoom(params (double Level, JsonNode Value)[] stops)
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
