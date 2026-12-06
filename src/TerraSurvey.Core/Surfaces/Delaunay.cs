namespace TerraSurvey.Core.Surfaces;

/// <summary>
/// Fast 2D Delaunay triangulation (sweep-hull algorithm, after Delaunator by V. Agafonkin).
/// Returns triangles as vertex index triplets oriented counter-clockwise.
/// Duplicate XY points are skipped (only the first is used).
/// </summary>
public static class Delaunay
{
    private const double Epsilon = 1.1102230246251565e-16 * 4; // ~2^-50

    public static int[] Triangulate(double[] xs, double[] ys)
    {
        int n = xs.Length;
        if (n < 3) return [];
        var t = new Triangulator(xs, ys);
        var tris = t.Run();
        // normalise to CCW
        for (int i = 0; i < tris.Length; i += 3)
        {
            int a = tris[i], b = tris[i + 1], c = tris[i + 2];
            double area = (xs[b] - xs[a]) * (ys[c] - ys[a]) - (ys[b] - ys[a]) * (xs[c] - xs[a]);
            if (area < 0) { tris[i + 1] = c; tris[i + 2] = b; }
        }
        return tris;
    }

    private sealed class Triangulator
    {
        private readonly double[] _x, _y;
        private readonly int _n;
        private int[] _triangles;
        private int[] _halfedges;
        private int _trianglesLen;
        private readonly int _hashSize;
        private readonly int[] _hullPrev, _hullNext, _hullTri, _hullHash;
        private int _hullStart;
        private double _cx, _cy;
        private readonly int[] _edgeStack = new int[1024];

        public Triangulator(double[] x, double[] y)
        {
            _x = x; _y = y; _n = x.Length;
            int maxTriangles = Math.Max(2 * _n - 5, 0);
            _triangles = new int[maxTriangles * 3];
            _halfedges = new int[maxTriangles * 3];
            _hashSize = (int)Math.Ceiling(Math.Sqrt(_n));
            _hullPrev = new int[_n]; _hullNext = new int[_n]; _hullTri = new int[_n];
            _hullHash = new int[_hashSize];
        }

