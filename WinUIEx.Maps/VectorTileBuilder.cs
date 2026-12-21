using LibTessDotNet.Double;
using Windows.Devices.Geolocation;
using WinUIEx.Maps.Rendering;

namespace WinUIEx.Maps;

internal readonly record struct FeatureQueryKey(HandlerTileAcquisitionSession Session, string Source, long Id);

internal sealed record KeyedVectorTileFeature(string SourceLayer, VectorTileGeometryType GeometryType,
    VectorTilePoint[] Points, VectorTileProperty[] Properties, VectorTileLine[] Lines,
    VectorTilePolygon[] Polygons, FeatureQueryKey QueryKey)
    : VectorTileFeature(SourceLayer, GeometryType, Points, Properties, Lines, Polygons);

/// <summary>Builds a tile from geographic coordinates during one request. Add multipart
/// geometries one part at a time to the same style source-layer.</summary>
public sealed class VectorTileBuilder
{
    private readonly TileId _id;
    private readonly double _scale;
    private readonly double _toleranceSquared;
    private readonly CancellationToken _token;
    private readonly HandlerTileAcquisitionSession? _featureSource;
    private VectorRetainedSize? _keyStorage;
    private readonly Dictionary<string, List<VectorTileLine>> _lines = new(StringComparer.Ordinal);
    private readonly List<VectorTileFeature> _features = [];
    private readonly Dictionary<string, List<VectorTilePoint>> _points = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<VectorTilePolygon>> _polygons = new(StringComparer.Ordinal);
    private readonly List<VectorTilePoint> _path = [];
    private readonly List<VectorTilePoint> _simplified = [];
    private Tess? _tessellator;
    private int _trianglePoints;
    private int _remainingPoints = VectorTileDecoder.MaximumPoints;
    private bool _built;

    internal VectorTileBuilder(TileId id, int tileSize, CancellationToken token,
        HandlerTileAcquisitionSession? featureSource = null)
    {
        _id = id;
        _scale = 1 << id.Zoom;
        _toleranceSquared = 0.25 / (tileSize * tileSize);
        _token = token;
        _featureSource = featureSource;
    }

    private FeatureQueryKey? GetKey(string sourceLayer, TileFeatureId? featureId)
    {
        if (_featureSource is null || featureId is not { } id)
            return null;
        _keyStorage ??= new(uniqueGeometry: true);
        _keyStorage.AddString(id.Source);
        _keyStorage.AddPayload<FeatureQueryKey>();
        return new(_featureSource, id.Source ?? sourceLayer, id.Value);
    }

    /// <summary>Adds a point if this tile owns its position. Shared edges belong to the east or south tile.</summary>
    public void AddPoint(string sourceLayer, BasicGeoposition position) => AddPoint(sourceLayer, position, null);

    /// <summary>Adds a point with an optional original record key for on-demand queries.</summary>
    public void AddPoint(string sourceLayer, BasicGeoposition position, TileFeatureId? featureId)
        => AddPoint(sourceLayer, position, [], featureId);

    /// <summary>Adds a point with rendering attributes and an optional original record key.</summary>
    public void AddPoint(string sourceLayer, BasicGeoposition position,
        ReadOnlySpan<KeyValuePair<string, string>> properties, TileFeatureId? featureId)
    {
        Validate(sourceLayer);
        var point = Project(position);
        if (point.X < 0 || point.Y < 0 || point.X > 1 || point.Y > 1 ||
            (point.X == 1 && _id.X + 1 < _scale) || (point.Y == 1 && _id.Y + 1 < _scale))
            return;
        Reserve(1);
        if (GetKey(sourceLayer, featureId) is { } id)
            _features.Add(new KeyedVectorTileFeature(sourceLayer, VectorTileGeometryType.Point, [point], CopyProperties(properties), [], [], id));
        else if (!properties.IsEmpty)
            _features.Add(new VectorTileFeature(sourceLayer, VectorTileGeometryType.Point, [point], CopyProperties(properties), [], []));
        else
            GetParts(_points, sourceLayer).Add(point);
    }

    /// <summary>Adds a polygon with an exterior ring followed by optional holes.
    /// Rings may be open or closed and are consumed immediately, in either winding order.</summary>
    public void AddPolygon(string sourceLayer, ReadOnlySpan<ReadOnlyMemory<BasicGeoposition>> rings)
        => AddPolygon(sourceLayer, rings, null);

    /// <summary>Adds a polygon with an optional original record key for on-demand queries.</summary>
    public void AddPolygon(string sourceLayer, ReadOnlySpan<ReadOnlyMemory<BasicGeoposition>> rings,
        TileFeatureId? featureId)
        => AddPolygon(sourceLayer, rings, [], featureId);

