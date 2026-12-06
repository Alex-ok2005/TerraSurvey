using TerraSurvey.Core.Geometry;

namespace TerraSurvey.Core.PointClouds;

/// <summary>Clipping state: limit box, clip plane and section slab (all in local coordinates).</summary>
public sealed class ClipState
{
    public bool Enabled { get; set; } = true;

    public bool BoxEnabled { get; set; }
    public double[] BoxMin { get; set; } = [0, 0, 0];
    public double[] BoxMax { get; set; } = [0, 0, 0];
    public bool BoxInvert { get; set; }

    /// <summary>Points with n·p &gt; d are clipped away.</summary>
    public bool PlaneEnabled { get; set; }
    public double[] PlaneNormal { get; set; } = [0, 0, 1];
    public double PlaneD { get; set; }

    /// <summary>Only points within |n·(p-o)| &lt;= thickness/2 are kept.</summary>
    public bool SectionEnabled { get; set; }
    public double[] SectionOrigin { get; set; } = [0, 0, 0];
    public double[] SectionNormal { get; set; } = [1, 0, 0];
    public double SectionThickness { get; set; } = 1;

    public bool Passes(double x, double y, double z)
    {
        if (!Enabled) return true;
        if (BoxEnabled)
        {
            bool inside = x >= BoxMin[0] && x <= BoxMax[0] && y >= BoxMin[1] && y <= BoxMax[1] && z >= BoxMin[2] && z <= BoxMax[2];
            if (inside == BoxInvert) return false;
        }
        if (PlaneEnabled)
        {
            if (PlaneNormal[0] * x + PlaneNormal[1] * y + PlaneNormal[2] * z > PlaneD) return false;
        }
        if (SectionEnabled)
        {
            double d = SectionNormal[0] * (x - SectionOrigin[0]) + SectionNormal[1] * (y - SectionOrigin[1]) + SectionNormal[2] * (z - SectionOrigin[2]);
            if (Math.Abs(d) > SectionThickness * 0.5) return false;
        }
        return true;
    }

    public bool IsActive => Enabled && (BoxEnabled || PlaneEnabled || SectionEnabled);
}

/// <summary>Display filter (by class, elevation and intensity).</summary>
public sealed class PointFilter
{
    public int[]? VisibleClasses { get; set; }
    public double? ZMin { get; set; }
    public double? ZMax { get; set; }
    public int? IntensityMin { get; set; }
    public int? IntensityMax { get; set; }
    public bool FirstReturnOnly { get; set; }

    public Func<PointCloud, int, bool> Compile()
    {
        bool[]? cls = null;
        if (VisibleClasses != null)
        {
            cls = new bool[256];
            foreach (var c in VisibleClasses) if (c is >= 0 and < 256) cls[c] = true;
        }
        double zmin = ZMin ?? double.NegativeInfinity, zmax = ZMax ?? double.PositiveInfinity;
        int imin = IntensityMin ?? int.MinValue, imax = IntensityMax ?? int.MaxValue;
        bool first = FirstReturnOnly;
        return (pc, i) =>
        {
            if (cls != null && !cls[pc.Classification[i]]) return false;
            float z = pc.Z[i];
            if (z < zmin || z > zmax) return false;
            int it = pc.Intensity[i];
            if (it < imin || it > imax) return false;
            if (first && pc.ReturnNumber[i] > 1) return false;
            return true;
        };
    }
}

public static class PointCloudOps
{
    /// <summary>Mask of points visible under clipping + filter.</summary>
    public static bool[] VisibleMask(PointCloud pc, ClipState? clip, PointFilter? filter)
    {
        var mask = new bool[pc.Count];
        var f = filter?.Compile();
        Parallel.For(0, pc.Count, i =>
        {
            bool ok = clip == null || clip.Passes(pc.X[i], pc.Y[i], pc.Z[i]);
            if (ok && f != null) ok = f(pc, i);
            mask[i] = ok;
        });
        return mask;
    }