        public int[] Run()
        {
            int n = _n;
            double minX = double.PositiveInfinity, minY = double.PositiveInfinity, maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
            var ids = new int[n];
            for (int i = 0; i < n; i++)
            {
                double x = _x[i], y = _y[i];
                if (x < minX) minX = x; if (y < minY) minY = y;
                if (x > maxX) maxX = x; if (y > maxY) maxY = y;
                ids[i] = i;
            }
            double cx = (minX + maxX) / 2, cy = (minY + maxY) / 2;

            int i0 = 0, i1 = 0, i2 = 0;
            double minDist = double.PositiveInfinity;
            for (int i = 0; i < n; i++)
            {
                double d = Dist(cx, cy, _x[i], _y[i]);
                if (d < minDist) { i0 = i; minDist = d; }
            }
            double i0x = _x[i0], i0y = _y[i0];
            minDist = double.PositiveInfinity;
            for (int i = 0; i < n; i++)
            {
                if (i == i0) continue;
                double d = Dist(i0x, i0y, _x[i], _y[i]);
                if (d < minDist && d > 0) { i1 = i; minDist = d; }
            }
            double i1x = _x[i1], i1y = _y[i1];
            double minRadius = double.PositiveInfinity;
            for (int i = 0; i < n; i++)
            {
                if (i == i0 || i == i1) continue;
                double r = Circumradius(i0x, i0y, i1x, i1y, _x[i], _y[i]);
                if (r < minRadius) { i2 = i; minRadius = r; }
            }
            if (double.IsPositiveInfinity(minRadius)) return []; // all collinear

            double i2x = _x[i2], i2y = _y[i2];
            if (Orient(i0x, i0y, i1x, i1y, i2x, i2y))
            {
                (i1, i2) = (i2, i1);
                (i1x, i2x) = (i2x, i1x);
                (i1y, i2y) = (i2y, i1y);
            }
            (_cx, _cy) = Circumcenter(i0x, i0y, i1x, i1y, i2x, i2y);

            var dists = new double[n];
            for (int i = 0; i < n; i++) dists[i] = Dist(_x[i], _y[i], _cx, _cy);
            Array.Sort(dists, ids);

            _hullStart = i0;
            _hullNext[i0] = _hullPrev[i2] = i1;
            _hullNext[i1] = _hullPrev[i0] = i2;
            _hullNext[i2] = _hullPrev[i1] = i0;
            _hullTri[i0] = 0; _hullTri[i1] = 1; _hullTri[i2] = 2;
            Array.Fill(_hullHash, -1);
            _hullHash[HashKey(i0x, i0y)] = i0;
            _hullHash[HashKey(i1x, i1y)] = i1;
            _hullHash[HashKey(i2x, i2y)] = i2;

            _trianglesLen = 0;
            AddTriangle(i0, i1, i2, -1, -1, -1);

            double xp = 0, yp = 0;
            for (int k = 0; k < ids.Length; k++)
            {
                int i = ids[k];
                double x = _x[i], y = _y[i];
                if (k > 0 && Math.Abs(x - xp) <= Epsilon * Math.Max(1, Math.Abs(x)) && Math.Abs(y - yp) <= Epsilon * Math.Max(1, Math.Abs(y))) continue;
                xp = x; yp = y;
                if (i == i0 || i == i1 || i == i2) continue;

                int start = 0;
                int key = HashKey(x, y);
                for (int j = 0; j < _hashSize; j++)
                {
                    start = _hullHash[(key + j) % _hashSize];
                    if (start != -1 && start != _hullNext[start]) break;
                }
                start = _hullPrev[start];
                int e = start, q;
                while (true)
                {
                    q = _hullNext[e];
                    if (Orient(x, y, _x[e], _y[e], _x[q], _y[q])) break;
                    e = q;
                    if (e == start) { e = -1; break; }
                }
                if (e == -1) continue; // near-duplicate

                int t = AddTriangle(e, i, _hullNext[e], -1, -1, _hullTri[e]);
                _hullTri[i] = Legalize(t + 2);
                _hullTri[e] = t;

                int nn = _hullNext[e];
                while (true)
                {
                    q = _hullNext[nn];
                    if (!Orient(x, y, _x[nn], _y[nn], _x[q], _y[q])) break;
                    t = AddTriangle(nn, i, q, _hullTri[i], -1, _hullTri[nn]);
                    _hullTri[i] = Legalize(t + 2);
                    _hullNext[nn] = nn;
                    nn = q;
                }

                if (e == start)
                {
                    while (true)
                    {
                        q = _hullPrev[e];
                        if (!Orient(x, y, _x[q], _y[q], _x[e], _y[e])) break;
                        t = AddTriangle(q, i, e, -1, _hullTri[e], _hullTri[q]);
                        Legalize(t + 2);
                        _hullTri[q] = t;
                        _hullNext[e] = e;
                        e = q;
                    }
                }

                _hullStart = _hullPrev[i] = e;
                _hullNext[e] = _hullPrev[nn] = i;
                _hullNext[i] = nn;

                _hullHash[HashKey(x, y)] = i;
                _hullHash[HashKey(_x[e], _y[e])] = e;
            }

            var result = new int[_trianglesLen];
            Array.Copy(_triangles, result, _trianglesLen);
            return result;
        }

        private int HashKey(double x, double y)
        {
            int k = (int)Math.Floor(PseudoAngle(x - _cx, y - _cy) * _hashSize) % _hashSize;
            return k < 0 ? k + _hashSize : k;
        }

        private static double PseudoAngle(double dx, double dy)
        {
            double s = Math.Abs(dx) + Math.Abs(dy);
            if (s == 0) return 0;
            double p = dx / s;
            return (dy > 0 ? 3 - p : 1 + p) / 4;
        }

