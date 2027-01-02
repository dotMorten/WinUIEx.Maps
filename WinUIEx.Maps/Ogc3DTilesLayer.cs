using Microsoft.UI.Xaml;

namespace WinUIEx.Maps;

/// <summary>Displays a georeferenced OGC 3D Tiles tileset.</summary>
/// <remarks>
/// Supports explicit replacement hierarchies with box bounds, external tilesets and
/// textured triangle meshes or SPZ v3 Gaussian splats in binary glTF. The layer estimates
/// ground elevation automatically to align the scan with the flat map. Legacy SPZ
/// content without a declared color space uses a reduced-contrast display mapping.
/// Explicit glTF color spaces retain their authored range. Use on the UI thread.
/// </remarks>
public sealed class Ogc3DTilesLayer : MapLayer
{
    private Uri? _source;
    private bool _restoring;

    /// <summary>Gets or sets an absolute HTTP(S) manifest URI, a local manifest, directory or .3tz file URI, or null to clear it.</summary>
    /// <remarks>Directories and archives use tileset.json at the root. Local content links must be relative and stay within the tileset.</remarks>
    public Uri? Source
    {
        get => (Uri?)GetValue(SourceProperty);
        set
        {
            if (!IsValid(value))
                throw new ArgumentException("Expected an absolute HTTP, HTTPS or local file URI.", nameof(value));
            SetValue(SourceProperty, value);
        }
    }

    /// <summary>Identifies the <see cref="Source"/> dependency property.</summary>
    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(
        nameof(Source), typeof(Uri), typeof(Ogc3DTilesLayer), new PropertyMetadata(null, OnSourceChanged));

    internal long RuntimeId { get; private set; } = TileLayer.AllocateRuntimeId();

    /// <summary>Gets or sets a callback that modifies outgoing manifest and tile requests before sending.</summary>
    /// <remarks>
    /// The callback runs synchronously on worker threads and may be called concurrently.
    /// Do not access UI objects or retain the request. With a transform, only same-origin
    /// HTTPS requests are allowed and redirects are rejected. Clear Source before switching providers.
    /// </remarks>
    public Action<Windows.Web.Http.HttpRequestMessage>? HttpRequestTransform
    {
        get;
        set
        {
            if (!DispatcherQueue.HasThreadAccess)
                throw new InvalidOperationException("Set the request transform on the UI thread.");
            if (field == value)
                return;
            field = value;
            InvalidateSource();
        }
    }

    private void InvalidateSource()
    {
        RuntimeId = TileLayer.AllocateRuntimeId();
        NotifyChanged(SourceProperty);
    }

    private static bool IsValid(Uri? uri) =>
        uri is null || Rendering.Ogc3DTileTree.IsSupportedUri(uri);

    private static void OnSourceChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var layer = (Ogc3DTilesLayer)sender;
        if (layer._restoring)
            return;
        if (!IsValid((Uri?)args.NewValue))
        {
            layer._restoring = true;
            try { layer.Source = layer._source; }
            finally { layer._restoring = false; }
            return;
        }
        layer._source = (Uri?)args.NewValue;
        layer.InvalidateSource();
    }
}
