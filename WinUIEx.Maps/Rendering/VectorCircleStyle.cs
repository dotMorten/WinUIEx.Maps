using System.Numerics;
using System.Text.Json;

namespace WinUIEx.Maps.Rendering;

internal sealed partial class VectorStyle
{
    internal VectorCircleStyleLayer[] CircleLayers { get; private init; } = [];

    internal static VectorStyleLayerParseResult TryParseCircleLayer(
        JsonElement layer, IReadOnlySet<string>? sources, int order,
        out VectorCircleStyleLayer? parsed)
    {
        parsed = null;
        if (sources is not null &&
            (!layer.TryGetProperty("source", out var source) ||
             source.ValueKind != JsonValueKind.String || !sources.Contains(source.GetString()!)))
            return VectorStyleLayerParseResult.UnsupportedVectorSource;
        if (!layer.TryGetProperty("source-layer", out var sourceLayer) ||
            sourceLayer.ValueKind != JsonValueKind.String)
            return VectorStyleLayerParseResult.UnsupportedSourceLayer;
        string name = sourceLayer.GetString()!;
        if (name.Length is 0 or > MaximumSourceLayerLength)
            return VectorStyleLayerParseResult.InvalidDefinition;
        layer.TryGetProperty("layout", out var layout);
        layer.TryGetProperty("paint", out var paint);
        if (layout.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object) ||
            paint.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object))
            return VectorStyleLayerParseResult.InvalidDefinition;
        double min = 0, max = MapCamera.MaximumTileZoom + 1;
        if (layer.TryGetProperty("minzoom", out var minValue) &&
                (minValue.ValueKind != JsonValueKind.Number || !minValue.TryGetDouble(out min) || !double.IsFinite(min)) ||
            layer.TryGetProperty("maxzoom", out var maxValue) &&
                (maxValue.ValueKind != JsonValueKind.Number || !maxValue.TryGetDouble(out max) || !double.IsFinite(max)) || min >= max)
            return VectorStyleLayerParseResult.InvalidDefinition;
        VectorStyleExpression filter = VectorStyleExpression.Literal(VectorStyleValue.FromBoolean(true));
        if (layer.TryGetProperty("filter", out var filterValue) &&
            !VectorStyleExpression.TryParseFilter(filterValue, out filter))
            return VectorStyleLayerParseResult.UnsupportedExpression;
        if (!TryParseOptionalExpression(layout, "visibility", VectorStyleValue.FromString("visible"), out var visibility) ||
            !TryParseOptionalExpression(layout, "circle-sort-key", VectorStyleValue.FromNumber(0), out var sortKey) ||
            !TryParseOptionalExpression(paint, "circle-radius", VectorStyleValue.FromNumber(5), out var radius) ||
            !TryParseOptionalExpression(paint, "circle-color", VectorStyleValue.FromString("#000000"), out var color) ||
            !TryParseOptionalExpression(paint, "circle-opacity", VectorStyleValue.FromNumber(1), out var opacity) ||
            !TryParseOptionalExpression(paint, "circle-stroke-width", VectorStyleValue.FromNumber(0), out var strokeWidth) ||
            !TryParseOptionalExpression(paint, "circle-stroke-color", VectorStyleValue.FromString("#000000"), out var strokeColor) ||
            !TryParseOptionalExpression(paint, "circle-stroke-opacity", VectorStyleValue.FromNumber(1), out var strokeOpacity) ||
            !TryParseOptionalExpression(paint, "circle-blur", VectorStyleValue.FromNumber(0), out var blur) ||
            !TryParseOptionalExpression(paint, "circle-translate", VectorStyleValue.FromArray(
                [VectorStyleValue.FromNumber(0), VectorStyleValue.FromNumber(0)]), out var translate) ||
            !TryParseOptionalExpression(paint, "circle-translate-anchor", VectorStyleValue.FromString("map"), out var translateAnchor) ||
            !TryParseOptionalExpression(paint, "circle-pitch-alignment", VectorStyleValue.FromString("viewport"), out var pitchAlignment) ||
            !TryParseOptionalExpression(paint, "circle-pitch-scale", VectorStyleValue.FromString("map"), out var pitchScale) ||
            visibility.DependsOnFeature)
            return VectorStyleLayerParseResult.UnsupportedExpression;
        parsed = new(order, name, min, max, visibility, filter, sortKey, radius,
            color.WithOpaqueColorInterpolation(), opacity, strokeWidth,
            strokeColor.WithOpaqueColorInterpolation(), strokeOpacity, blur,
            translate, translateAnchor, pitchAlignment, pitchScale);
        return VectorStyleLayerParseResult.Parsed;
    }
}