        private int Legalize(int a)
        {
            int i = 0, ar;
            while (true)
            {
                int b = _halfedges[a];
                int a0 = a - a % 3;
                ar = a0 + (a + 2) % 3;
                if (b == -1)
                {
                    if (i == 0) break;
                    a = _edgeStack[--i];
                    continue;
                }
                int b0 = b - b % 3;
                int al = a0 + (a + 1) % 3;
                int bl = b0 + (b + 2) % 3;
                int p0 = _triangles[ar], pr = _triangles[a], pl = _triangles[al], p1 = _triangles[bl];
                bool illegal = InCircle(_x[p0], _y[p0], _x[pr], _y[pr], _x[pl], _y[pl], _x[p1], _y[p1]);
                if (illegal)
                {
                    _triangles[a] = p1;
                    _triangles[b] = p0;
                    int hbl = _halfedges[bl];
                    if (hbl == -1)
                    {
                        int e = _hullStart;
                        do
                        {
                            if (_hullTri[e] == bl) { _hullTri[e] = a; break; }
                            e = _hullPrev[e];
                        } while (e != _hullStart);
                    }
                    Link(a, hbl);
                    Link(b, _halfedges[ar]);
                    Link(ar, bl);
                    int br = b0 + (b + 1) % 3;
                    if (i < _edgeStack.Length) _edgeStack[i++] = br;
                }
                else
                {
                    if (i == 0) break;
                    a = _edgeStack[--i];
                }
            }
            return ar;
        }

        private void Link(int a, int b)
        {
            _halfedges[a] = b;
            if (b != -1) _halfedges[b] = a;
        }

        private int AddTriangle(int i0, int i1, int i2, int a, int b, int c)
        {
            int t = _trianglesLen;
            _triangles[t] = i0; _triangles[t + 1] = i1; _triangles[t + 2] = i2;
            Link(t, a); Link(t + 1, b); Link(t + 2, c);
            _trianglesLen += 3;
            return t;
        }

        private static double Dist(double ax, double ay, double bx, double by)
        {
            double dx = ax - bx, dy = ay - by;
            return dx * dx + dy * dy;
        }

        private static bool Orient(double px, double py, double qx, double qy, double rx, double ry) =>
            (qy - py) * (rx - qx) - (qx - px) * (ry - qy) < 0;

        private static bool InCircle(double ax, double ay, double bx, double by, double cx, double cy, double px, double py)
        {
            double dx = ax - px, dy = ay - py, ex = bx - px, ey = by - py, fx = cx - px, fy = cy - py;
            double ap = dx * dx + dy * dy, bp = ex * ex + ey * ey, cp = fx * fx + fy * fy;
            return dx * (ey * cp - bp * fy) - dy * (ex * cp - bp * fx) + ap * (ex * fy - ey * fx) < 0;
        }

        private static double Circumradius(double ax, double ay, double bx, double by, double cx, double cy)
        {
            double dx = bx - ax, dy = by - ay, ex = cx - ax, ey = cy - ay;
            double bl = dx * dx + dy * dy, cl = ex * ex + ey * ey;
            double d = 0.5 / (dx * ey - dy * ex);
            double x = (ey * bl - dy * cl) * d, y = (dx * cl - ex * bl) * d;
            double r = x * x + y * y;
            return double.IsFinite(r) ? r : double.PositiveInfinity;
        }

        private static (double, double) Circumcenter(double ax, double ay, double bx, double by, double cx, double cy)
        {
            double dx = bx - ax, dy = by - ay, ex = cx - ax, ey = cy - ay;
            double bl = dx * dx + dy * dy, cl = ex * ex + ey * ey;
            double d = 0.5 / (dx * ey - dy * ex);
            return (ax + (ey * bl - dy * cl) * d, ay + (dx * cl - ex * bl) * d);
        }
    }
}
