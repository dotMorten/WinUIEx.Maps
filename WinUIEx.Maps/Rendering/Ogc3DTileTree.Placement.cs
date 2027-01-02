using System.Numerics;

namespace WinUIEx.Maps.Rendering;

internal readonly record struct Ogc3DLocation(double Latitude, double Longitude, double Height);

// Keep the translation and every intermediate basis in doubles. A float ECEF
// translation can move neighboring tiles by tens of centimeters.
internal readonly record struct TileVector(double X, double Y, double Z)
{
    public static TileVector operator +(TileVector a, TileVector b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static TileVector operator *(TileVector a, double scale) => new(a.X * scale, a.Y * scale, a.Z * scale);
    internal double Dot(TileVector b) => X * b.X + Y * b.Y + Z * b.Z;
    internal double Length => Math.Sqrt(Dot(this));

    internal static TileVector FromGeodetic(double latitude, double longitude, double height)
    {
        const double e2 = 0.0066943799901413165;
        var (sin, cos) = Math.SinCos(latitude * Math.PI / 180);
        var (sinLon, cosLon) = Math.SinCos(longitude * Math.PI / 180);
        double n = 6378137 / Math.Sqrt(1 - e2 * sin * sin);
        return new((n + height) * cos * cosLon, (n + height) * cos * sinLon, (n * (1 - e2) + height) * sin);
    }

    internal Ogc3DLocation ToGeodetic()
    {
        const double a = 6378137;
        const double f = 1 / 298.257223563;
        const double e2 = f * (2 - f);
        const double b = a * (1 - f);
        const double degrees = 180 / Math.PI;

        // Bowring's inverse on WGS84. Project onto the normal for height
        // instead of dividing by cos(latitude) near a pole.
        double p = Math.Sqrt(X * X + Y * Y);
        if (p == 0 && Z == 0)
            return new(0, 0, -a);
        var (s, c) = Math.SinCos(Math.Atan2(Z, p * (1 - f)));
        double latitude = Math.Atan2(Z + e2 / (1 - e2) * b * s * s * s, p - e2 * a * c * c * c);
        var (sin, cos) = Math.SinCos(latitude);
        double height = p * cos + Z * sin - a * Math.Sqrt(1 - e2 * sin * sin);
        return new(latitude * degrees, Math.Atan2(Y, X) * degrees, height);
    }
}

internal readonly record struct TileTransform(TileVector X, TileVector Y, TileVector Z, TileVector Origin)
{
    internal static TileTransform Identity => new(new(1, 0, 0), new(0, 1, 0), new(0, 0, 1), default);

    internal TileVector Direction(TileVector v) => X * v.X + Y * v.Y + Z * v.Z;
    internal TileVector Position(TileVector v) => Origin + Direction(v);

    internal TileTransform Append(ReadOnlySpan<double> matrix)
    {
        // 3D Tiles stores the axes and translation in consecutive columns.
        if (matrix[3] != 0 || matrix[7] != 0 || matrix[11] != 0 || matrix[15] != 1)
            throw new InvalidDataException("A 3D Tiles transform must be affine, with final row [0, 0, 0, 1] in column-major storage.");
        return new(
            Direction(new(matrix[0], matrix[1], matrix[2])),
            Direction(new(matrix[4], matrix[5], matrix[6])),
            Direction(new(matrix[8], matrix[9], matrix[10])),
            Position(new(matrix[12], matrix[13], matrix[14])));
    }

    internal double MaximumScale => Math.Max(X.Length, Math.Max(Y.Length, Z.Length));

    internal bool IntersectsSphere(TileVector center, double radius)
    {
        TileVector delta = center + Origin * -1;
        return Within(X) && Within(Y) && Within(Z);

        bool Within(TileVector axis) =>
            Math.Abs(delta.Dot(axis)) <= axis.Dot(axis) + radius * axis.Length;
    }

    internal TileTransform TransformBox(ReadOnlySpan<double> box) => new(
        Direction(new(box[3], box[4], box[5])),
        Direction(new(box[6], box[7], box[8])),
        Direction(new(box[9], box[10], box[11])),
        Position(new(box[0], box[1], box[2])));

    internal double BoxRadius()
    {
        // Opposite corners have equal lengths, but under nonuniform scale
        // the four diagonals of an oriented box can have different lengths.
        double squared = 0;
        for (int i = -1; i <= 1; i += 2)
        {
            for (int j = -1; j <= 1; j += 2)
            {
                TileVector corner = X + Y * i + Z * j;
                squared = Math.Max(squared, corner.Dot(corner));
            }
        }
        return Math.Sqrt(squared);
    }

    internal (Vector3 X, Vector3 Y, Vector3 Z) EnuAxes(Ogc3DLocation origin)
    {
        var (sinLon, cosLon) = Math.SinCos(origin.Longitude * (Math.PI / 180));
        var (sinLat, cosLat) = Math.SinCos(origin.Latitude * (Math.PI / 180));
        TileVector east = new(-sinLon, cosLon, 0);
        TileVector north = new(-sinLat * cosLon, -sinLat * sinLon, cosLat);
        TileVector up = new(cosLat * cosLon, cosLat * sinLon, sinLat);
        Vector3 Project(TileVector v) => new((float)v.Dot(east), (float)v.Dot(north), (float)v.Dot(up));
        return (Project(X), Project(Y), Project(Z));
    }

    internal Matrix4x4 ToEnu()
    {
        var (x, y, z) = EnuAxes(Origin.ToGeodetic());
        // System.Numerics uses row vectors. Offsets must not include the ECEF origin.
        return new(
            x.X, x.Y, x.Z, 0,
            y.X, y.Y, y.Z, 0,
            z.X, z.Y, z.Z, 0,
            0, 0, 0, 1);
    }
}
