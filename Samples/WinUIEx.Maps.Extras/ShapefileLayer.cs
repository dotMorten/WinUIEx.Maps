using System.Collections.Immutable;

namespace WinUIEx.Maps.Extras;

/// <summary>Displays geographic shapefiles using file names without extensions as style source layers.</summary>
/// <remarks>
/// <para>Open each <see cref="ShapefileSource"/> on a worker thread, then create the layer on the
/// UI thread. Pass multiple sources for a mosaic. Record numbers are scoped to each file, so
/// adjacent files can share a style and have overlapping record numbers.</para>
/// <para>Call <see cref="SetStyle"/> on the UI thread to update an attached layer without replacing it.
/// The source must already supply the DBF field used by the new style.</para>
/// </remarks>
public sealed class ShapefileLayer : TileLayerBase
{
    private readonly VectorFeatureMosaic _mosaic;
    private string _style;

    /// <summary>Gets the current inline vector style.</summary>
    public string StyleJson => _style;

    /// <summary>Creates a styled vector layer from one shapefile.</summary>
    public ShapefileLayer(ShapefileSource source, string style)
        : this([source ?? throw new ArgumentNullException(nameof(source))], style)
    {
    }

    /// <summary>Creates a mosaic for data split across adjacent shapefiles. Tiles crossing file boundaries
    /// combine records from all intersecting files, even when record numbers overlap.</summary>
    public ShapefileLayer(ImmutableArray<ShapefileSource> sources, string style)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(style);
        _style = style;
        _mosaic = new(ImmutableArray<IVectorFeatureSource>.CastUp(sources));
        Bounds = _mosaic.Bounds;
    }

    /// <summary>Updates the style on the UI thread and notifies the map to redraw the layer.</summary>
    public void SetStyle(string styleJson)
    {
        if (!DispatcherQueue.HasThreadAccess)
            throw new InvalidOperationException("Change the style on the layer's UI thread.");
        ArgumentException.ThrowIfNullOrWhiteSpace(styleJson);
        if (_style == styleJson)
            return;
        VectorStyleJson.Validate(styleJson);
        _style = styleJson;
        NotifyStyleChanged();
    }

    /// <summary>Returns the current vector style.</summary>
    protected override string GetStyleJson() => _style;

    /// <summary>Creates a worker handler for spatially filtered shapefile records.</summary>
    protected override Func<TileRequest, CancellationToken, ValueTask> CreateTileRequestHandler() => _mosaic.ReadTile;
    /// <summary>Creates a worker handler for original geometries and DBF attributes.</summary>
    protected override Func<FeatureRequest, CancellationToken, ValueTask> CreateFeatureRequestHandler() => _mosaic.ReadFeatures;
}