    /// <summary>
    /// Select points whose projection by a column-major 4x4 view-projection matrix falls inside a polygon given
    /// in normalised device coordinates. Only points passing <paramref name="visible"/> are considered.
    /// </summary>
    public static bool[] SelectByScreenPolygon(PointCloud pc, double[] mvp, IReadOnlyList<Vec2> polyNdc, bool[]? visible)
    {
        if (mvp.Length != 16) throw new ArgumentException("Матрица должна содержать 16 элементов");
        var tester = new Poly2.Tester(polyNdc);
        var sel = new bool[pc.Count];
        double[] m = mvp;
        Parallel.For(0, pc.Count, i =>
        {
            if (visible != null && !visible[i]) return;
            double x = pc.X[i], y = pc.Y[i], z = pc.Z[i];
            double cx = m[0] * x + m[4] * y + m[8] * z + m[12];
            double cy = m[1] * x + m[5] * y + m[9] * z + m[13];
            double cw = m[3] * x + m[7] * y + m[11] * z + m[15];
            if (cw <= 1e-9) return;
            double nx = cx / cw, ny = cy / cw;
            if (nx < -1 || nx > 1 || ny < -1 || ny > 1) return;
            sel[i] = tester.Contains(nx, ny);
        });
        return sel;
    }

    public static bool[] SelectByPolygonXY(PointCloud pc, IReadOnlyList<Vec2> poly, bool[]? visible)
    {
        var tester = new Poly2.Tester(poly);
        var sel = new bool[pc.Count];
        Parallel.For(0, pc.Count, i =>
        {
            if (visible != null && !visible[i]) return;
            sel[i] = tester.Contains(pc.X[i], pc.Y[i]);
        });
        return sel;
    }

    /// <summary>Voxel-grid reduction: keeps the point nearest to each occupied voxel centre.</summary>
    public static PointCloud VoxelDownsample(PointCloud pc, double voxel)
    {
        if (voxel <= 0) throw new ArgumentException("Размер вокселя должен быть > 0");
        if (pc.Count == 0) return pc;
        var b = pc.Bounds();
        var keys = new long[pc.Count];
        var idx = new int[pc.Count];
        Parallel.For(0, pc.Count, i =>
        {
            long ix = (long)((pc.X[i] - b.MinX) / voxel), iy = (long)((pc.Y[i] - b.MinY) / voxel), iz = (long)((pc.Z[i] - b.MinZ) / voxel);
            keys[i] = (ix << 42) | (iy << 21) | iz;
            idx[i] = i;
        });
        Array.Sort(keys, idx);
        var keep = new List<int>(pc.Count / 4);
        int s = 0;
        while (s < keys.Length)
        {
            int e = s;
            while (e < keys.Length && keys[e] == keys[s]) e++;
            long k = keys[s];
            double cx = b.MinX + (((k >> 42) & 0x1FFFFF) + 0.5) * voxel;
            double cy = b.MinY + (((k >> 21) & 0x1FFFFF) + 0.5) * voxel;
            double cz = b.MinZ + ((k & 0x1FFFFF) + 0.5) * voxel;
            int best = idx[s]; double bd = double.MaxValue;
            for (int j = s; j < e; j++)
            {
                int p = idx[j];
                double dx = pc.X[p] - cx, dy = pc.Y[p] - cy, dz = pc.Z[p] - cz;
                double d = dx * dx + dy * dy + dz * dz;
                if (d < bd) { bd = d; best = p; }
            }
            keep.Add(best);
            s = e;
        }
        keep.Sort();
        return pc.Subset(keep);
    }

    /// <summary>Keeps every n-th point.</summary>
    public static PointCloud EveryNth(PointCloud pc, int n)
    {
        if (n < 1) throw new ArgumentException("Шаг должен быть ≥ 1");
        var keep = new List<int>(pc.Count / n + 1);
        for (int i = 0; i < pc.Count; i += n) keep.Add(i);
        return pc.Subset(keep);
    }

