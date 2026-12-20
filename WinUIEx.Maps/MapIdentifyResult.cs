using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using WinUIEx.Maps.Rendering;

namespace WinUIEx.Maps;

/// <summary>One rendered custom vector feature or application map element at a viewport point.</summary>
public readonly struct MapIdentifyResult
{
    private static readonly ConditionalWeakTable<VectorTileProperty[], ReadOnlyDictionary<string, object?>> AttributeCache = new();
    private readonly VectorTileProperty[]? _properties;
    private readonly MapGeometry? _elementGeometry;
    private readonly FeatureQueryKey? _queryKey;

    internal MapIdentifyResult(MapLayer layer, MapElement? element, VectorTileFeature? feature)
    {
        Layer = layer;
        MapElement = element;
        _elementGeometry = element?.GetGeometry();
        if (feature is KeyedVectorTileFeature keyed)
            _queryKey = keyed.QueryKey;
        else
            _properties = feature?.Properties;
    }

    /// <summary>Gets the public layer that drew the hit.</summary>
    public MapLayer Layer { get; }

    /// <summary>Gets the original map element, or null for vector tiles.</summary>
    public MapElement? MapElement { get; }

    /// <summary>Gets the source record, or the available hit data when no lookup is supported.</summary>
    /// <remarks>Without a provider lookup this completes synchronously. Only original geometry is
    /// returned; tile-only features have null geometry. A missing provider record returns null.</remarks>
    public async ValueTask<MapFeature?> GetFeatureAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_queryKey is not { } key)
            return new MapFeature(_elementGeometry, _properties is { Length: > 0 }
                ? GetAttributes(_properties) : ReadOnlyDictionary<string, object?>.Empty);

        return await Task.Run(async () =>
        {
            FeatureRequest request = new(key.Source, new[] { key.Id });
            await key.Session.QueryFeaturesAsync(request, cancellationToken).ConfigureAwait(false);
            return request.Results[key.Id];
        }, cancellationToken).ConfigureAwait(false);
    }

    // Do not box values for callers that only need identity during hover.
    private static ReadOnlyDictionary<string, object?> GetAttributes(VectorTileProperty[] properties) =>
        AttributeCache.GetValue(properties, static items =>
        {
            Dictionary<string, object?> values = new(items.Length, StringComparer.Ordinal);
            foreach (var (key, value) in items)
            {
                values[key] = value.Kind switch
                {
                    VectorTileValueKind.String => value.StringValue!,
                    VectorTileValueKind.Float => (float)value.FloatingValue,
                    VectorTileValueKind.Double => value.FloatingValue,
                    VectorTileValueKind.Int or VectorTileValueKind.SInt => value.SignedValue,
                    VectorTileValueKind.UInt => value.UnsignedValue,
                    VectorTileValueKind.Bool => value.BoolValue,
                    _ => throw new InvalidDataException("Unknown vector attribute type."),
                };
            }
            return values.AsReadOnly();
        });
}

