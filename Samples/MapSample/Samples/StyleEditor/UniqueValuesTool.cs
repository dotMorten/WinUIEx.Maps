using Microsoft.Extensions.AI;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using WinUIEx.Maps.Extras;

namespace MapSample.Samples.StyleEditor;

internal sealed class UniqueValuesTool(StyleDocument document, IVectorStyleSource[] sources,
    CancellationToken turn) : AIFunction
{
    public override string Name => "get_unique_values";
    public override string Description => "Get distinct strings for one source-layer and field in the active files. Omit after initially, then pass nextAfter.";
    public override JsonElement JsonSchema { get; } = JsonElement.Parse("""
        {"type":"object","properties":{"layer":{"type":"string"},"field":{"type":"string"},"after":{"type":"string"}},
        "required":["layer","field"],"additionalProperties":false}
        """);
    public override IReadOnlyDictionary<string, object?> AdditionalProperties { get; } =
        new Dictionary<string, object?> { ["skip_permission"] = true };

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        string? Get(string key) => arguments.TryGetValue(key, out var value) ? value?.ToString() : null;
        string? layer = Get("layer"), field = Get("field"), after = Get("after");
        if (layer is null || field is null || !document.Fields(layer).Contains(field))
            return "Choose an exact source-layer and field from the supplied schema.";
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(turn, cancellationToken);
        return await Task.Run(() => ReadPage(layer, field, after, linked.Token), linked.Token);
    }

    private string ReadPage(string layer, string field, string? after, CancellationToken token)
    {
        const int limit = IVectorStyleSource.PageSize;
        var values = new SortedSet<string>(StringComparer.Ordinal);
        bool more = false;
        foreach (var source in sources)
        {
            if (!source.StyleLayers.Any(s => s.Layer == layer && s.Fields.Contains(field)))
                continue;
            var page = source.GetUniqueValues(layer, field, after, token);
            values.UnionWith(page.Values);
            more |= page.NextAfter is not null;
        }
        var result = new JsonArray(values.Take(limit).Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());
        return new JsonObject
        {
            ["values"] = result,
            ["nextAfter"] = (more || values.Count > limit) && result.Count > 0 ? result[^1]?.GetValue<string>() : null,
        }.ToJsonString();
    }
}
