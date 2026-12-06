namespace TerraSurvey.Core.Geometry;

public readonly record struct Vec2(double X, double Y)
{
    public static Vec2 operator +(Vec2 a, Vec2 b) => new(a.X + b.X, a.Y + b.Y);
    public static Vec2 operator -(Vec2 a, Vec2 b) => new(a.X - b.X, a.Y - b.Y);
    public static Vec2 operator *(Vec2 a, double s) => new(a.X * s, a.Y * s);
    public double Length => Math.Sqrt(X * X + Y * Y);
}

public readonly record struct Vec3(double X, double Y, double Z)
{
    public static Vec3 operator +(Vec3 a, Vec3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static Vec3 operator -(Vec3 a, Vec3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static Vec3 operator *(Vec3 a, double s) => new(a.X * s, a.Y * s, a.Z * s);
    public double Length => Math.Sqrt(X * X + Y * Y + Z * Z);
    public double Dot(Vec3 o) => X * o.X + Y * o.Y + Z * o.Z;
    public Vec3 Cross(Vec3 o) => new(Y * o.Z - Z * o.Y, Z * o.X - X * o.Z, X * o.Y - Y * o.X);
    public Vec3 Normalized() { var l = Length; return l > 0 ? this * (1.0 / l) : this; }
    public Vec2 XY => new(X, Y);
}

public struct BBox3
{
    public double MinX, MinY, MinZ, MaxX, MaxY, MaxZ;

    public static BBox3 Empty => new()
    {
        MinX = double.PositiveInfinity, MinY = double.PositiveInfinity, MinZ = double.PositiveInfinity,
        MaxX = double.NegativeInfinity, MaxY = double.NegativeInfinity, MaxZ = double.NegativeInfinity
    };

    public readonly bool IsEmpty => MinX > MaxX;
    public readonly double SizeX => MaxX - MinX;
    public readonly double SizeY => MaxY - MinY;
    public readonly double SizeZ => MaxZ - MinZ;

    public void Add(double x, double y, double z)
    {
        if (x < MinX) MinX = x; if (x > MaxX) MaxX = x;
        if (y < MinY) MinY = y; if (y > MaxY) MaxY = y;
        if (z < MinZ) MinZ = z; if (z > MaxZ) MaxZ = z;
    }

    public void Add(BBox3 b)
    {
        if (b.IsEmpty) return;
        Add(b.MinX, b.MinY, b.MinZ);
        Add(b.MaxX, b.MaxY, b.MaxZ);
    }

    public readonly bool Contains(double x, double y, double z) =>
        x >= MinX && x <= MaxX && y >= MinY && y <= MaxY && z >= MinZ && z <= MaxZ;
}

/// <summary>Plane in explicit form z = A*x + B*y + C (never vertical).</summary>
public readonly record struct PlaneZ(double A, double B, double C)
{
    public double Z(double x, double y) => A * x + B * y + C;

    public static PlaneZ Horizontal(double z) => new(0, 0, z);

    /// <summary>Least-squares fit of z = Ax + By + C.</summary>
    public static PlaneZ Fit(IReadOnlyList<Vec3> pts)
    {
        if (pts.Count == 0) throw new ArgumentException("Нет точек для плоскости");
        if (pts.Count < 3) return Horizontal(pts.Average(p => p.Z));
        // centre for numerical stability
        double cx = 0, cy = 0, cz = 0;
        foreach (var p in pts) { cx += p.X; cy += p.Y; cz += p.Z; }
        cx /= pts.Count; cy /= pts.Count; cz /= pts.Count;
        double sxx = 0, sxy = 0, syy = 0, sxz = 0, syz = 0;
        foreach (var p in pts)
        {
            double x = p.X - cx, y = p.Y - cy, z = p.Z - cz;
            sxx += x * x; sxy += x * y; syy += y * y; sxz += x * z; syz += y * z;
        }
        double det = sxx * syy - sxy * sxy;
        if (Math.Abs(det) < 1e-12) return Horizontal(cz);
        double a = (sxz * syy - syz * sxy) / det;
        double b = (syz * sxx - sxz * sxy) / det;
        return new PlaneZ(a, b, cz - a * cx - b * cy);
    }
}

/// <summary>General plane n·p = d used for clipping (n normalised).</summary>
public readonly record struct Plane3(Vec3 Normal, double D)
{
    public double SignedDistance(double x, double y, double z) => Normal.X * x + Normal.Y * y + Normal.Z * z - D;
    public static Plane3 FromPointNormal(Vec3 p, Vec3 n) { var nn = n.Normalized(); return new Plane3(nn, nn.Dot(p)); }
}

public static class Poly2
{
    /// <summary>Even-odd point in polygon test (polygon implicitly closed).</summary>
    public static bool Contains(IReadOnlyList<Vec2> poly, double x, double y)
    {
        bool inside = false;
        int n = poly.Count;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            var pi = poly[i]; var pj = poly[j];
            if ((pi.Y > y) != (pj.Y > y) &&
                x < (pj.X - pi.X) * (y - pi.Y) / (pj.Y - pi.Y) + pi.X)
                inside = !inside;
        }
        return inside;
    }

    public static double SignedArea(IReadOnlyList<Vec2> poly)
    {
        double a = 0;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
            a += (poly[j].X * poly[i].Y) - (poly[i].X * poly[j].Y);
        return a * 0.5;
    }

    public static (double minX, double minY, double maxX, double maxY) Bounds(IReadOnlyList<Vec2> poly)
    {
        double a = double.MaxValue, b = double.MaxValue, c = double.MinValue, d = double.MinValue;
        foreach (var p in poly) { a = Math.Min(a, p.X); b = Math.Min(b, p.Y); c = Math.Max(c, p.X); d = Math.Max(d, p.Y); }
        return (a, b, c, d);
    }

    /// <summary>Fast containment test with bbox rejection; reusable for many queries.</summary>
    public sealed class Tester
    {
        private readonly Vec2[] _p;
        private readonly double _minX, _minY, _maxX, _maxY;
        public Tester(IReadOnlyList<Vec2> poly)
        {
            if (poly.Count < 3) throw new ArgumentException("Полигон должен иметь минимум 3 вершины");
            _p = poly.ToArray();
            (_minX, _minY, _maxX, _maxY) = Bounds(poly);
        }
        public bool Contains(double x, double y) =>
            x >= _minX && x <= _maxX && y >= _minY && y <= _maxY && Poly2.Contains(_p, x, y);
        public IReadOnlyList<Vec2> Points => _p;
    }
}

public static class Geo
{
    public static double TriArea2D(double ax, double ay, double bx, double by, double cx, double cy) =>
        0.5 * ((bx - ax) * (cy - ay) - (by - ay) * (cx - ax));
}
