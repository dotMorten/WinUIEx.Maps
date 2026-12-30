using System.Collections.Immutable;
using System.Text.Json;

namespace WinUIEx.Maps.Extras;

/// <summary>Displays a selected raster table or styled vector features from one or more GeoPackages.</summary>
/// <remarks>
/// <para>Open and select tables on a worker thread, then create layers on the UI thread. A source
/// with both imagery and features can back two layers with independent visibility and opacity:</para>
/// <code language="csharp">
/// var source = await Task.Run(() => catalog.SelectTables(
///     [new("roads")], rasterTable: "imagery", token: token), token);
/// var style = new VectorStyleBuilder().Line("roads", "roads", "#675c50", 2).Build();
/// Map.Layers.Add(new GeoPackageLayer(source));
/// Map.Layers.Add(new GeoPackageLayer(source, style));
/// </code>
/// <para>For a vector mosaic, supply tight bounds for each file to avoid unnecessary reads.
/// At low zooms, <c>overviewAtZoom</c> can return a pre-opened generalized package or
/// <see langword="null"/> for normal detail. Reuse the packages across requests. The callback
/// runs concurrently on workers and must not access XAML.</para>
/// <para>For fill-only features, the layer simplifies large single-ring polygons at half a source
/// pixel and clips them to a buffered tile before tessellation. Holes, potential extrusions,
/// translated fills and sources also used for lines or labels bypass this optimization. Ambiguous cuts retain the
/// uncut ring. When every fill and extrusion uses a literal string <c>in</c> or <c>!in</c> filter, polygons
/// matching no rule skip tessellation. These optimizations affect rendering only, not original
/// feature lookup or <see cref="GeoPackageSource.ReadTileFeatures"/>.</para>
/// </remarks>
public sealed class GeoPackageLayer : TileLayerBase
{
    private readonly Func<TileRequest, CancellationToken, ValueTask>? _readTile;
    private readonly VectorFeatureMosaic? _mosaic;
    private readonly Func<FeatureRequest, CancellationToken, ValueTask>? _readFeatures;
    private string? _style;

    /// <summary>Creates an image layer using the selected raster table's Web Mercator grid and zoom levels.</summary>
    public GeoPackageLayer(GeoPackageSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var raster = source.Raster ?? throw new ArgumentException("Select a raster table when opening the source.", nameof(source));
        _readTile = raster.ReadTile;
        Bounds = raster.Bounds;
        TileSize = raster.TileSize;
        MinSourceZoom = raster.Levels.Keys.Min();
        MaxSourceZoom = raster.Levels.Keys.Max();
    }

    /// <summary>Creates a styled vector layer from the selected feature tables in one GeoPackage.</summary>
    public GeoPackageLayer(GeoPackageSource source, string styleJson)
        : this([source ?? throw new ArgumentNullException(nameof(source))], styleJson)
    {
    }

    /// <summary>
    /// Creates a vector mosaic for a dataset split across adjacent GeoPackage files.
    /// A map tile can cross file boundaries, so the layer combines features from every
    /// intersecting source into one tile and applies a shared style.
    /// </summary>
    /// <param name="packages">Sources covering the mosaic, with matching table names for shared style rules.</param>
    /// <param name="styleJson">Style whose source-layer names match the selected tables or polygon bands.</param>
    /// <param name="overviewAtZoom">Thread-safe selector returning a pre-opened overview for a source zoom, or null to use the detail sources.</param>
    public GeoPackageLayer(ImmutableArray<GeoPackageSource> packages, string styleJson,
        Func<int, GeoPackageSource?>? overviewAtZoom = null)
    {
        if (packages.IsDefaultOrEmpty)
            throw new ArgumentException("Select at least one GeoPackage.", nameof(packages));
        ArgumentException.ThrowIfNullOrWhiteSpace(styleJson);
        _style = styleJson;
        var mosaic = new VectorFeatureMosaic(ImmutableArray<IVectorFeatureSource>.CastUp(packages), overviewAtZoom);
        Bounds = mosaic.Bounds;
        _mosaic = mosaic;
        _readFeatures = mosaic.ReadFeatures;
    }

    /// <summary>Gets the current inline style, or null for imagery.</summary>
    public string? StyleJson => _style;

