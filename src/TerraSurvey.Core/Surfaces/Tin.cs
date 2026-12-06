using TerraSurvey.Core.Geometry;

namespace TerraSurvey.Core.Surfaces;

/// <summary>Triangulated irregular network in local coordinates (triangles are CCW in XY).</summary>
public sealed class Tin
{
    public double[] X { get; }
    public double[] Y { get; }
    public double[] Z { get; }
    public int[] T { get; private set; }
    public int VertexCount => X.Length;
    public int TriangleCount => T.Length / 3;

    private TriangleIndex? _index;

    public Tin(double[] x, double[] y, double[] z, int[] t)
    {
        X = x; Y = y; Z = z; T = t;
    }

    public static Tin FromPoints(IReadOnlyList<Vec3> pts)
    {
        var x = new double[pts.Count]; var y = new double[pts.Count]; var z = new double[pts.Count];
        for (int i = 0; i < pts.Count; i++) { x[i] = pts[i].X; y[i] = pts[i].Y; z[i] = pts[i].Z; }
        return FromArrays(x, y, z);
    }

    public static Tin FromArrays(double[] x, double[] y, double[] z) => new(x, y, z, Delaunay.Triangulate(x, y));

    public Vec3 V(int i) => new(X[i], Y[i], Z[i]);

    public BBox3 Bounds()
    {
        var b = BBox3.Empty;
        // only vertices that are used
        var used = UsedVertices();
        for (int i = 0; i < X.Length; i++) if (used[i]) b.Add(X[i], Y[i], Z[i]);
        return b;
    }

    public bool[] UsedVertices()
    {
        var used = new bool[X.Length];
        foreach (var v in T) used[v] = true;
        return used;
    }

    public double Area2D()
    {
        double a = 0;
        for (int t = 0; t < T.Length; t += 3)
            a += Math.Abs(Geo.TriArea2D(X[T[t]], Y[T[t]], X[T[t + 1]], Y[T[t + 1]], X[T[t + 2]], Y[T[t + 2]]));
        return a;
    }

    public double Area3D()
    {
        double a = 0;
        for (int t = 0; t < T.Length; t += 3)
        {
            var p0 = V(T[t]); var p1 = V(T[t + 1]); var p2 = V(T[t + 2]);
            a += 0.5 * (p1 - p0).Cross(p2 - p0).Length;
        }
        return a;
    }

    public TriangleIndex Index => _index ??= new TriangleIndex(this);

    /// <summary>Elevation at XY, or NaN outside the surface.</summary>
    public double ZAt(double x, double y) => Index.ZAt(x, y);

    /// <summary>Remove triangles where mask[t] is true; vertices are compacted.</summary>
    public Tin RemoveTriangles(bool[] removeMask)
    {
        var keep = new List<int>(T.Length);
        for (int t = 0; t < TriangleCount; t++)
            if (!removeMask[t]) { keep.Add(T[3 * t]); keep.Add(T[3 * t + 1]); keep.Add(T[3 * t + 2]); }
        return WithTriangles(keep.ToArray()).Compact();
    }

    public Tin WithTriangles(int[] tris) => new(X, Y, Z, tris);

    /// <summary>Drop vertices not referenced by any triangle.</summary>
    public Tin Compact()
    {
        var used = UsedVertices();
        var map = new int[X.Length];
        int n = 0;
        for (int i = 0; i < X.Length; i++) map[i] = used[i] ? n++ : -1;
        if (n == X.Length) return this;
        var x = new double[n]; var y = new double[n]; var z = new double[n];
        for (int i = 0; i < X.Length; i++) if (map[i] >= 0) { x[map[i]] = X[i]; y[map[i]] = Y[i]; z[map[i]] = Z[i]; }
        var t = new int[T.Length];
        for (int i = 0; i < T.Length; i++) t[i] = map[T[i]];
        return new Tin(x, y, z, t);
    }

    public (double x, double y) Centroid(int t)
    {
        int a = T[3 * t], b = T[3 * t + 1], c = T[3 * t + 2];
        return ((X[a] + X[b] + X[c]) / 3, (Y[a] + Y[b] + Y[c]) / 3);
    }

    public double MaxEdge2D(int t)
    {
        int a = T[3 * t], b = T[3 * t + 1], c = T[3 * t + 2];
        double e1 = Math.Sqrt(Sq(X[a] - X[b]) + Sq(Y[a] - Y[b]));
        double e2 = Math.Sqrt(Sq(X[b] - X[c]) + Sq(Y[b] - Y[c]));
        double e3 = Math.Sqrt(Sq(X[c] - X[a]) + Sq(Y[c] - Y[a]));
        return Math.Max(e1, Math.Max(e2, e3));
    }

