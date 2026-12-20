using Windows.Devices.Geolocation;

namespace WinUIEx.Maps;

/// <summary>Immutable geographic coordinates independent of styling and rendering.</summary>
public abstract class MapGeometry
{
    private GeoboundingBox? _bounds;

    private protected MapGeometry() { }

    /// <summary>Gets the geographic bounds of all parts, computed on first access.</summary>
    public GeoboundingBox Bounds => _bounds ??= GeoboundingBox.TryCompute(Positions.ToList())
        ?? throw new InvalidOperationException("The geometry has no computable geographic bounds.");

    internal abstract IEnumerable<BasicGeoposition> Positions { get; }

    internal static IReadOnlyList<T> Snapshot<T>(IEnumerable<T> items, string parameter, bool allowEmpty = false)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(items, parameter);
        T[] copy = items.ToArray();
        if (!allowEmpty && copy.Length == 0)
            throw new ArgumentException("At least one item is required.", parameter);
        if (Array.IndexOf(copy, null) >= 0)
            throw new ArgumentException("Geometry cannot contain null items.", parameter);
        return Array.AsReadOnly(copy);
    }
}

/// <summary>A single geographic point.</summary>
public sealed class MapPointGeometry : MapGeometry
{
    /// <summary>Creates a geometry from a point.</summary>
    public MapPointGeometry(Geopoint point) => Point = point ?? throw new ArgumentNullException(nameof(point));

    /// <summary>Gets the original point.</summary>
    public Geopoint Point { get; }

    internal override IEnumerable<BasicGeoposition> Positions { get { yield return Point.Position; } }
}

/// <summary>A set of geographic points belonging to one feature.</summary>
public sealed class MapMultiPointGeometry : MapGeometry
{
    /// <summary>Copies the supplied sequence of points.</summary>
    public MapMultiPointGeometry(IEnumerable<Geopoint> points) => Points = Snapshot(points, nameof(points));

    /// <summary>Gets the points in source order.</summary>
    public IReadOnlyList<Geopoint> Points { get; }

    internal override IEnumerable<BasicGeoposition> Positions => Points.Select(point => point.Position);
}

/// <summary>One or more independent geographic paths.</summary>
public sealed class MapPolylineGeometry : MapGeometry
{
    /// <summary>Creates a single-part line.</summary>
    public MapPolylineGeometry(Geopath path) : this(new[] { path }) { }

    /// <summary>Copies the supplied sequence of paths without joining their endpoints.</summary>
    public MapPolylineGeometry(IEnumerable<Geopath> paths) => Paths = Snapshot(paths, nameof(paths));

    /// <summary>Gets the paths in source order.</summary>
    public IReadOnlyList<Geopath> Paths { get; }

    internal override IEnumerable<BasicGeoposition> Positions => Paths.SelectMany(path => path.Positions);
}

/// <summary>One exterior polygon ring and its holes. Rings need not repeat their first position.</summary>
public sealed class MapPolygonPart
{
    /// <summary>Creates a polygon part, copying the optional sequence of holes.</summary>
    public MapPolygonPart(Geopath exteriorRing, IEnumerable<Geopath>? interiorRings = null)
    {
        ExteriorRing = exteriorRing ?? throw new ArgumentNullException(nameof(exteriorRing));
        InteriorRings = interiorRings is null ? [] :
            MapGeometry.Snapshot(interiorRings, nameof(interiorRings), allowEmpty: true);
    }

    /// <summary>Gets the outer boundary.</summary>
    public Geopath ExteriorRing { get; }

    /// <summary>Gets the holes in this part.</summary>
    public IReadOnlyList<Geopath> InteriorRings { get; }

    internal IEnumerable<Geopath> Rings => InteriorRings.Prepend(ExteriorRing);
}

/// <summary>A polygon with one or more parts, each with its own holes.</summary>
public sealed class MapPolygonGeometry : MapGeometry
{
    /// <summary>Creates a single-part polygon.</summary>
    public MapPolygonGeometry(Geopath exteriorRing, IEnumerable<Geopath>? interiorRings = null)
        : this(new[] { new MapPolygonPart(exteriorRing, interiorRings) }) { }

    /// <summary>Copies the supplied sequence of polygon parts.</summary>
    public MapPolygonGeometry(IEnumerable<MapPolygonPart> parts) => Parts = Snapshot(parts, nameof(parts));

    /// <summary>Gets the polygon parts.</summary>
    public IReadOnlyList<MapPolygonPart> Parts { get; }

    internal IEnumerable<Geopath> Rings => Parts.SelectMany(part => part.Rings);
    internal override IEnumerable<BasicGeoposition> Positions => Rings.SelectMany(ring => ring.Positions);
}

/// <summary>A feature containing more than one kind of geographic geometry.</summary>
public sealed class MapGeometryCollection : MapGeometry
{
    /// <summary>Copies the supplied sequence of geometries.</summary>
    public MapGeometryCollection(IEnumerable<MapGeometry> geometries) =>
        Geometries = Snapshot(geometries, nameof(geometries));

    /// <summary>Gets the constituent geometries.</summary>
    public IReadOnlyList<MapGeometry> Geometries { get; }

    internal override IEnumerable<BasicGeoposition> Positions => Geometries.SelectMany(item => item.Positions);
}
