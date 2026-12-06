using TerraSurvey.Core.PointClouds;

namespace TerraSurvey.Core.Surfaces;

/// <summary>Regular elevation grid; values at cell centres, NaN = no data.</summary>
public sealed class Grid2
{
    public double X0 { get; }
    public double Y0 { get; }
    public double Cell { get; }
    public int Nx { get; }
    public int Ny { get; }
    public float[] V { get; }

    public Grid2(double x0, double y0, double cell, int nx, int ny)
    {
        if ((long)nx * ny > 200_000_000) throw new InvalidOperationException("Сетка слишком большая — увеличьте размер ячейки");
        X0 = x0; Y0 = y0; Cell = cell; Nx = nx; Ny = ny;
        V = new float[nx * ny];
        Array.Fill(V, float.NaN);
    }

    public static Grid2 Cover(double minX, double minY, double maxX, double maxY, double cell)
    {
        int nx = Math.Max(1, (int)Math.Ceiling((maxX - minX) / cell));
        int ny = Math.Max(1, (int)Math.Ceiling((maxY - minY) / cell));
        return new Grid2(minX, minY, cell, nx, ny);
    }

    public double Cx(int ix) => X0 + (ix + 0.5) * Cell;
    public double Cy(int iy) => Y0 + (iy + 0.5) * Cell;
    public int Ix(double x) => (int)Math.Floor((x - X0) / Cell);
    public int Iy(double y) => (int)Math.Floor((y - Y0) / Cell);
    public bool InRange(int ix, int iy) => ix >= 0 && iy >= 0 && ix < Nx && iy < Ny;
    public float this[int ix, int iy] { get => V[iy * Nx + ix]; set => V[iy * Nx + ix] = value; }

    public Grid2 Clone()
    {
        var g = new Grid2(X0, Y0, Cell, Nx, Ny);
        Array.Copy(V, g.V, V.Length);
        return g;
    }

    /// <summary>Fill no-data cells by averaging valid neighbours, repeated <paramref name="iterations"/> times.</summary>
    public int FillGaps(int iterations, int minNeighbours = 3)
    {
        int filledTotal = 0;
        for (int it = 0; it < iterations; it++)
        {
            var src = (float[])V.Clone();
            int filled = 0;
            Parallel.For(0, Ny, () => 0, (iy, _, local) =>
            {
                for (int ix = 0; ix < Nx; ix++)
                {
                    if (!float.IsNaN(src[iy * Nx + ix])) continue;
                    double s = 0; int n = 0;
                    for (int dy = -1; dy <= 1; dy++)
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int jx = ix + dx, jy = iy + dy;
                            if (jx < 0 || jy < 0 || jx >= Nx || jy >= Ny) continue;
                            float v = src[jy * Nx + jx];
                            if (!float.IsNaN(v)) { s += v; n++; }
                        }
                    if (n >= minNeighbours) { V[iy * Nx + ix] = (float)(s / n); local++; }
                }
                return local;
            }, l => Interlocked.Add(ref filled, l));
            filledTotal += filled;
            if (filled == 0) break;
        }
        return filledTotal;
    }

    /// <summary>Bilinear sample (falls back to nearest valid corner); NaN outside.</summary>
    public double Sample(double x, double y)
    {
        double fx = (x - X0) / Cell - 0.5, fy = (y - Y0) / Cell - 0.5;
        int ix = (int)Math.Floor(fx), iy = (int)Math.Floor(fy);
        double tx = fx - ix, ty = fy - iy;
        double s = 0, w = 0;
        for (int dy = 0; dy <= 1; dy++)
            for (int dx = 0; dx <= 1; dx++)
            {
                int jx = Math.Clamp(ix + dx, 0, Nx - 1), jy = Math.Clamp(iy + dy, 0, Ny - 1);
                float v = V[jy * Nx + jx];
                if (float.IsNaN(v)) continue;
                double ww = (dx == 0 ? 1 - tx : tx) * (dy == 0 ? 1 - ty : ty);
                s += v * ww; w += ww;
            }
        if (x < X0 || y < Y0 || x > X0 + Nx * Cell || y > Y0 + Ny * Cell) return double.NaN;
        return w > 1e-12 ? s / w : double.NaN;
    }

    /// <summary>Converts the grid into a TIN (two triangles per complete cell quad; one where 3 corners valid).</summary>
    public Tin ToTin()
    {
        var map = new int[V.Length];
        int n = 0;
        for (int i = 0; i < V.Length; i++) map[i] = float.IsNaN(V[i]) ? -1 : n++;
        var x = new double[n]; var y = new double[n]; var z = new double[n];
        for (int iy = 0; iy < Ny; iy++)
            for (int ix = 0; ix < Nx; ix++)
            {
                int k = map[iy * Nx + ix];
                if (k < 0) continue;
                x[k] = Cx(ix); y[k] = Cy(iy); z[k] = V[iy * Nx + ix];
            }
        var tris = new List<int>(n * 6);
        for (int iy = 0; iy < Ny - 1; iy++)
            for (int ix = 0; ix < Nx - 1; ix++)
            {
                int a = map[iy * Nx + ix], b = map[iy * Nx + ix + 1], c = map[(iy + 1) * Nx + ix + 1], d = map[(iy + 1) * Nx + ix];
                int valid = (a >= 0 ? 1 : 0) + (b >= 0 ? 1 : 0) + (c >= 0 ? 1 : 0) + (d >= 0 ? 1 : 0);
                if (valid == 4) { tris.Add(a); tris.Add(b); tris.Add(c); tris.Add(a); tris.Add(c); tris.Add(d); }
                else if (valid == 3)
                {
                    if (a < 0) { tris.Add(b); tris.Add(c); tris.Add(d); }
                    else if (b < 0) { tris.Add(a); tris.Add(c); tris.Add(d); }
                    else if (c < 0) { tris.Add(a); tris.Add(b); tris.Add(d); }
                    else { tris.Add(a); tris.Add(b); tris.Add(c); }
                }
            }
        return new Tin(x, y, z, tris.ToArray()).Compact();
    }
}

