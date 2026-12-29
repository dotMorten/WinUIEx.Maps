using System.Numerics;
using System.Text.Json;

namespace WinUIEx.Maps.Rendering;

internal sealed class VectorStyleState
{
    private readonly JsonElement _document;
    private readonly Dictionary<(int Order, bool Outline), Vector4> _colors;
    private Dictionary<int, VectorCircleStyleLayer>? _circles;
    private Dictionary<int, VectorIconStyleLayer>? _icons;
    private static long _nextSymbolRevision;
    internal long SymbolRevision { get; private set; }
    internal int ChangedColorCount { get; private set; }

    private VectorStyleState(JsonElement document, VectorStyleState? previous)
    {
        _document = document;
        _colors = previous is null ? [] : new(previous._colors);
        _circles = previous?._circles is { } circles ? new(circles) : null;
        _icons = previous?._icons is { } icons ? new(icons) : null;
        SymbolRevision = previous?.SymbolRevision ?? 0;
    }

    internal VectorCircleStyleLayer Resolve(VectorCircleStyleLayer layer) =>
        _circles?.GetValueOrDefault(layer.Order) ?? layer;

    internal VectorIconStyleLayer Resolve(VectorIconStyleLayer layer) =>
        _icons?.GetValueOrDefault(layer.Order) ?? layer;

    // Preserve the batch's combined feature opacity, layer opacity and fade.
    internal Vector4 Resolve(int order, bool outline, Vector4 color) =>
        _colors.TryGetValue((order, outline), out var rgb) ? rgb * color.W : color;

    // The first edit materializes the acquisition's style. Later edits compare only
    // against the current document, never against a chain of earlier revisions.
    internal static VectorStyleState? Reconcile(string original, string updated, VectorStyleState? current = null)
    {
        try
        {
            JsonDocumentOptions options = new() { AllowDuplicateProperties = false };
            var a = current?._document ?? JsonElement.Parse(original, options);
            var b = JsonElement.Parse(updated, options);
            return Reconcile(a, b, current, groundOnly: false);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            // Leave invalid or unsupported input to the normal worker-side style parser.
            return null;
        }
    }

    internal static VectorStyleState? ReconcileGround(JsonElement previous, JsonElement updated, VectorStyleState? current) =>
        Reconcile(previous, updated, current, groundOnly: true);

    private static VectorStyleState? Reconcile(JsonElement a, JsonElement b, VectorStyleState? current, bool groundOnly)
    {
        if (a.ValueKind != JsonValueKind.Object || b.ValueKind != JsonValueKind.Object ||
            !(groundOnly ? SameProperty(a, b, "sources") : SameExcept(a, b, "layers")) ||
            !a.TryGetProperty("layers", out var layers) || layers.ValueKind != JsonValueKind.Array ||
            !b.TryGetProperty("layers", out var next) || next.ValueKind != JsonValueKind.Array ||
            layers.GetArrayLength() != next.GetArrayLength())
            return null;
        var updatedLayers = next.EnumerateArray();
        VectorStyleState? changes = null;
        int order = -1;
        foreach (var layer in layers.EnumerateArray())
        {
            order++;
            updatedLayers.MoveNext();
            var replacement = updatedLayers.Current;
            if (groundOnly)
            {
                // Symbols are always prepared with the new provider's own atlases.
                if (IsSymbol(layer) && IsSymbol(replacement))
                    continue;
                if (IsSymbol(layer) || IsSymbol(replacement) ||
                    layer.GetProperty("type").ValueEquals("fill-extrusion") ||
                    (layer.TryGetProperty("paint", out var paint) && paint.ValueKind == JsonValueKind.Object &&
                     (paint.TryGetProperty("fill-pattern", out _) || paint.TryGetProperty("line-pattern", out _))))
                    return null;
            }
            if (JsonElement.DeepEquals(layer, replacement))
                continue;
            changes ??= new(groundOnly ? default : b, current);
            if (!changes.UpdateLayer(order, layer, replacement))
                return null;
        }
        return changes ?? current ?? new(groundOnly ? default : b, null);

        static bool IsSymbol(JsonElement layer)
        {
            var type = layer.GetProperty("type");
            return type.ValueEquals("symbol") || type.ValueEquals("circle");
        }

        static bool SameProperty(JsonElement a, JsonElement b, string name) =>
            a.TryGetProperty(name, out var value)
                ? b.TryGetProperty(name, out var other) && JsonElement.DeepEquals(value, other)
                : !b.TryGetProperty(name, out _);
    }

