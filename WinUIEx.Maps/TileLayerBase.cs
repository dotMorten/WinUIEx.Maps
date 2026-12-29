using Microsoft.UI.Xaml;
using WinUIEx.Maps.Rendering;
using WinUIEx.Maps.Rendering.Diagnostics;

namespace WinUIEx.Maps;

/// <summary>Base for application-defined tile layers that do not require a URL template.</summary>
/// <remarks>Configure this object on the UI thread. Request handlers run on workers.</remarks>
public abstract class TileLayerBase : MapLayer
{
    private readonly long _runtimeId = TileLayer.AllocateRuntimeId();
    private HandlerTileAcquisitionSession? _session;
    private string? _sessionStyle;
    internal VectorStyleState? StyleState { get; private set; }
    internal long RuntimeId => _runtimeId;
    private bool _restoring;

    /// <summary>Gets or sets the geographic coverage of this layer.</summary>
    public TileLayerBounds Bounds
    {
        get => (TileLayerBounds)GetValue(BoundsProperty);
        set => SetChecked(BoundsProperty, value);
    }

    /// <summary>Identifies <see cref="Bounds"/>.</summary>
    public static readonly DependencyProperty BoundsProperty = Register(nameof(Bounds), TileLayerBounds.World);

    /// <summary>Gets or sets the source tile size in pixels (1–4096).</summary>
    public int TileSize
    {
        get => (int)GetValue(TileSizeProperty);
        set => SetChecked(TileSizeProperty, value);
    }

    /// <summary>Identifies <see cref="TileSize"/>.</summary>
    public static readonly DependencyProperty TileSizeProperty = Register(nameof(TileSize), 512);

    /// <summary>Gets or sets the lowest available source zoom.</summary>
    public int MinSourceZoom
    {
        get => (int)GetValue(MinSourceZoomProperty);
        set => SetChecked(MinSourceZoomProperty, value);
    }

    /// <summary>Identifies <see cref="MinSourceZoom"/>.</summary>
    public static readonly DependencyProperty MinSourceZoomProperty = Register(nameof(MinSourceZoom), 0);

    /// <summary>Gets or sets the highest available source zoom.</summary>
    public int MaxSourceZoom
    {
        get => (int)GetValue(MaxSourceZoomProperty);
        set => SetChecked(MaxSourceZoomProperty, value);
    }

    /// <summary>Identifies <see cref="MaxSourceZoom"/>.</summary>
    public static readonly DependencyProperty MaxSourceZoomProperty = Register(nameof(MaxSourceZoom), 22);

    /// <summary>Gets or sets the inclusive minimum camera zoom.</summary>
    public double MinZoom
    {
        get => (double)GetValue(MinZoomProperty);
        set => SetChecked(MinZoomProperty, value);
    }

    /// <summary>Identifies <see cref="MinZoom"/>.</summary>
    public static readonly DependencyProperty MinZoomProperty = Register(nameof(MinZoom), 0d);

    /// <summary>Gets or sets the exclusive maximum camera zoom.</summary>
    public double MaxZoom
    {
        get => (double)GetValue(MaxZoomProperty);
        set => SetChecked(MaxZoomProperty, value);
    }

    /// <summary>Identifies <see cref="MaxZoom"/>.</summary>
    public static readonly DependencyProperty MaxZoomProperty = Register(nameof(MaxZoom), 24d);

    /// <summary>Gets or sets the fade-in time for newly rendered tiles.</summary>
    public TimeSpan FadeDuration
    {
        get => (TimeSpan)GetValue(FadeDurationProperty);
        set => SetChecked(FadeDurationProperty, value);
    }

    /// <summary>Identifies <see cref="FadeDuration"/>.</summary>
    public static readonly DependencyProperty FadeDurationProperty =
        Register(nameof(FadeDuration), TimeSpan.FromMilliseconds(300));

    /// <summary>Captures a concurrent worker callback on the UI thread.</summary>
    /// <remarks>Capture only immutable, thread-safe data, never the layer or other dependency objects.
    /// Complete one response per request and honor its cancellation token. Do not retain requests.</remarks>
    protected abstract Func<TileRequest, CancellationToken, ValueTask> CreateTileRequestHandler();

