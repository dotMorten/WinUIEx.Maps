using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using WinUIEx.Maps.Extras;

namespace MapSample.Samples.StyleEditor;

internal sealed class StyleDocument
{
    internal const int MaxBytes = 4 * 1024 * 1024;
    private readonly Dictionary<string, HashSet<string>> _fields = new(StringComparer.Ordinal);
    internal JsonObject Original { get; }

    internal StyleDocument(string text)
    {
        Original = Parse(text);
        if (Original["layers"] is not JsonArray layers)
            throw new InvalidDataException("Expected a layers array.");
        foreach (var layer in layers.OfType<JsonObject>())
        {
            if (layer["source-layer"]?.GetValue<string>() is not string source)
                continue;
            if (!_fields.TryGetValue(source, out var names))
                _fields[source] = names = new(StringComparer.Ordinal);
            CollectFields(layer, names);
        }
        Validate(Original);
    }

    internal static JsonObject Parse(string json) =>
        JsonNode.Parse(json) as JsonObject ?? throw new InvalidDataException("Expected a JSON style object.");

    internal static JsonObject Patch(JsonObject original, string? changes)
    {
        if (changes is null || JsonNode.Parse(changes) is not JsonArray { Count: > 0 } edits)
            throw new InvalidDataException("Supply a JSON array of layer changes.");
        var draft = original.DeepClone().AsObject();
        var layers = draft["layers"]!.AsArray().OfType<JsonObject>().ToDictionary(l => l["id"]!.GetValue<string>());
        foreach (var edit in edits)
        {
            if (edit is not JsonObject patch || patch["id"]?.GetValue<string>() is not string id ||
                !layers.TryGetValue(id, out var layer))
                throw new InvalidDataException("Each change must identify an existing layer by id.");
            foreach (var (key, value) in patch)
            {
                if (key == "id")
                    continue;
                if (key is "paint" or "layout" && value is JsonObject properties)
                {
                    layer[key] ??= new JsonObject();
                    foreach (var property in properties)
                        Set(layer[key]!.AsObject(), property.Key, property.Value);
                }
                else if (key is "minzoom" or "maxzoom" or "filter")
                    Set(layer, key, value);
                else
                    throw new InvalidDataException($"Cannot patch '{key}'.");
            }
        }
        return draft;

        static void Set(JsonObject target, string key, JsonNode? value)
        {
            if (value is null)
                target.Remove(key);
            else
                target[key] = value.DeepClone();
        }
    }

    internal string[] Fields(string? source) =>
        source is not null && _fields.TryGetValue(source, out var names) ? [.. names.Order()] : [];

    internal void AddFields(IVectorStyleSource[] sources)
    {
        foreach (var source in sources)
        foreach (var (layer, fields) in source.StyleLayers)
        {
            if (!_fields.TryGetValue(layer, out var names))
                _fields[layer] = names = new(StringComparer.Ordinal);
            names.UnionWith(fields);
        }
    }

    internal string Schema() => new JsonObject(_fields.Select(pair =>
        new KeyValuePair<string, JsonNode?>(pair.Key, new JsonArray(pair.Value.Select(name =>
            (JsonNode)JsonValue.Create(name)!).ToArray())))).ToJsonString();

    private static void CollectFields(JsonNode? node, HashSet<string> fields)
    {
        if (node is JsonObject obj)
        {
            foreach (var property in obj)
                CollectFields(property.Value, fields);
        }
        else if (node is JsonArray array)
        {
            if (array.Count >= 2 && array[0]?.ToString() is "get" or "has" or "!has" or "==" or "!=" or "in" or "!in" &&
                array[1] is JsonValue name && name.TryGetValue<string>(out var field) && !field.StartsWith('$'))
                fields.Add(field);
            foreach (var child in array)
                CollectFields(child, fields);
        }
        else if (node is JsonValue value && value.TryGetValue<string>(out var text) &&
            text.Length > 2 && text.StartsWith('{') && text.EndsWith('}'))
            fields.Add(text[1..^1]);
    }

