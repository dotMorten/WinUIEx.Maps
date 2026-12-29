using System.Diagnostics;
using System.Text;
using Microsoft.UI.Xaml;

namespace WinUIEx.Maps.Rendering;

internal sealed class HandlerTileAcquisitionSession : RasterTileAcquisitionSession
{
    private readonly Func<TileRequest, CancellationToken, ValueTask> _handler;
    private readonly TileLayerBounds _bounds;
    private readonly Lazy<VectorStyleAssets>? _style;
    private readonly Func<FeatureRequest, CancellationToken, ValueTask>? _query;

    internal HandlerTileAcquisitionSession(Func<TileRequest, CancellationToken, ValueTask> handler,
        string? styleJson, TileLayerBounds bounds, int tileSize, int minimumZoom, int maximumZoom,
        Func<FeatureRequest, CancellationToken, ValueTask>? query = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        if (handler.Target is DependencyObject || handler.HasSingleTarget == false)
            throw new ArgumentException("Use a single worker handler independent of the UI layer.", nameof(handler));
        _handler = handler;
        if (query is not null && (query.Target is DependencyObject || !query.HasSingleTarget || styleJson is null))
            throw new ArgumentException("Use a single independent worker handler for a vector source.", nameof(query));
        _query = query;
        _bounds = bounds;
        TileSize = tileSize;
        MinSourceZoom = minimumZoom;
        MaxSourceZoom = maximumZoom;
        if (styleJson is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(styleJson);
            _style = new(() =>
            {
                string identity = Guid.NewGuid().ToString("N");
                byte[] json = Encoding.UTF8.GetBytes(styleJson);
                var style = VectorStyle.ParseCustom(json);
                VectorStyleCompatibility.Report(-1, json, style);
                return new VectorStyleAssets(identity, style,
                    new VectorSpriteAtlas(identity, VectorSpriteAtlas.ParseIndex("{}"u8.ToArray()), [0, 0, 0, 0], 1, 1),
                    new VectorGlyphAtlas(identity, new SystemFontGlyphProvider()));
            });
        }
    }

    internal override object SourceKey => this;
    internal override RasterSourceKind SourceKind => RasterSourceKind.Custom;
    internal override LayerRenderKind RenderKind => _style is null ? LayerRenderKind.RasterTiles : LayerRenderKind.VectorPoints;
    internal override int TileSize { get; }
    internal override int MinSourceZoom { get; }
    internal override int MaxSourceZoom { get; }
    internal override bool CanAcquire => true;
    internal override int GetSourceZoom(MapScene scene) =>
        CustomRasterTileAcquisitionSession.GetSourceZoom(scene.Zoom, TileSize);
    internal override bool IncludesTile(TileId id) => CustomRasterTileAcquisitionSession.IntersectsBounds(id, _bounds);

    private async ValueTask RequestAsync(TileRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await _handler(request, token).ConfigureAwait(false);
        request.VerifyResponse();
    }

    internal override async Task<DecodedRasterTile> GetTileAsync(TileId id, CancellationToken cancellationToken)
    {
        long start = Stopwatch.GetTimestamp();
        var request = new TileRequest(id, TileSize, false, cancellationToken);
        try
        {
            await RequestAsync(request, cancellationToken).ConfigureAwait(false);
            double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (request.Image is null)
                return new(id, new byte[TileSize * TileSize * 4], (uint)TileSize, (uint)TileSize, elapsed, 0);
            using MemoryStream stream = request.Image.CreateReadStream();
            return await CustomRasterTileAcquisitionSession.DecodeImageAsync(id, stream, TileSize, elapsed,
                Stopwatch.GetTimestamp(), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            request.Image?.Dispose();
        }
    }

    internal override async Task<DecodedVectorTile> GetVectorTileAsync(TileId id, CancellationToken cancellationToken)
    {
        long start = Stopwatch.GetTimestamp();
        var request = new TileRequest(id, TileSize, true, cancellationToken, _query is null ? null : this);
        await RequestAsync(request, cancellationToken).ConfigureAwait(false);
        var features = request.Features ?? request.Builder!.Build();
        VectorStyleAssets style = _style!.Value;
        var textures = await style.PrepareTexturesAsync(features, id.Zoom, cancellationToken).ConfigureAwait(false);
        return new(id, features, style, textures, null, 0, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    }

    internal async ValueTask QueryFeaturesAsync(FeatureRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_query is null)
            throw new NotSupportedException("This source does not support feature queries.");
        await _query(request, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        request.VerifyResponse();
    }
}