    private static double Sq(double v) => v * v;

    /// <summary>Boundary loops as vertex index lists (outer boundaries CCW, holes CW).</summary>
    public List<List<int>> BoundaryLoops()
    {
        // directed edge counts: boundary edges are those whose reverse doesn't exist
        var edges = new HashSet<long>(LongKeyComparer.Instance);
        for (int t = 0; t < T.Length; t += 3)
            for (int k = 0; k < 3; k++)
                edges.Add(EdgeKey(T[t + k], T[t + (k + 1) % 3]));
        var next = new Dictionary<int, List<int>>();
        for (int t = 0; t < T.Length; t += 3)
            for (int k = 0; k < 3; k++)
            {
                int a = T[t + k], b = T[t + (k + 1) % 3];
                if (!edges.Contains(EdgeKey(b, a)))
                {
                    if (!next.TryGetValue(a, out var l)) next[a] = l = new List<int>(1);
                    l.Add(b);
                }
            }
        var loops = new List<List<int>>();
        while (next.Count > 0)
        {
            int start = next.Keys.First();
            var loop = new List<int>();
            int cur = start, prev = -1;
            var pos = new Dictionary<int, int>();
            int guard = 0;
            while (guard++ < 10_000_000)
            {
                if (pos.TryGetValue(cur, out var p0))
                {
                    // revisited a pinch vertex: split off the inner loop to keep loops simple
                    var sub = loop.GetRange(p0, loop.Count - p0);
                    if (sub.Count >= 3) loops.Add(sub);
                    for (int k = p0 + 1; k < loop.Count; k++) pos.Remove(loop[k]);
                    loop.RemoveRange(p0, loop.Count - p0);
                }
                pos[cur] = loop.Count;
                loop.Add(cur);
                if (!next.TryGetValue(cur, out var outs) || outs.Count == 0) break;
                int pick = outs.Count - 1;
                if (outs.Count > 1 && prev >= 0)
                {
                    // pinch vertex: continue along the sharpest left turn
                    double best = double.NegativeInfinity;
                    double ix = X[cur] - X[prev], iy = Y[cur] - Y[prev];
                    for (int k = 0; k < outs.Count; k++)
                    {
                        double ox = X[outs[k]] - X[cur], oy = Y[outs[k]] - Y[cur];
                        double ang = Math.Atan2(ix * oy - iy * ox, ix * ox + iy * oy);
                        if (ang > best) { best = ang; pick = k; }
                    }
                }
                int nxt = outs[pick];
                outs.RemoveAt(pick);
                if (outs.Count == 0) next.Remove(cur);
                prev = cur;
                cur = nxt;
                if (cur == start) break;
            }
            if (loop.Count >= 3) loops.Add(loop);
        }
        return loops;
    }

    public static long EdgeKey(int a, int b) => ((long)a << 32) | (uint)b;

    public double LoopSignedArea(List<int> loop)
    {
        double a = 0;
        for (int i = 0, j = loop.Count - 1; i < loop.Count; j = i++)
            a += X[loop[j]] * Y[loop[i]] - X[loop[i]] * Y[loop[j]];
        return a / 2;
    }

    public (double min, double max) ZRange()
    {
        double mn = double.MaxValue, mx = double.MinValue;
        foreach (var v in T) { if (Z[v] < mn) mn = Z[v]; if (Z[v] > mx) mx = Z[v]; }
        return T.Length == 0 ? (0, 0) : (mn, mx);
    }

    /// <summary>Ray-surface intersection (Möller–Trumbore). Returns distance or NaN.</summary>
    public double Raycast(Vec3 origin, Vec3 dir)
    {
        double best = double.NaN;
        for (int t = 0; t < T.Length; t += 3)
        {
            var v0 = V(T[t]); var v1 = V(T[t + 1]); var v2 = V(T[t + 2]);
            var e1 = v1 - v0; var e2 = v2 - v0;
            var p = dir.Cross(e2);
            double det = e1.Dot(p);
            if (Math.Abs(det) < 1e-12) continue;
            double inv = 1 / det;
            var s = origin - v0;
            double u = s.Dot(p) * inv; if (u < 0 || u > 1) continue;
            var q = s.Cross(e1);
            double v = dir.Dot(q) * inv; if (v < 0 || u + v > 1) continue;
            double d = e2.Dot(q) * inv;
            if (d > 0 && (double.IsNaN(best) || d < best)) best = d;
        }
        return best;
    }
}