internal sealed class VectorCircleStyleLayer(
    int order, string sourceLayer, double minZoom, double maxZoom,
    VectorStyleExpression visibility, VectorStyleExpression filter, VectorStyleExpression sortKey,
    VectorStyleExpression radius, VectorStyleExpression color, VectorStyleExpression opacity,
    VectorStyleExpression strokeWidth, VectorStyleExpression strokeColor, VectorStyleExpression strokeOpacity,
    VectorStyleExpression blur, VectorStyleExpression translate, VectorStyleExpression translateAnchor,
    VectorStyleExpression pitchAlignment, VectorStyleExpression pitchScale)
{
    internal int Order { get; } = order;
    internal string SourceLayer { get; } = sourceLayer;
    private readonly VectorStyleExpression[] _zoomExpressions = VectorStyleExpression.GetZoomDependencies(
        visibility, filter, sortKey, radius, color, opacity, strokeWidth, strokeColor,
        strokeOpacity, blur, translate, translateAnchor, pitchAlignment, pitchScale);

    internal bool CanReuseZoom(double previous, double zoom) =>
        VectorStyleExpression.CanReuseLayerZoom(previous, zoom, minZoom, maxZoom,
            _zoomExpressions);

    internal VectorStyleVisibilityResult EvaluateVisibility(double zoom)
    {
        if (zoom < minZoom || zoom >= maxZoom)
            return VectorStyleVisibilityResult.Hidden;
        if (!visibility.TryEvaluate(new(null, zoom), out var value))
            return VectorStyleVisibilityResult.EvaluationFailure;
        return value.StringValue switch
        {
            "visible" => VectorStyleVisibilityResult.Visible,
            "none" => VectorStyleVisibilityResult.Hidden,
            _ => VectorStyleVisibilityResult.EvaluationFailure,
        };
    }

    internal VectorStyleFilterResult EvaluateFilter(VectorTileFeature feature, double zoom)
    {
        if (!filter.TryEvaluate(new(feature, Math.Floor(zoom)), out var value) ||
            value.Kind != VectorStyleValueKind.Boolean)
            return VectorStyleFilterResult.EvaluationFailure;
        return value.BooleanValue ? VectorStyleFilterResult.Match : VectorStyleFilterResult.NoMatch;
    }

    internal bool TryEvaluate(VectorTileFeature feature, double zoom, out VectorCirclePaint? result)
    {
        result = null;
        VectorStyleEvaluationContext context = new(feature, zoom);
        if (!Number(radius, context, out double r) || r is < 0 or > 2048 ||
            !Number(strokeWidth, context, out double width) || width is < 0 or > 2048 ||
            !Number(opacity, context, out double alpha) ||
            !Number(strokeOpacity, context, out double strokeAlpha) ||
            !Number(blur, context, out double softness) ||
            !Number(sortKey, context, out double sort) ||
            !color.TryEvaluate(context, out var fillValue) ||
            !VectorTextStyleLayer.TryParseColor(fillValue, out var fill) ||
            !strokeColor.TryEvaluate(context, out var strokeValue) ||
            !VectorTextStyleLayer.TryParseColor(strokeValue, out var stroke) ||
            !translate.TryEvaluate(context, out var offset) ||
            !VectorTextStyleLayer.TryGetPair(offset, out double x, out double y) ||
            !double.IsFinite(x) || !double.IsFinite(y) || Math.Abs(x) > 4096 || Math.Abs(y) > 4096 ||
            !translateAnchor.TryEvaluate(context, out var anchor) || anchor.StringValue is not ("map" or "viewport") ||
            !pitchAlignment.TryEvaluate(context, out var alignment) || alignment.StringValue is not ("map" or "viewport") ||
            !pitchScale.TryEvaluate(context, out var scale) || scale.StringValue is not ("map" or "viewport"))
            return false;
        result = new(fill * (float)Math.Clamp(alpha, 0, 1), stroke * (float)Math.Clamp(strokeAlpha, 0, 1),
            r, width, Math.Clamp(softness, 0, 1), sort, x, y,
            anchor.StringValue == "map", alignment.StringValue == "map", scale.StringValue == "map");
        return result.Diameter <= 4096;
    }

    private static bool Number(VectorStyleExpression expression, VectorStyleEvaluationContext context, out double value)
    {
        value = 0;
        return expression.TryEvaluate(context, out var evaluated) &&
            evaluated.TryGetNumber(out value) && double.IsFinite(value);
    }
}