    /// <summary>Random reduction to a fraction (0..1] with fixed seed for reproducibility.</summary>
    public static PointCloud RandomReduce(PointCloud pc, double fraction, int seed = 42)
    {
        if (fraction <= 0 || fraction > 1) throw new ArgumentException("Доля должна быть в (0; 1]");
        var rnd = new Random(seed);
        var mask = new bool[pc.Count];
        for (int i = 0; i < pc.Count; i++) mask[i] = rnd.NextDouble() < fraction;
        return pc.Subset(mask);
    }

    /// <summary>Statistical outlier removal: returns mask of outliers.</summary>
    public static bool[] StatisticalOutliers(PointCloud pc, int k = 12, double stdMultiplier = 2.0)
    {
        var outliers = new bool[pc.Count];
        if (pc.Count <= k) return outliers;
        var index = new VoxelHash(pc, k);
        var meanDist = new double[pc.Count];
        Parallel.For(0, pc.Count, () => new KnnBuffer(k), (i, _, buf) =>
        {
            index.Knn(i, buf);
            double s = 0;
            for (int j = 0; j < buf.Count; j++) s += Math.Sqrt(buf.D2[j]);
            meanDist[i] = buf.Count > 0 ? s / buf.Count : double.MaxValue;
            return buf;
        }, _ => { });
        double mean = 0, n = 0;
        foreach (var d in meanDist) if (d < double.MaxValue) { mean += d; n++; }
        mean /= Math.Max(1, n);
        double var = 0;
        foreach (var d in meanDist) if (d < double.MaxValue) var += (d - mean) * (d - mean);
        double std = Math.Sqrt(var / Math.Max(1, n));
        double thr = mean + stdMultiplier * std;
        for (int i = 0; i < pc.Count; i++) outliers[i] = meanDist[i] > thr;
        return outliers;
    }

    /// <summary>Radius outlier removal: points with fewer than minNeighbors within radius are outliers.</summary>
    public static bool[] IsolatedPoints(PointCloud pc, double radius, int minNeighbors)
    {
        var outliers = new bool[pc.Count];
        var index = new VoxelHash(pc, cellSize: radius);
        double r2 = radius * radius;
        Parallel.For(0, pc.Count, i => { outliers[i] = index.CountWithin(i, r2, minNeighbors) < minNeighbors; });
        return outliers;
    }

    /// <summary>Lowest point per XY cell (useful for terrain thinning).</summary>
    public static int[] GridThinLowest(PointCloud pc, double cell, bool[]? use = null)
    {
        var b = pc.Bounds();
        var best = new Dictionary<long, int>(LongKeyComparer.Instance);
        for (int i = 0; i < pc.Count; i++)
        {
            if (use != null && !use[i]) continue;
            long ix = (long)((pc.X[i] - b.MinX) / cell), iy = (long)((pc.Y[i] - b.MinY) / cell);
            long key = (ix << 32) | iy;
            if (!best.TryGetValue(key, out var j) || pc.Z[i] < pc.Z[j]) best[key] = i;
        }
        var r = best.Values.ToArray();
        Array.Sort(r);
        return r;
    }

    public static double[] ZRange(PointCloud pc)
    {
        if (pc.Count == 0) return [0, 0];
        float mn = float.MaxValue, mx = float.MinValue;
        for (int i = 0; i < pc.Count; i++) { if (pc.Z[i] < mn) mn = pc.Z[i]; if (pc.Z[i] > mx) mx = pc.Z[i]; }
        return [mn, mx];
    }

    public static Dictionary<int, int> ClassHistogram(PointCloud pc)
    {
        var h = new int[256];
        for (int i = 0; i < pc.Count; i++) h[pc.Classification[i]]++;
        var d = new Dictionary<int, int>();
        for (int c = 0; c < 256; c++) if (h[c] > 0) d[c] = h[c];
        return d;
    }
}

public sealed class KnnBuffer
{
    public readonly double[] D2; public readonly int[] Idx; public int Count; public readonly int K;
    public KnnBuffer(int k) { K = k; D2 = new double[k]; Idx = new int[k]; }
    public void Clear() => Count = 0;
    public double Worst => Count < K ? double.MaxValue : D2[Count - 1];
    public void Offer(int i, double d2)
    {
        if (Count == K && d2 >= D2[K - 1]) return;
        int p = Count < K ? Count++ : K - 1;
        while (p > 0 && D2[p - 1] > d2) { D2[p] = D2[p - 1]; Idx[p] = Idx[p - 1]; p--; }
        D2[p] = d2; Idx[p] = i;
    }
}