/// <summary>Uniform 2D grid over triangle bounding boxes for fast point location.</summary>
public sealed class TriangleIndex
{
    private readonly Tin _tin;
    private readonly double _x0, _y0, _cell;
    private readonly int _nx, _ny;
    private readonly int[] _cellStart;
    private readonly int[] _items;

    public TriangleIndex(Tin tin)
    {
        _tin = tin;
        var b = tin.Bounds();
        if (b.IsEmpty) { _nx = _ny = 1; _cellStart = [0, 0]; _items = []; _cell = 1; return; }
        int nt = Math.Max(1, tin.TriangleCount);
        double area = Math.Max(1e-9, b.SizeX * b.SizeY);
        _cell = Math.Max(1e-6, Math.Sqrt(area / nt) * 2.0);
        _x0 = b.MinX; _y0 = b.MinY;
        _nx = Math.Max(1, (int)Math.Ceiling(b.SizeX / _cell) + 1);
        _ny = Math.Max(1, (int)Math.Ceiling(b.SizeY / _cell) + 1);
        while ((long)_nx * _ny > 50_000_000) { _cell *= 2; _nx = _nx / 2 + 1; _ny = _ny / 2 + 1; }
        var counts = new int[_nx * _ny + 1];
        var T = tin.T; var X = tin.X; var Y = tin.Y;
        for (int pass = 0; pass < 2; pass++)
        {
            int[]? fill = pass == 1 ? new int[_nx * _ny] : null;
            for (int t = 0; t < T.Length; t += 3)
            {
                double minX = Math.Min(X[T[t]], Math.Min(X[T[t + 1]], X[T[t + 2]]));
                double maxX = Math.Max(X[T[t]], Math.Max(X[T[t + 1]], X[T[t + 2]]));
                double minY = Math.Min(Y[T[t]], Math.Min(Y[T[t + 1]], Y[T[t + 2]]));
                double maxY = Math.Max(Y[T[t]], Math.Max(Y[T[t + 1]], Y[T[t + 2]]));
                int ix0 = Cx(minX), ix1 = Cx(maxX), iy0 = Cy(minY), iy1 = Cy(maxY);
                for (int iy = iy0; iy <= iy1; iy++)
                    for (int ix = ix0; ix <= ix1; ix++)
                    {
                        int c = iy * _nx + ix;
                        if (pass == 0) counts[c + 1]++;
                        else _items![_cellStart![c] + fill![c]++] = t / 3;
                    }
            }
            if (pass == 0)
            {
                for (int i = 1; i < counts.Length; i++) counts[i] += counts[i - 1];
                _cellStart = counts;
                _items = new int[counts[^1]];
            }
        }
        _cellStart ??= counts;
        _items ??= [];
    }

    private int Cx(double x) => Math.Clamp((int)((x - _x0) / _cell), 0, _nx - 1);
    private int Cy(double y) => Math.Clamp((int)((y - _y0) / _cell), 0, _ny - 1);

    /// <summary>Find triangle containing (x,y); returns -1 if none.</summary>
    public int Locate(double x, double y, out double w0, out double w1, out double w2)
    {
        w0 = w1 = w2 = 0;
        int ix = (int)((x - _x0) / _cell), iy = (int)((y - _y0) / _cell);
        if (ix < 0 || iy < 0 || ix >= _nx || iy >= _ny || _items.Length == 0) return -1;
        int c = iy * _nx + ix;
        var T = _tin.T; var X = _tin.X; var Y = _tin.Y;
        const double eps = -1e-9;
        for (int k = _cellStart[c]; k < _cellStart[c + 1]; k++)
        {
            int t = _items[k];
            int a = T[3 * t], b = T[3 * t + 1], cc = T[3 * t + 2];
            double ax = X[a], ay = Y[a], bx = X[b], by = Y[b], cx = X[cc], cy = Y[cc];
            double det = (by - cy) * (ax - cx) + (cx - bx) * (ay - cy);
            if (Math.Abs(det) < 1e-18) continue;
            double l0 = ((by - cy) * (x - cx) + (cx - bx) * (y - cy)) / det;
            double l1 = ((cy - ay) * (x - cx) + (ax - cx) * (y - cy)) / det;
            double l2 = 1 - l0 - l1;
            if (l0 >= eps && l1 >= eps && l2 >= eps)
            {
                w0 = l0; w1 = l1; w2 = l2;
                return t;
            }
        }
        return -1;
    }

    public double ZAt(double x, double y)
    {
        int t = Locate(x, y, out var w0, out var w1, out var w2);
        if (t < 0) return double.NaN;
        var T = _tin.T; var Z = _tin.Z;
        return w0 * Z[T[3 * t]] + w1 * Z[T[3 * t + 1]] + w2 * Z[T[3 * t + 2]];
    }
}