internal sealed record VectorCirclePaint(
    Vector4 Color, Vector4 StrokeColor, double Radius, double StrokeWidth, double Blur,
    double SortKey, double TranslateX, double TranslateY,
    bool TranslateWithMap, bool AlignWithMap, bool ScaleWithMap)
{
    internal double Diameter => 2 * (Radius + StrokeWidth + Math.Max(1, Blur * Radius));
    internal const int EstimatedBytes = 112;
}

internal sealed partial class VectorStyleAssets
{
    // The analytic shader needs no sprite pixels; reuse the existing upload/device lifecycle.
    private static readonly VectorSpriteTextureData CircleTexture = new(
        VectorSpriteAtlas.CreateTextureId("winui-maps-builtin", "circle"), [255, 255, 255, 255], 1, 1);

    private void ResolveCircles(VectorTileFeatureCollection features, double zoom,
        VectorStyleResultBuilder<VectorTileSymbol> symbols,
        ref VectorStyleResolutionCounts counts, CancellationToken cancellationToken, VectorStyleState? styleState)
    {
        foreach (var original in _style.CircleLayers)
        {
            var layer = styleState?.Resolve(original) ?? original;
            cancellationToken.ThrowIfCancellationRequested();
            var visibility = layer.EvaluateVisibility(zoom);
            if (visibility != VectorStyleVisibilityResult.Visible)
            {
                if (visibility == VectorStyleVisibilityResult.EvaluationFailure)
                    counts.EvaluationFailureCount++;
                continue;
            }
            foreach (var feature in features.GetSourceLayer(layer.SourceLayer))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (feature.Points.Length == 0)
                    continue;
                var filter = layer.EvaluateFilter(feature, zoom);
                if (filter != VectorStyleFilterResult.Match)
                {
                    if (filter == VectorStyleFilterResult.EvaluationFailure)
                        counts.EvaluationFailureCount++;
                    continue;
                }
                if (!layer.TryEvaluate(feature, zoom, out var paint))
                {
                    counts.EvaluationFailureCount++;
                    continue;
                }
                if ((paint!.Radius <= 0 || paint.Color.W <= 0) &&
                    (paint.StrokeWidth <= 0 || paint.StrokeColor.W <= 0))
                    continue;
                int before = symbols.Count;
                for (int i = 0; i < feature.Points.Length; i++)
                {
                    var point = feature.Points[i];
                    // Buffered MVTs repeat points in neighboring tiles. Only the anchor's owner draws it.
                    if (point.X is < 0 or >= 1 || point.Y is < 0 or >= 1)
                        continue;
                    symbols.Add(new(layer.Order, point.X, point.Y, CircleTexture.TextureId,
                        paint.Diameter, paint.Diameter, 0, 0, Kind: VectorSymbolKind.Circle,
                        IconPaint: new(paint.Color, false, paint),
                        SymbolGroupId: CreateSymbolGroupId(layer.Order, feature, i),
                        SortKey: paint.SortKey, AllowOverlap: true, IgnorePlacement: true,
                        CollisionPadding: 0));
                }
                if (symbols.Count != before)
                    counts.CirclePaintCount++;
            }
        }
    }
}