    internal void Validate(JsonObject candidate)
    {
        if (candidate["version"]?.GetValue<int>() != 8)
            throw new InvalidDataException("Expected a Style Spec v8 document.");
        if (Encoding.UTF8.GetByteCount(candidate.ToJsonString()) > MaxBytes)
            throw new InvalidDataException("Styles are limited to 4 MiB.");
        foreach (string key in new[] { "sources", "glyphs", "sprite" })
            if (!JsonNode.DeepEquals(Original[key], candidate[key]))
                throw new InvalidDataException($"Keep the dataset's original '{key}' resources.");
        if (candidate["layers"] is not JsonArray { Count: > 0 } layers)
            throw new InvalidDataException("Expected a nonempty layers array.");
        HashSet<string> ids = new(StringComparer.Ordinal);
        foreach (var entry in layers)
        {
            if (entry is not JsonObject layer || layer["id"]?.GetValue<string>() is not string id ||
                string.IsNullOrWhiteSpace(id) || !ids.Add(id))
                throw new InvalidDataException("Every layer needs a unique, nonempty string ID.");
            if (string.IsNullOrWhiteSpace(layer["type"]?.GetValue<string>()))
                throw new InvalidDataException($"{id}: expected a layer type.");
            if (layer["source-layer"] is { } source && !_fields.ContainsKey(source.GetValue<string>()))
                throw new InvalidDataException($"{id}: unknown source-layer '{source}'.");
            double min = layer["minzoom"]?.GetValue<double>() ?? 0;
            double max = layer["maxzoom"]?.GetValue<double>() ?? 24;
            if (min < 0 || max > 24 || min >= max)
                throw new InvalidDataException($"{id}: zoom bounds must satisfy 0 <= minimum < maximum <= 24.");
            if (layer["layout"] is not (null or JsonObject) || layer["paint"] is not (null or JsonObject))
                throw new InvalidDataException($"{id}: paint and layout must be objects.");
            if (layer["paint"] is JsonObject paint)
            {
                foreach (var (key, node) in paint)
                {
                    if (node is not JsonValue literal)
                        continue;
                    if (key.EndsWith("-color", StringComparison.Ordinal) &&
                        (!literal.TryGetValue<string>(out var color) || !TryColor(color, out _)))
                        throw new InvalidDataException($"{id}: invalid {key}.");
                    if (key.EndsWith("-opacity", StringComparison.Ordinal) &&
                        (!literal.TryGetValue<double>(out var opacity) || opacity is < 0 or > 1))
                        throw new InvalidDataException($"{id}: {key} must be between 0 and 1.");
                }
            }
        }
    }

    internal static bool TryColor(string text, out Windows.UI.Color color)
    {
        color = default;
        if (text.StartsWith('#'))
        {
            string hex = text[1..];
            if (hex.Length is 3 or 4)
                hex = string.Concat(hex.Select(c => new string(c, 2)));
            if (hex.Length == 6)
                hex += "FF";
            if (hex.Length != 8 || !uint.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint rgba))
                return false;
            color = Windows.UI.Color.FromArgb((byte)rgba, (byte)(rgba >> 24), (byte)(rgba >> 16), (byte)(rgba >> 8));
            return true;
        }
        int start = text.IndexOf('(');
        if (start < 0 || !text.EndsWith(')'))
        {
            var named = System.Drawing.Color.FromName(text);
            if (!named.IsKnownColor || named.IsSystemColor)
                return false;
            color = Windows.UI.Color.FromArgb(named.A, named.R, named.G, named.B);
            return true;
        }
        string function = text[..start].ToLowerInvariant();
        string[] parts = text[(start + 1)..^1].Split(',', StringSplitOptions.TrimEntries);
        if (function is not ("rgb" or "rgba" or "hsl" or "hsla") ||
            parts.Length != (function.EndsWith('a') ? 4 : 3))
            return false;
        bool hsl = function.StartsWith('h');
        Span<double> values = stackalloc double[4] { 0, 0, 0, 1 };
        for (int i = 0; i < parts.Length; i++)
        {
            bool percent = hsl && i is 1 or 2;
            if (percent != parts[i].EndsWith('%') ||
                !double.TryParse(percent ? parts[i][..^1] : parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out double n) ||
                !double.IsFinite(n))
                return false;
            values[i] = n / (percent ? 100 : i == 3 || hsl ? 1 : 255);
            if ((!hsl || i != 0) && values[i] is < 0 or > 1)
                return false;
        }
        static byte Channel(double c) => (byte)Math.Round(Math.Clamp(c, 0, 1) * 255);
        double hue = ((values[0] % 360) + 360) % 360 / 30, lightness = values[2];
        double amplitude = values[1] * Math.Min(lightness, 1 - lightness);
        byte Hsl(double offset)
        {
            double k = (offset + hue) % 12;
            return Channel(lightness - amplitude * Math.Clamp(Math.Min(k - 3, 9 - k), -1, 1));
        }
        color = hsl ? Windows.UI.Color.FromArgb(Channel(values[3]), Hsl(0), Hsl(8), Hsl(4))
            : Windows.UI.Color.FromArgb(Channel(values[3]), Channel(values[0]), Channel(values[1]), Channel(values[2]));
        return true;
    }
}