    /// <summary>Updates the vector style on the UI thread and notifies the map to redraw the layer.
    /// The source must already supply the attributes used by the new style.</summary>
    public void SetStyle(string styleJson)
    {
        if (!DispatcherQueue.HasThreadAccess)
            throw new InvalidOperationException("Change the style on the layer's UI thread.");
        if (_style is null)
            throw new InvalidOperationException("Raster imagery does not support vector styles.");
        ArgumentException.ThrowIfNullOrWhiteSpace(styleJson);
        if (_style == styleJson)
            return;
        VectorStyleJson.Validate(styleJson);
        _style = styleJson;
        NotifyStyleChanged();
    }

    /// <summary>Returns the current vector style, or null for imagery.</summary>
    protected override string? GetStyleJson() => _style;

    /// <summary>Returns the worker handler for the selected raster or feature tables.</summary>
    protected override Func<TileRequest, CancellationToken, ValueTask> CreateTileRequestHandler()
    {
        if (_readTile is not null)
            return _readTile;
        var mosaic = _mosaic!;
        string style = _style!;
        var rules = new Lazy<PolygonRules>(() => GetPolygonRules(style));
        return (request, token) => mosaic.ReadTile(request, token, rules.Value);
    }

    internal enum PolygonAction { Original, Prepare, Skip }
    internal delegate PolygonAction PolygonRules(string source, ReadOnlySpan<KeyValuePair<string, string>> attributes);

    // Synthetic clip edges must never become walls, dashed strokes, or label paths.
    internal static PolygonRules GetPolygonRules(string style)
    {
        using var document = JsonDocument.Parse(style);
        HashSet<string> fills = new(StringComparer.Ordinal);
        HashSet<string> other = new(StringComparer.Ordinal);
        Dictionary<string, List<(string Field, bool Negated, string[] Values, bool Extrusion)>> filters = new(StringComparer.Ordinal);
        HashSet<string> unrestricted = new(StringComparer.Ordinal);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("layers", out var layers) || layers.ValueKind != JsonValueKind.Array)
            return static (_, _) => PolygonAction.Original;
        foreach (var layer in layers.EnumerateArray())
        {
            if (layer.ValueKind != JsonValueKind.Object || !layer.TryGetProperty("source-layer", out var source) ||
                source.ValueKind != JsonValueKind.String)
                continue;
            bool eligible = layer.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String &&
                type.ValueEquals("fill") && (!layer.TryGetProperty("paint", out var paint) ||
                (paint.ValueKind == JsonValueKind.Object && !paint.TryGetProperty("fill-translate", out _)));
            string name = source.GetString()!;
            bool extrusion = type.ValueKind == JsonValueKind.String && type.ValueEquals("fill-extrusion");
            if (eligible)
                fills.Add(name);
            // Only rule out an extrusion with a simple, literal string membership test.
            // Expressions, missing columns and special accessors stay with the renderer.
            if ((!eligible && !extrusion) || !layer.TryGetProperty("filter", out var filter) ||
                filter.ValueKind != JsonValueKind.Array || filter.GetArrayLength() < 3 ||
                filter.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String) ||
                filter[0].GetString() is not ("in" or "!in") || filter[1].GetString()!.StartsWith('$'))
            {
                (eligible ? unrestricted : other).Add(name);
                continue;
            }
            if (!filters.TryGetValue(name, out var rules))
                filters.Add(name, rules = []);
            rules.Add((filter[1].GetString()!, filter[0].ValueEquals("!in"),
                filter.EnumerateArray().Skip(2).Select(item => item.GetString()!).ToArray(), extrusion));
        }
        fills.ExceptWith(other);
        return (source, attributes) =>
        {
            if (!fills.Contains(source))
                return PolygonAction.Original;
            if (!filters.TryGetValue(source, out var rules))
                return PolygonAction.Prepare;
            bool prepare = unrestricted.Contains(source);
            foreach (var rule in rules)
            {
                if (prepare && !rule.Extrusion)
                    continue;
                bool mayMatch = true;
                foreach (var attribute in attributes)
                {
                    if (attribute.Key != rule.Field)
                        continue;
                    mayMatch = rule.Values.Contains(attribute.Value) != rule.Negated;
                    break;
                }
                if (!mayMatch)
                    continue;
                if (rule.Extrusion)
                    return PolygonAction.Original;
                prepare = true;
            }
            return prepare ? PolygonAction.Prepare : PolygonAction.Skip;
        };
    }

    /// <summary>Returns the original feature lookup handler, or null for imagery.</summary>
    protected override Func<FeatureRequest, CancellationToken, ValueTask>? CreateFeatureRequestHandler() => _readFeatures;
}