    /// <summary>Adds a polygon with rendering attributes and an optional original record key.</summary>
    public void AddPolygon(string sourceLayer, ReadOnlySpan<ReadOnlyMemory<BasicGeoposition>> rings,
        ReadOnlySpan<KeyValuePair<string, string>> properties, TileFeatureId? featureId)
    {
        Validate(sourceLayer);
        if (rings.IsEmpty)
            throw new ArgumentException("A polygon requires an exterior ring.", nameof(rings));
        List<VectorTileRing> projected = [];
        int remaining = _remainingPoints;
        foreach (var ring in rings)
        {
            var positions = ring.Span;
            if (positions.Length > 1 && positions[0].Longitude == positions[^1].Longitude &&
                positions[0].Latitude == positions[^1].Latitude)
                positions = positions[..^1];
            if (positions.Length < 3)
                throw new ArgumentException("A ring requires at least three positions.", nameof(rings));
            if (positions.Length > remaining)
                throw new InvalidDataException("Too many points in the vector tile.");
            remaining -= positions.Length;
            var points = new VectorTilePoint[positions.Length];
            for (int i = 0; i < points.Length; i++)
                points[i] = Project(positions[i]);
            if (projected.Count == 0 && (points.All(p => p.X < 0) || points.All(p => p.X > 1) ||
                points.All(p => p.Y < 0) || points.All(p => p.Y > 1)))
                return;
            projected.Add(new(points));
        }
        _remainingPoints = remaining;
        // Keep original edges: the renderer clips triangles and strokes separately at tile seams.
        var polygons = GetParts(_polygons, sourceLayer);
        int start = polygons.Count;
        VectorTileDecoder.AddCompletedPolygon(polygons, projected,
            ref _tessellator, ref _trianglePoints);
        if (polygons.Count > start && (!properties.IsEmpty || featureId is not null && _featureSource is not null))
        {
            var attributes = CopyProperties(properties);
            _features.Add(GetKey(sourceLayer, featureId) is { } id
                ? new KeyedVectorTileFeature(sourceLayer, VectorTileGeometryType.Polygon, [], attributes, [], [polygons[start]], id)
                : new VectorTileFeature(sourceLayer, VectorTileGeometryType.Polygon, [], attributes, [], [polygons[start]]));
            polygons.RemoveAt(start);
        }
    }

    /// <summary>Clips a line at tile seams and simplifies each visible part to half a source pixel.</summary>
    public void AddLine(string sourceLayer, ReadOnlySpan<BasicGeoposition> positions)
        => AddLine(sourceLayer, positions, []);

    /// <summary>Adds a line with string attributes available to style filters, paint and text expressions.</summary>
    public void AddLine(string sourceLayer, ReadOnlySpan<BasicGeoposition> positions,
        ReadOnlySpan<KeyValuePair<string, string>> properties)
        => AddLine(sourceLayer, positions, properties, null);

    /// <summary>Adds a line with rendering attributes and an optional original record key.</summary>
    public void AddLine(string sourceLayer, ReadOnlySpan<BasicGeoposition> positions,
        ReadOnlySpan<KeyValuePair<string, string>> properties, TileFeatureId? featureId)
    {
        Validate(sourceLayer);
        if (positions.Length < 2)
            throw new ArgumentException("A line requires at least two positions.", nameof(positions));
        int start = _lines.TryGetValue(sourceLayer, out var lines) ? lines.Count : 0;
        _path.Clear();
        var previous = Project(positions[0]);
        foreach (var position in positions[1..])
        {
            var point = Project(position);
            if (MapRenderer.TryClipVectorPolygonOutlineSegment(previous, point, out var a, out var b))
            {
                if (_path.Count != 0 && _path[^1] != a)
                    Flush(sourceLayer);
                if (_path.Count == 0)
                    _path.Add(a);
                _path.Add(b);
                if (_path.Count > VectorTileDecoder.MaximumPoints)
                    throw new InvalidDataException("Too many points in a vector path.");
                if (b != point)
                    Flush(sourceLayer);
            }
            previous = point;
        }
        if (_path.Count != 0)
            Flush(sourceLayer);
        if ((properties.IsEmpty && (featureId is null || _featureSource is null)) ||
            !_lines.TryGetValue(sourceLayer, out lines) || lines.Count == start)
            return;

        var attributes = CopyProperties(properties);
        var parts = new VectorTileLine[lines.Count - start];
        lines.CopyTo(start, parts, 0, parts.Length);
        lines.RemoveRange(start, parts.Length);
        var kind = parts.Length == 1 ? VectorTileGeometryType.LineString : VectorTileGeometryType.MultiLineString;
        _features.Add(GetKey(sourceLayer, featureId) is { } id
            ? new KeyedVectorTileFeature(sourceLayer, kind, [], attributes, parts, [], id)
            : new VectorTileFeature(sourceLayer, kind, [], attributes, parts, []));
    }

