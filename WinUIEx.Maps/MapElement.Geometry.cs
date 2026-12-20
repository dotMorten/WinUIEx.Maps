using Windows.Devices.Geolocation;

namespace WinUIEx.Maps;

public abstract partial class MapElement
{
    /// <summary>Gets the current geometry, or null for an empty or unrecognized element.</summary>
    /// <remarks>Polygon nesting uses the element's even-odd rule, independent of ring winding.
    /// Intersecting contours are not split into new rings.</remarks>
    public MapGeometry? GetGeometry()
    {
        return this switch
        {
            MapIcon icon => new MapPointGeometry(icon.Location),
            MapPolyline { Path: { } path } when path.Positions.Count > 0 => new MapPolylineGeometry(path),
            MapPolygon polygon => SnapshotPolygon(polygon),
            _ => null,
        };
    }

    private static MapPolygonGeometry? SnapshotPolygon(MapPolygon polygon)
    {
        var (paths, contours) = polygon.SnapshotPaths();
        if (contours.Length == 0)
            return null;
        if (paths.Length == 1)
            return new(paths[0]);

        // Work in the renderer's unwrapped world so rings crossing 180 degrees
        // use the same copy of the world. The smallest enclosing ring is the parent.
        var rings = Enumerable.Range(0, contours.Length)
            .Where(i => contours[i].Points.Length > 0)
            .Select(i => new Ring(paths[i], contours[i].Points))
            .OrderByDescending(ring => ring.Area).ToArray();
        for (int i = 1; i < rings.Length; i++)
        {
            for (int j = i - 1; j >= 0; j--)
            {
                if (!rings[j].Encloses(rings[i]))
                    continue;
                if (!rings[j].IsHole)
                {
                    rings[i].IsHole = true;
                    (rings[j].Holes ??= []).Add(rings[i].Path);
                }
                break;
            }
        }
        return new(rings.Where(ring => !ring.IsHole).Select(ring => new MapPolygonPart(ring.Path, ring.Holes)));
    }

    private sealed class Ring(Geopath path, MapWorldPoint[] points)
    {
        private readonly double _left = points.Min(p => p.X);
        private readonly double _right = points.Max(p => p.X);
        private readonly double _top = points.Min(p => p.Y);
        private readonly double _bottom = points.Max(p => p.Y);
        internal double Area => (_right - _left) * (_bottom - _top);
        internal Geopath Path => path;
        internal bool IsHole;
        internal List<Geopath>? Holes;

        internal bool Encloses(Ring other)
        {
            if (other._left < _left || other._right > _right || other._top < _top || other._bottom > _bottom)
                return false;
            var point = other.First;
            bool inside = false;
            var previous = points[^1];
            foreach (var current in points)
            {
                if ((current.Y > point.Y) != (previous.Y > point.Y) &&
                    point.X < (previous.X - current.X) * (point.Y - current.Y) /
                        (previous.Y - current.Y) + current.X)
                    inside = !inside;
                previous = current;
            }
            return inside;
        }

        private MapWorldPoint First => points[0];
    }
}