    private bool UpdateLayer(int order, JsonElement layer, JsonElement replacement)
    {
        if (layer.ValueKind != JsonValueKind.Object ||
            !layer.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String)
            return false;
        if (type.ValueEquals("symbol"))
        {
            if (!SameExcept(layer, replacement, "layout") ||
                !layer.TryGetProperty("layout", out var layout) ||
                !replacement.TryGetProperty("layout", out var updatedLayout) ||
                !SameExcept(layout, updatedLayout, "icon-image") ||
                !layout.TryGetProperty("icon-image", out _) ||
                VectorStyle.TryParseLayer(layer, layout, null, order, out _) != VectorStyleLayerParseResult.Parsed ||
                VectorStyle.TryParseLayer(replacement, updatedLayout, null, order, out var icon) != VectorStyleLayerParseResult.Parsed)
                return false;
            (_icons ??= [])[order] = icon!;
            SymbolRevision = Interlocked.Increment(ref _nextSymbolRevision);
            return true;
        }
        if (!SameExcept(layer, replacement, "paint") ||
            !layer.TryGetProperty("paint", out var paint) || paint.ValueKind != JsonValueKind.Object ||
            !replacement.TryGetProperty("paint", out var next) || next.ValueKind != JsonValueKind.Object)
            return false;
        if (type.ValueEquals("circle"))
        {
            // The original layer must already have prepared the shared circle texture.
            if (VectorStyle.TryParseCircleLayer(layer, null, order, out _) != VectorStyleLayerParseResult.Parsed ||
                VectorStyle.TryParseCircleLayer(replacement, null, order, out var circle) != VectorStyleLayerParseResult.Parsed)
                return false;
            (_circles ??= [])[order] = circle!;
            SymbolRevision = Interlocked.Increment(ref _nextSymbolRevision);
            return true;
        }
        if (type.ValueEquals("line"))
            return !paint.TryGetProperty("line-gradient", out _) && !paint.TryGetProperty("line-pattern", out _) &&
                SameExcept(paint, next, "line-color") && CompareColor(order, false, paint, next, "line-color");
        if (type.ValueEquals("background"))
            return !paint.TryGetProperty("background-pattern", out _) &&
                SameExcept(paint, next, "background-color") && CompareColor(order, false, paint, next, "background-color");
        if (!type.ValueEquals("fill") || paint.TryGetProperty("fill-pattern", out _) ||
            !SameExcept(paint, next, "fill-color", "fill-outline-color") ||
            !CompareColor(order, false, paint, next, "fill-color"))
            return false;
        if (paint.TryGetProperty("fill-outline-color", out var outline))
            return outline.ValueKind == JsonValueKind.String &&
                CompareColor(order, true, paint, next, "fill-outline-color");
        if (_colors.TryGetValue((order, false), out var color))
        {
            _colors[(order, true)] = color;
            ChangedColorCount++;
        }
        return true;
    }

    private bool CompareColor(int order, bool outline, JsonElement paint, JsonElement next, string name)
    {
        if (!paint.TryGetProperty(name, out var a) || JsonElement.DeepEquals(a, next.GetProperty(name)))
            return true;
        var b = next.GetProperty(name);
        if (a.ValueKind != JsonValueKind.String || b.ValueKind != JsonValueKind.String ||
            !VectorTextStyleLayer.TryParseColor(VectorStyleValue.FromString(a.GetString()!), out var oldColor) ||
            !VectorTextStyleLayer.TryParseColor(VectorStyleValue.FromString(b.GetString()!), out var newColor) ||
            oldColor.W != newColor.W || newColor.W <= 0)
            return false;
        _colors[(order, outline)] = newColor / newColor.W;
        ChangedColorCount++;
        return true;
    }

    private static bool SameExcept(JsonElement a, JsonElement b, string first, string? second = null)
    {
        if (a.ValueKind != JsonValueKind.Object || b.ValueKind != JsonValueKind.Object ||
            a.GetPropertyCount() != b.GetPropertyCount())
            return false;
        foreach (var property in a.EnumerateObject())
        {
            if (!b.TryGetProperty(property.Name, out var other) ||
                (!property.NameEquals(first) && (second is null || !property.NameEquals(second)) &&
                 !JsonElement.DeepEquals(property.Value, other)))
                return false;
        }
        return true;
    }
}