    /// <summary>Optionally captures a worker callback for explicit full-feature queries by ID.</summary>
    /// <remarks>Called on the UI thread for vector layers. Capture only thread-safe source data,
    /// never the layer. Handle concurrent batches and cancellation. Return null to opt out.</remarks>
    protected virtual Func<FeatureRequest, CancellationToken, ValueTask>? CreateFeatureRequestHandler() => null;

    /// <summary>Returns inline vector style JSON, or null for raster images. Called on the UI thread.</summary>
    /// <remarks>Text uses the first installed font family requested by the style, with Windows font
    /// substitution. No external glyph or sprite resources are fetched.</remarks>
    protected virtual string? GetStyleJson() => null;

    /// <summary>Notifies the map on the UI thread that only <see cref="GetStyleJson"/> has changed.
    /// Compatible solid color, circle paint and icon-image edits reuse tiles and ground geometry. If the data or worker
    /// handlers also changed, call <see cref="InvalidateTiles"/> instead.</summary>
    protected virtual void NotifyStyleChanged()
    {
        if (!DispatcherQueue.HasThreadAccess)
            throw new InvalidOperationException("Change the style on the layer's UI thread.");
        if (_session is not null && _sessionStyle is not null && GetStyleJson() is { } style &&
            VectorStyleState.Reconcile(_sessionStyle, style, StyleState) is { } changes)
        {
            if (ReferenceEquals(StyleState, changes))
                return;
            StyleState = changes;
            MapControlEventSource.Log.VectorStyleChanged(1, changes.ChangedColorCount);
            NotifyChanged(BoundsProperty, styleOnly: true);
            return;
        }
        MapControlEventSource.Log.VectorStyleChanged(0, 0);
        InvalidateTiles();
    }

    /// <summary>Recaptures the style and handler and invalidates cached tiles on the UI thread.</summary>
    protected void InvalidateTiles()
    {
        if (!DispatcherQueue.HasThreadAccess)
            throw new InvalidOperationException("Invalidate tiles on the layer's UI thread.");
        _session = null;
        NotifyChanged(BoundsProperty);
    }

    internal TileLayerSnapshot CreateSnapshot()
    {
        if (_session is null)
        {
            var handler = CreateTileRequestHandler();
            var style = GetStyleJson();
            _session = new HandlerTileAcquisitionSession(handler, style, Bounds, TileSize, MinSourceZoom,
                MaxSourceZoom, style is null ? null : CreateFeatureRequestHandler());
            _sessionStyle = style;
            StyleState = null;
        }
        return new(_runtimeId, Revision, _session, MinZoom, MaxZoom, IsVisible, Opacity, FadeDuration);
    }

    private static DependencyProperty Register<T>(string name, T value) where T : struct =>
        DependencyProperty.Register(name, typeof(T), typeof(TileLayerBase), new PropertyMetadata(value, OnChanged));

    private void SetChecked(DependencyProperty property, object value)
    {
        if (!IsValid(property, value))
            throw new ArgumentOutOfRangeException(nameof(value));
        SetValue(property, value);
    }

    private bool IsValid(DependencyProperty property, object value) =>
        property == BoundsProperty ? value is TileLayerBounds b && TileLayerBounds.IsValid(b) :
        property == TileSizeProperty ? value is int size && TileLayer.IsValidTileSize(size) :
        property == MinSourceZoomProperty ? value is int min && TileLayer.IsValidSourceZoom(min) && min <= MaxSourceZoom :
        property == MaxSourceZoomProperty ? value is int max && TileLayer.IsValidSourceZoom(max) && max >= MinSourceZoom :
        property == MinZoomProperty ? value is double low && TileLayer.IsValidLayerZoom(low) && low < MaxZoom :
        property == MaxZoomProperty ? value is double high && TileLayer.IsValidLayerZoom(high) && high > MinZoom :
        value is TimeSpan duration && TileLayer.IsValidFadeDuration(duration);

    private static void OnChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var layer = (TileLayerBase)sender;
        if (layer._restoring)
            return;
        if (!layer.IsValid(args.Property, args.NewValue))
        {
            layer._restoring = true;
            try { layer.SetValue(args.Property, args.OldValue); }
            finally { layer._restoring = false; }
            return;
        }
        if (args.Property != MinZoomProperty && args.Property != MaxZoomProperty && args.Property != FadeDurationProperty)
            layer._session = null;
        layer.NotifyChanged(args.Property);
    }
}