/// <summary>Uniform 3D hash grid for neighbour queries.</summary>
public sealed class VoxelHash
{
    private readonly PointCloud _pc;
    private readonly double _h, _x0, _y0, _z0;
    private readonly int[] _order;
    private readonly Dictionary<long, (int start, int count)> _cells;

    public VoxelHash(PointCloud pc, int targetK = 12, double cellSize = 0)
    {
        _pc = pc;
        var b = pc.Bounds();
        _x0 = b.MinX; _y0 = b.MinY; _z0 = b.MinZ;
        if (cellSize <= 0)
        {
            double area = Math.Max(1e-6, b.SizeX * b.SizeY);
            cellSize = Math.Sqrt(area * targetK / Math.Max(1, pc.Count));
            if (cellSize <= 0 || !double.IsFinite(cellSize)) cellSize = 1;
        }
        _h = cellSize;
        var keys = new long[pc.Count];
        _order = new int[pc.Count];
        for (int i = 0; i < pc.Count; i++) { keys[i] = Key(Cell(pc.X[i], _x0), Cell(pc.Y[i], _y0), Cell(pc.Z[i], _z0)); _order[i] = i; }
        Array.Sort(keys, _order);
        _cells = new Dictionary<long, (int, int)>(LongKeyComparer.Instance);
        int s = 0;
        while (s < keys.Length)
        {
            int e = s; while (e < keys.Length && keys[e] == keys[s]) e++;
            _cells[keys[s]] = (s, e - s);
            s = e;
        }
    }

    private int Cell(double v, double o) => (int)Math.Floor((v - o) / _h);
    private static long Key(int ix, int iy, int iz) => ((long)(ix + 1048576) << 42) | ((long)(iy + 1048576) << 21) | (long)(iz + 1048576);

    public void Knn(int i, KnnBuffer buf)
    {
        buf.Clear();
        double x = _pc.X[i], y = _pc.Y[i], z = _pc.Z[i];
        int cx = Cell(x, _x0), cy = Cell(y, _y0), cz = Cell(z, _z0);
        for (int r = 1; r <= 3; r++)
        {
            buf.Clear();
            for (int dx = -r; dx <= r; dx++)
            for (int dy = -r; dy <= r; dy++)
            for (int dz = -r; dz <= r; dz++)
            {
                if (!_cells.TryGetValue(Key(cx + dx, cy + dy, cz + dz), out var c)) continue;
                for (int j = c.start; j < c.start + c.count; j++)
                {
                    int p = _order[j]; if (p == i) continue;
                    double ddx = _pc.X[p] - x, ddy = _pc.Y[p] - y, ddz = _pc.Z[p] - z;
                    buf.Offer(p, ddx * ddx + ddy * ddy + ddz * ddz);
                }
            }
            double reach = r * _h;
            if (buf.Count == buf.K && buf.Worst <= reach * reach) return;
        }
    }

    public int CountWithin(int i, double r2, int stopAt)
    {
        double x = _pc.X[i], y = _pc.Y[i], z = _pc.Z[i];
        int cx = Cell(x, _x0), cy = Cell(y, _y0), cz = Cell(z, _z0);
        int n = 0;
        for (int dx = -1; dx <= 1; dx++)
        for (int dy = -1; dy <= 1; dy++)
        for (int dz = -1; dz <= 1; dz++)
        {
            if (!_cells.TryGetValue(Key(cx + dx, cy + dy, cz + dz), out var c)) continue;
            for (int j = c.start; j < c.start + c.count; j++)
            {
                int p = _order[j]; if (p == i) continue;
                double ddx = _pc.X[p] - x, ddy = _pc.Y[p] - y, ddz = _pc.Z[p] - z;
                if (ddx * ddx + ddy * ddy + ddz * ddz <= r2 && ++n >= stopAt) return n;
            }
        }
        return n;
    }
}