    private static VectorTileProperty[] CopyProperties(ReadOnlySpan<KeyValuePair<string, string>> properties)
    {
        VectorTileProperty[] attributes = properties.IsEmpty ? [] : new VectorTileProperty[properties.Length];
        for (int i = 0; i < properties.Length; i++)
        {
            var (key, value) = properties[i];
            ArgumentException.ThrowIfNullOrWhiteSpace(key);
            ArgumentNullException.ThrowIfNull(value);
            attributes[i] = new(key, VectorTileValue.FromString(value));
        }
        return attributes;
    }

    private void Flush(string sourceLayer)
    {
        _simplified.Clear();
        _simplified.Add(_path[0]);
        // Bound Douglas-Peucker recursion and worst-case work on long, jagged contours.
        for (int i = 0; i < _path.Count - 1; i += 128)
        {
            _token.ThrowIfCancellationRequested();
            Simplify(i, Math.Min(i + 128, _path.Count - 1));
        }
        if (_simplified.Count > 2 || _simplified[0] != _simplified[^1])
        {
            Reserve(_simplified.Count);
            GetParts(_lines, sourceLayer).Add(new(_simplified.ToArray()));
        }
        _path.Clear();
    }

    private void Simplify(int start, int end)
    {
        var a = _path[start];
        var b = _path[end];
        double dx = b.X - a.X, dy = b.Y - a.Y;
        double lengthSquared = dx * dx + dy * dy;
        double maximum = _toleranceSquared;
        int split = -1;
        for (int i = start + 1; i < end; i++)
        {
            double x = _path[i].X - a.X, y = _path[i].Y - a.Y;
            double t = lengthSquared == 0 ? 0 : Math.Clamp((x * dx + y * dy) / lengthSquared, 0, 1);
            x -= t * dx;
            y -= t * dy;
            double distance = x * x + y * y;
            if (distance > maximum)
            {
                maximum = distance;
                split = i;
            }
        }
        if (split < 0)
            _simplified.Add(b);
        else
        {
            Simplify(start, split);
            Simplify(split, end);
        }
    }

    private void Validate(string sourceLayer)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceLayer);
        _token.ThrowIfCancellationRequested();
        if (_built)
            throw new InvalidOperationException("The tile has already been built.");
    }

    private VectorTilePoint Project(BasicGeoposition position)
    {
        _token.ThrowIfCancellationRequested();
        if (!double.IsFinite(position.Longitude) || !double.IsFinite(position.Latitude) ||
            Math.Abs(position.Longitude) > 180 || Math.Abs(position.Latitude) > 90)
            throw new ArgumentOutOfRangeException(nameof(position));
        return new(MapCamera.LongitudeToWorldX(position.Longitude) * _scale - _id.X,
            MapCamera.LatitudeToWorldY(position.Latitude) * _scale - _id.Y);
    }

    private void Reserve(int count)
    {
        if (count > _remainingPoints)
            throw new InvalidDataException("Too many points in the vector tile.");
        _remainingPoints -= count;
    }

    private static List<T> GetParts<T>(Dictionary<string, List<T>> groups, string sourceLayer)
    {
        if (!groups.TryGetValue(sourceLayer, out var parts))
            groups.Add(sourceLayer, parts = []);
        return parts;
    }

    internal VectorTileFeatureCollection Build()
    {
        _token.ThrowIfCancellationRequested();
        _built = true;
        List<VectorTileFeature> features = [.. _features];
        foreach (var (name, points) in _points)
            features.Add(new(name, points.Count == 1 ? VectorTileGeometryType.Point : VectorTileGeometryType.MultiPoint,
                points.ToArray(), [], [], []));
        foreach (var (name, lines) in _lines)
            if (lines.Count > 0)
                features.Add(new(name, lines.Count == 1 ? VectorTileGeometryType.LineString : VectorTileGeometryType.MultiLineString,
                    [], [], lines.ToArray(), []));
        foreach (var (name, polygons) in _polygons)
            if (polygons.Count > 0)
                features.Add(new(name, polygons.Count == 1 ? VectorTileGeometryType.Polygon : VectorTileGeometryType.MultiPolygon,
                    [], [], [], polygons.ToArray()));
        return new(features.ToArray(), uniqueGeometry: true, featureKeyBytes: _keyStorage?.Bytes ?? 0);
    }
}