/// <summary>2D bucket index of sample points for nearest-neighbour interpolation.</summary>
public sealed class PointGrid2D
{
    private readonly double[] _x, _y, _z;
    private readonly double _x0, _y0, _cell;
    private readonly int _nx, _ny;
    private readonly int[] _start, _items;

    public PointGrid2D(double[] x, double[] y, double[] z, double cell)
    {
        _x = x; _y = y; _z = z;
        double minX = x.Min(), minY = y.Min(), maxX = x.Max(), maxY = y.Max();
        _cell = cell; _x0 = minX; _y0 = minY;
        _nx = Math.Max(1, (int)((maxX - minX) / cell) + 1);
        _ny = Math.Max(1, (int)((maxY - minY) / cell) + 1);
        while ((long)_nx * _ny > 50_000_000) { _cell *= 2; _nx = _nx / 2 + 1; _ny = _ny / 2 + 1; }
        _start = new int[_nx * _ny + 1];
        var cellOf = new int[x.Length];
        for (int i = 0; i < x.Length; i++)
        {
            int c = Math.Min(_ny - 1, (int)((y[i] - _y0) / _cell)) * _nx + Math.Min(_nx - 1, (int)((x[i] - _x0) / _cell));
            cellOf[i] = c; _start[c + 1]++;
        }
        for (int i = 1; i < _start.Length; i++) _start[i] += _start[i - 1];
        _items = new int[x.Length];
        var fill = new int[_nx * _ny];
        for (int i = 0; i < x.Length; i++) _items[_start[cellOf[i]] + fill[cellOf[i]]++] = i;
    }

    public double Cell => _cell;

    /// <summary>Inverse distance weighting with k nearest points inside radius.</summary>
    public double Idw(double x, double y, int k, double radius, double power, KnnBuffer buf)
    {
        buf.Clear();
        int cx = (int)Math.Floor((x - _x0) / _cell), cy = (int)Math.Floor((y - _y0) / _cell);
        int rings = Math.Max(1, (int)Math.Ceiling(radius / _cell));
        double r2 = radius * radius;
        for (int r = 0; r <= rings; r++)
        {
            for (int iy = cy - r; iy <= cy + r; iy++)
            {
                if (iy < 0 || iy >= _ny) continue;
                bool edgeRow = iy == cy - r || iy == cy + r;
                for (int ix = cx - r; ix <= cx + r; ix += (edgeRow || r == 0) ? 1 : 2 * r)
                {
                    if (ix < 0 || ix >= _nx) continue;
                    int c = iy * _nx + ix;
                    for (int j = _start[c]; j < _start[c + 1]; j++)
                    {
                        int p = _items[j];
                        double dx = _x[p] - x, dy = _y[p] - y;
                        double d2 = dx * dx + dy * dy;
                        if (d2 <= r2) buf.Offer(p, d2);
                    }
                }
            }
            if (buf.Count == buf.K && buf.Worst <= (r * _cell) * (r * _cell)) break;
        }
        if (buf.Count == 0) return double.NaN;
        double s = 0, w = 0;
        for (int i = 0; i < buf.Count; i++)
        {
            double d2 = buf.D2[i];
            if (d2 < 1e-12) return _z[buf.Idx[i]];
            double ww = 1.0 / Math.Pow(d2, power / 2);
            s += ww * _z[buf.Idx[i]]; w += ww;
        }
        return s / w;
    }
}

public static class Rasterize
{
    public enum Mode { Min, Max, Mean }

