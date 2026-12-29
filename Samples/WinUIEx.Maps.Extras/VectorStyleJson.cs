using System.Text.Json;

namespace WinUIEx.Maps.Extras;

internal static class VectorStyleJson
{
    internal static void Validate(string styleJson)
    {
        using var document = JsonDocument.Parse(styleJson, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number ||
            !version.TryGetInt32(out int number) || number != 8 ||
            !root.TryGetProperty("layers", out var layers) || layers.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Expected a Style Spec v8 document with a layers array.");

        HashSet<string> ids = new(StringComparer.Ordinal);
        foreach (var layer in layers.EnumerateArray())
        {
            if (layer.ValueKind != JsonValueKind.Object ||
                (layer.TryGetProperty("id", out var id) && (id.ValueKind != JsonValueKind.String ||
                 string.IsNullOrWhiteSpace(id.GetString()) || !ids.Add(id.GetString()!))) ||
                !layer.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(type.GetString()))
                throw new InvalidDataException("Style layers need a type and any supplied IDs must be unique.");
            if ((layer.TryGetProperty("paint", out var paint) && paint.ValueKind != JsonValueKind.Object) ||
                (layer.TryGetProperty("layout", out var layout) && layout.ValueKind != JsonValueKind.Object))
                throw new InvalidDataException("Style layer paint and layout must be objects.");
        }
    }
}
