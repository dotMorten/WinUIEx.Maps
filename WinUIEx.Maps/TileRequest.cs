using System.Buffers;
using WinUIEx.Maps.Rendering;

namespace WinUIEx.Maps;

/// <summary>A single XYZ tile request. Supply exactly one result before the handler completes.</summary>
public sealed class TileRequest
{
    private readonly bool _vector;
    private readonly CancellationToken _token;
    private readonly HandlerTileAcquisitionSession? _featureSource;
    private bool _answered;

    internal TileRequest(TileId id, int tileSize, bool vector, CancellationToken token,
        HandlerTileAcquisitionSession? featureSource = null)
    {
        Id = id;
        TileSize = tileSize;
        _vector = vector;
        _token = token;
        _featureSource = featureSource;
        double scale = 1 << Zoom;
        Bounds = new(X / scale * 360 - 180, MapCamera.WorldYToLatitude((Y + 1) / scale),
            (X + 1) / scale * 360 - 180, MapCamera.WorldYToLatitude(Y / scale));
        Resolution = 2 * Math.PI * 6378137 / scale / tileSize;
    }

    internal TileId Id { get; }
    internal PooledByteBuffer? Image { get; private set; }
    internal VectorTileFeatureCollection? Features { get; private set; }
    internal VectorTileBuilder? Builder { get; private set; }

    /// <summary>Gets the source zoom level.</summary>
    public int Zoom => Id.Zoom;
    /// <summary>Gets the zero-based column from the west.</summary>
    public int X => Id.X;
    /// <summary>Gets the zero-based row from the north.</summary>
    public int Y => Id.Y;
    /// <summary>Gets the source tile size in pixels.</summary>
    public int TileSize { get; }
    /// <summary>Gets the geographic bounds in longitude and latitude degrees.</summary>
    public TileLayerBounds Bounds { get; }
    /// <summary>Gets projected Web Mercator meters per source pixel, not ground distance.</summary>
    public double Resolution { get; }

    /// <summary>Supplies an encoded image matching the configured tile dimensions. Copies the bytes.</summary>
    public void SetImage(ReadOnlySpan<byte> image)
    {
        if (image.IsEmpty || image.Length > TileSize * TileSize * 4 + 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(image));
        Answer(false);
        var buffer = ArrayPool<byte>.Shared.Rent(image.Length);
        Image = new PooledByteBuffer(buffer, image.Length);
        image.CopyTo(buffer);
    }

    /// <summary>Supplies an uncompressed Mapbox Vector Tile, decoded before returning.</summary>
    public void SetVectorTile(ReadOnlySpan<byte> tile)
    {
        if (tile.Length > 4 * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(tile));
        Answer(true);
        Features = VectorTileDecoder.Decode(tile, _token, Id);
    }

    /// <summary>Starts a vector result without serializing geometry to MVT.</summary>
    public VectorTileBuilder CreateVectorTileBuilder()
    {
        Answer(true);
        return Builder = new VectorTileBuilder(Id, TileSize, _token, _featureSource);
    }

    /// <summary>Supplies a cacheable empty vector tile or transparent raster tile.</summary>
    public void SetEmpty()
    {
        Answer(_vector);
        if (_vector)
            Features = new VectorTileFeatureCollection([]);
    }

    private void Answer(bool vector)
    {
        _token.ThrowIfCancellationRequested();
        if (_answered || vector != _vector)
            throw new InvalidOperationException("Supply exactly one response matching the layer's tile format.");
        _answered = true;
    }

    internal void VerifyResponse()
    {
        _token.ThrowIfCancellationRequested();
        if (!_answered)
            throw new InvalidOperationException("The tile handler did not provide a response.");
    }
}