    public static Grid2 FromCloud(PointCloud pc, double cell, Mode mode, bool[]? use = null)
    {
        var b = pc.Bounds();
        var g = Grid2.Cover(b.MinX, b.MinY, b.MaxX + cell * 1e-6, b.MaxY + cell * 1e-6, cell);
        int[]? cnt = mode == Mode.Mean ? new int[g.V.Length] : null;
        double[]? sum = mode == Mode.Mean ? new double[g.V.Length] : null;
        for (int i = 0; i < pc.Count; i++)
        {
            if (use != null && !use[i]) continue;
            int ix = Math.Clamp(g.Ix(pc.X[i]), 0, g.Nx - 1), iy = Math.Clamp(g.Iy(pc.Y[i]), 0, g.Ny - 1);
            int k = iy * g.Nx + ix;
            float z = pc.Z[i];
            switch (mode)
            {
                case Mode.Min: if (float.IsNaN(g.V[k]) || z < g.V[k]) g.V[k] = z; break;
                case Mode.Max: if (float.IsNaN(g.V[k]) || z > g.V[k]) g.V[k] = z; break;
                default: sum![k] += z; cnt![k]++; break;
            }
        }
        if (mode == Mode.Mean)
            for (int k = 0; k < g.V.Length; k++) if (cnt![k] > 0) g.V[k] = (float)(sum![k] / cnt[k]);
        return g;
    }
}

/// <summary>
/// Progressive morphological ground filter (Zhang et al., 2003) on a minimum-elevation raster.
/// </summary>
public sealed class GroundFilterOptions
{
    public double Cell { get; set; } = 1.0;
    public double MaxWindow { get; set; } = 24.0;
    public double Slope { get; set; } = 0.25;
    public double InitialDh { get; set; } = 0.3;
    public double MaxDh { get; set; } = 4.0;
    public double FinalTolerance { get; set; } = 0.35;
}

public static class GroundFilter
{
    public static bool[] Classify(PointCloud pc, GroundFilterOptions o, bool[]? candidates = null)
    {
        var zmin = Rasterize.FromCloud(pc, o.Cell, Rasterize.Mode.Min, candidates);
        var occupied = zmin.V.Select(v => !float.IsNaN(v)).ToArray();
        var surf = zmin.Clone();
        surf.FillGaps(10_000, 1);
        var nonGround = new bool[surf.V.Length];

        int prevW = 1;
        for (int k = 1; ; k *= 2)
        {
            int w = 2 * k + 1;
            if ((w - 2) * o.Cell > o.MaxWindow && k > 1) break;
            var opened = Dilate(Erode(surf.V, surf.Nx, surf.Ny, k), surf.Nx, surf.Ny, k);
            double dh = prevW == 1 ? o.InitialDh : Math.Min(o.MaxDh, o.Slope * (w - prevW) * o.Cell + o.InitialDh);
            for (int i = 0; i < surf.V.Length; i++)
                if (surf.V[i] - opened[i] > dh) nonGround[i] = true;
            Array.Copy(opened, surf.V, opened.Length);
            prevW = w;
            if (k > 4096) break;
        }

        var reference = new Grid2(zmin.X0, zmin.Y0, zmin.Cell, zmin.Nx, zmin.Ny);
        for (int i = 0; i < reference.V.Length; i++)
            if (occupied[i] && !nonGround[i]) reference.V[i] = zmin.V[i];
        reference.FillGaps(10_000, 1);

        var ground = new bool[pc.Count];
        Parallel.For(0, pc.Count, i =>
        {
            if (candidates != null && !candidates[i]) return;
            double r = reference.Sample(pc.X[i], pc.Y[i]);
            ground[i] = !double.IsNaN(r) && Math.Abs(pc.Z[i] - r) <= o.FinalTolerance;
        });
        return ground;
    }

    private static float[] Erode(float[] src, int nx, int ny, int r) => Filter(src, nx, ny, r, true);
    private static float[] Dilate(float[] src, int nx, int ny, int r) => Filter(src, nx, ny, r, false);

    /// <summary>Separable square min/max filter of half-size r.</summary>
    private static float[] Filter(float[] src, int nx, int ny, int r, bool min)
    {
        var tmp = new float[src.Length];
        var dst = new float[src.Length];
        Parallel.For(0, ny, iy =>
        {
            int row = iy * nx;
            for (int ix = 0; ix < nx; ix++)
            {
                float best = min ? float.MaxValue : float.MinValue;
                int a = Math.Max(0, ix - r), b = Math.Min(nx - 1, ix + r);
                for (int j = a; j <= b; j++) { float v = src[row + j]; if (float.IsNaN(v)) continue; best = min ? Math.Min(best, v) : Math.Max(best, v); }
                tmp[row + ix] = best;
            }
        });
        Parallel.For(0, nx, ix =>
        {
            for (int iy = 0; iy < ny; iy++)
            {
                float best = min ? float.MaxValue : float.MinValue;
                int a = Math.Max(0, iy - r), b = Math.Min(ny - 1, iy + r);
                for (int j = a; j <= b; j++) { float v = tmp[j * nx + ix]; best = min ? Math.Min(best, v) : Math.Max(best, v); }
                dst[iy * nx + ix] = best;
            }
        });
        return dst;
    }
}
