namespace WinUIEx.Maps;

/// <summary>A provider-local record key. Source defaults to the style source layer.
/// Use a distinct source for each dataset or table with its own ID space.</summary>
public readonly record struct TileFeatureId(long Value, string? Source = null);

/// <summary>Available feature attributes and, when available, original geographic geometry.</summary>
public sealed class MapFeature
{
    /// <summary>Creates a feature. Supply null instead of clipped or simplified geometry.
    /// Do not mutate the supplied attributes after publication.</summary>
    public MapFeature(MapGeometry? geometry, IReadOnlyDictionary<string, object?> attributes)
    {
        ArgumentNullException.ThrowIfNull(attributes);
        Geometry = geometry;
        Attributes = attributes;
    }

    /// <summary>Gets the original geometry, or null when only attributes are available.</summary>
    public MapGeometry? Geometry { get; }
    /// <summary>Gets the available attributes, including null values. Tile-only features may
    /// contain a subset of the source attributes. Map elements have no attributes.</summary>
    public IReadOnlyDictionary<string, object?> Attributes { get; }
}

/// <summary>A batch of distinct IDs for one provider source. Respond in any order.</summary>
public sealed class FeatureRequest
{
    private readonly HashSet<long> _pending;
    internal readonly Dictionary<long, MapFeature?> Results = [];

    internal FeatureRequest(string source, IEnumerable<long> ids)
    {
        Source = source;
        _pending = new(ids);
        Ids = Array.AsReadOnly(_pending.ToArray());
    }

    /// <summary>Gets the provider source supplied with the IDs.</summary>
    public string Source { get; }
    /// <summary>Gets the requested record IDs.</summary>
    public IReadOnlyList<long> Ids { get; }

    /// <summary>Respond once per requested ID. Supply null for a missing record.</summary>
    public void SetFeature(long id, MapFeature? feature)
    {
        if (!_pending.Remove(id))
            throw new ArgumentException("Unexpected or already answered feature ID.", nameof(id));
        Results.Add(id, feature);
    }

    internal void VerifyResponse()
    {
        if (_pending.Count != 0)
            throw new InvalidOperationException("The feature handler did not answer every requested ID.");
    }
}
