using TerraSurvey.Core.Geometry;
using TerraSurvey.Core.PointClouds;
using TerraSurvey.Core.Surfaces;

namespace TerraSurvey.Core.Analysis;

public sealed class VolumeResult
{
    public string Method { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>Выемка, м³ (материал выше базы / уменьшение).</summary>
    public double Cut { get; set; }
    /// <summary>Насыпь, м³ (материал ниже базы / увеличение).</summary>
    public double Fill { get; set; }
    public double Net => Fill - Cut;
    public double CutArea { get; set; }
    public double FillArea { get; set; }
    public double Area { get; set; }
    public double? BaseElevation { get; set; }
    public double[]? BasePlane { get; set; }
    public double? CellSize { get; set; }
    public double MinDz { get; set; }
    public double MaxDz { get; set; }
}

public enum StockpileBase { PerimeterPlane, PerimeterMin, PerimeterMean }

public static class VolumeCalculator
{
    /// <summary>
    /// Exact prism volumes between a TIN and a plane. Material above the plane is reported as Cut
    /// (срезать до отметки), the empty space below the plane as Fill (досыпать до отметки).
    /// </summary>
    public static VolumeResult SurfaceToPlane(Tin tin, PlaneZ plane, IReadOnlyList<Vec2>? boundary = null)
    {
        if (boundary != null) tin = SurfaceEdits.TrimOutside(tin, boundary);
        var X = tin.X; var Y = tin.Y; var Z = tin.Z; var T = tin.T;
        double cut = 0, fill = 0, ca = 0, fa = 0, area = 0, mn = double.MaxValue, mx = double.MinValue;
        object lk = new();
        Parallel.For(0, tin.TriangleCount, () => new double[7] { 0, 0, 0, 0, 0, double.MaxValue, double.MinValue }, (t, _, acc) =>
        {
            int a = T[3 * t], b = T[3 * t + 1], c = T[3 * t + 2];
            double A = Math.Abs(Geo.TriArea2D(X[a], Y[a], X[b], Y[b], X[c], Y[c]));
            if (A <= 0) return acc;
            double d0 = Z[a] - plane.Z(X[a], Y[a]), d1 = Z[b] - plane.Z(X[b], Y[b]), d2 = Z[c] - plane.Z(X[c], Y[c]);
            var (vp, ap) = PositivePart(A, d0, d1, d2);
            var (vn, an) = PositivePart(A, -d0, -d1, -d2);
            acc[0] += vp; acc[1] += vn; acc[2] += ap; acc[3] += an; acc[4] += A;
            acc[5] = Math.Min(acc[5], Math.Min(d0, Math.Min(d1, d2)));
            acc[6] = Math.Max(acc[6], Math.Max(d0, Math.Max(d1, d2)));
            return acc;
        }, acc =>
        {
            lock (lk) { cut += acc[0]; fill += acc[1]; ca += acc[2]; fa += acc[3]; area += acc[4]; mn = Math.Min(mn, acc[5]); mx = Math.Max(mx, acc[6]); }
        });
        return new VolumeResult
        {
            Method = "Призматический (точный)",
            Cut = cut, Fill = fill, CutArea = ca, FillArea = fa, Area = area,
            BasePlane = [plane.A, plane.B, plane.C],
            BaseElevation = plane.A == 0 && plane.B == 0 ? plane.C : null,
            MinDz = area > 0 ? mn : 0, MaxDz = area > 0 ? mx : 0
        };
    }

    /// <summary>
    /// ∫ max(d, 0) dA over a triangle of area A where d varies linearly; returns (volume, positive area).
    /// </summary>
    public static (double volume, double area) PositivePart(double A, double d0, double d1, double d2)
    {
        // sort descending p >= q >= r
        double p = d0, q = d1, r = d2;
        if (p < q) (p, q) = (q, p);
        if (q < r) (q, r) = (r, q);
        if (p < q) (p, q) = (q, p);
        if (r >= 0) return (A * (p + q + r) / 3, A);
        if (p <= 0) return (0, 0);
        if (q <= 0)
        {
            double den = (p - q) * (p - r);
            return (A * p * p * p / (3 * den), A * p * p / den);
        }
        double den2 = (p - r) * (q - r);
        double neg = A * (-r) * (-r) * (-r) / (3 * den2);
        double negArea = A * r * r / den2;
        return (A * (p + q + r) / 3 + neg, A - negArea);
    }

    /// <summary>Stockpile volume (насыпь): material above a base derived from the perimeter.</summary>
    public static VolumeResult Stockpile(Tin tin, IReadOnlyList<Vec2>? boundary, StockpileBase mode = StockpileBase.PerimeterPlane)
    {
        if (boundary != null) tin = SurfaceEdits.TrimOutside(tin, boundary);
        if (tin.TriangleCount == 0) throw new InvalidOperationException("Внутри границы нет треугольников");
        var perim = new List<Vec3>();
        if (boundary != null)
        {
            var dens = SurfaceEdits.Densify(boundary.Select(b => new Vec3(b.X, b.Y, 0)).ToList(), Math.Sqrt(tin.Area2D() / tin.TriangleCount) * 2, true);
            foreach (var p in dens)
            {
                double z = tin.ZAt(p.X, p.Y);
                if (!double.IsNaN(z)) perim.Add(new Vec3(p.X, p.Y, z));
            }
        }
        if (perim.Count < 3)
        {
            var loops = tin.BoundaryLoops();
            var outer = loops.OrderByDescending(l => tin.LoopSignedArea(l)).First();
            perim = outer.Select(tin.V).ToList();
        }
        PlaneZ plane = mode switch
        {
            StockpileBase.PerimeterMin => PlaneZ.Horizontal(perim.Min(p => p.Z)),
            StockpileBase.PerimeterMean => PlaneZ.Horizontal(perim.Average(p => p.Z)),
            _ => PlaneZ.Fit(perim)
        };
        var r = SurfaceToPlane(tin, plane);
        r.Description = mode switch
        {
            StockpileBase.PerimeterMin => "Основание: горизонталь по минимальной отметке периметра",
            StockpileBase.PerimeterMean => "Основание: горизонталь по средней отметке периметра",
            _ => "Основание: плоскость МНК по периметру"
        };
        return r;
    }

    /// <summary>Grid-method volume between two surfaces: dz = final − initial (fill &gt; 0, cut &lt; 0).</summary>
    public static (VolumeResult result, Grid2 dz, Grid2 zFinal) SurfaceToSurface(Tin initial, Tin final, double cell, IReadOnlyList<Vec2>? boundary = null)
    {
        if (cell <= 0) throw new ArgumentException("Размер ячейки должен быть > 0");
        var b1 = initial.Bounds(); var b2 = final.Bounds();
        double minX = Math.Max(b1.MinX, b2.MinX), minY = Math.Max(b1.MinY, b2.MinY);
        double maxX = Math.Min(b1.MaxX, b2.MaxX), maxY = Math.Min(b1.MaxY, b2.MaxY);
        if (boundary != null)
        {
            var (bx0, by0, bx1, by1) = Poly2.Bounds(boundary);
            minX = Math.Max(minX, bx0); minY = Math.Max(minY, by0); maxX = Math.Min(maxX, bx1); maxY = Math.Min(maxY, by1);
        }
        if (maxX <= minX || maxY <= minY) throw new InvalidOperationException("Поверхности не перекрываются");
        var dz = Grid2.Cover(minX, minY, maxX, maxY, cell);
        var zf = new Grid2(dz.X0, dz.Y0, dz.Cell, dz.Nx, dz.Ny);
        var tester = boundary != null ? new Poly2.Tester(boundary) : null;
        var i1 = initial.Index; var i2 = final.Index;
        Parallel.For(0, dz.Ny, iy =>
        {
            double y = dz.Cy(iy);
            for (int ix = 0; ix < dz.Nx; ix++)
            {
                double x = dz.Cx(ix);
                if (tester != null && !tester.Contains(x, y)) continue;
                double za = i1.ZAt(x, y), zb = i2.ZAt(x, y);
                if (double.IsNaN(za) || double.IsNaN(zb)) continue;
                dz.V[iy * dz.Nx + ix] = (float)(zb - za);
                zf.V[iy * dz.Nx + ix] = (float)zb;
            }
        });
        double ca = cell * cell, cut = 0, fill = 0, cutA = 0, fillA = 0, area = 0, mn = double.MaxValue, mx = double.MinValue;
        foreach (var v in dz.V)
        {
            if (float.IsNaN(v)) continue;
            area += ca;
            if (v > 0) { fill += v * ca; fillA += ca; } else if (v < 0) { cut += -v * ca; cutA += ca; }
            mn = Math.Min(mn, v); mx = Math.Max(mx, v);
        }
        var r = new VolumeResult
        {
            Method = "Сеточный (ячейка " + cell.ToString("0.###") + " м)",
            Description = "dz = конечная − исходная; насыпь при dz > 0, выемка при dz < 0",
            Cut = cut, Fill = fill, CutArea = cutA, FillArea = fillA, Area = area, CellSize = cell,
            MinDz = area > 0 ? mn : 0, MaxDz = area > 0 ? mx : 0
        };
        return (r, dz, zf);
    }

    /// <summary>Grid of a surface against a plane (for cut/fill maps to an elevation).</summary>
    public static (Grid2 dz, Grid2 z) SurfaceVsPlaneGrid(Tin tin, PlaneZ plane, double cell, IReadOnlyList<Vec2>? boundary = null)
    {
        var b = tin.Bounds();
        var dz = Grid2.Cover(b.MinX, b.MinY, b.MaxX, b.MaxY, cell);
        var z = new Grid2(dz.X0, dz.Y0, dz.Cell, dz.Nx, dz.Ny);
        var tester = boundary != null ? new Poly2.Tester(boundary) : null;
        var idx = tin.Index;
        Parallel.For(0, dz.Ny, iy =>
        {
            for (int ix = 0; ix < dz.Nx; ix++)
            {
                double x = dz.Cx(ix), y = dz.Cy(iy);
                if (tester != null && !tester.Contains(x, y)) continue;
                double zz = idx.ZAt(x, y);
                if (double.IsNaN(zz)) continue;
                // design = plane, existing = surface → dz = design − existing
                dz.V[iy * dz.Nx + ix] = (float)(plane.Z(x, y) - zz);
                z.V[iy * dz.Nx + ix] = (float)zz;
            }
        });
        return (dz, z);
    }
}

public sealed class DeviationStats
{
    public int Count { get; set; }
    public int Outside { get; set; }
    public double Mean { get; set; }
    public double Std { get; set; }
    public double Rms { get; set; }
    public double Min { get; set; }
    public double Max { get; set; }
    public double WithinTolerancePct { get; set; }
    public double Tolerance { get; set; }
    public int[] Histogram { get; set; } = [];
    public double HistMin { get; set; }
    public double HistStep { get; set; }
}

public static class Comparison
{
    /// <summary>Signed vertical deviation of each point from the surface (NaN where outside).</summary>
    public static (float[] dev, DeviationStats stats) CloudToSurface(PointCloud pc, Tin tin, double tolerance = 0.05)
    {
        var dev = new float[pc.Count];
        var idx = tin.Index;
        Parallel.For(0, pc.Count, i =>
        {
            double z = idx.ZAt(pc.X[i], pc.Y[i]);
            dev[i] = double.IsNaN(z) ? float.NaN : (float)(pc.Z[i] - z);
        });
        return (dev, Stats(dev, tolerance));
    }

    public static DeviationStats Stats(float[] v, double tolerance)
    {
        var s = new DeviationStats { Tolerance = tolerance, Min = double.MaxValue, Max = double.MinValue };
        double sum = 0, sum2 = 0; int within = 0;
        foreach (var d in v)
        {
            if (float.IsNaN(d)) { s.Outside++; continue; }
            s.Count++; sum += d; sum2 += d * (double)d;
            if (Math.Abs(d) <= tolerance) within++;
            s.Min = Math.Min(s.Min, d); s.Max = Math.Max(s.Max, d);
        }
        if (s.Count == 0) { s.Min = s.Max = 0; return s; }
        s.Mean = sum / s.Count;
        s.Rms = Math.Sqrt(sum2 / s.Count);
        s.Std = Math.Sqrt(Math.Max(0, sum2 / s.Count - s.Mean * s.Mean));
        s.WithinTolerancePct = 100.0 * within / s.Count;
        // robust histogram range: 1st..99th percentile (outliers such as trees/noise would flatten it otherwise)
        var sample = new List<float>(Math.Min(v.Length, 200_000));
        int stride = Math.Max(1, v.Length / 200_000);
        for (int i = 0; i < v.Length; i += stride) if (!float.IsNaN(v[i])) sample.Add(v[i]);
        sample.Sort();
        double lo = sample.Count > 0 ? sample[(int)(sample.Count * 0.01)] : s.Min;
        double hi = sample.Count > 0 ? sample[Math.Min(sample.Count - 1, (int)(sample.Count * 0.99))] : s.Max;
        double padH = Math.Max(tolerance, (hi - lo) * 0.05);
        lo -= padH; hi += padH;
        if (hi <= lo) { lo = s.Min - 0.01; hi = s.Max + 0.01; }
        const int bins = 30;
        s.HistMin = lo; s.HistStep = (hi - lo) / bins;
        s.Histogram = new int[bins];
        foreach (var d in v)
        {
            if (float.IsNaN(d)) continue;
            int b = (int)((d - lo) / s.HistStep);
            s.Histogram[Math.Clamp(b, 0, bins - 1)]++;
        }
        return s;
    }

    public sealed record GridLabel(double X, double Y, double Z, double Dz);

    /// <summary>Labels of dz sampled on a coarse lattice for comparison maps.</summary>
    public static List<GridLabel> Labels(Grid2 dz, Grid2 z, double spacing, int maxLabels = 600)
    {
        var res = new List<GridLabel>();
        double w = dz.Nx * dz.Cell, h = dz.Ny * dz.Cell;
        while (w / spacing * (h / spacing) > maxLabels) spacing *= 1.25;
        for (double y = dz.Y0 + spacing / 2; y < dz.Y0 + h; y += spacing)
            for (double x = dz.X0 + spacing / 2; x < dz.X0 + w; x += spacing)
            {
                int ix = dz.Ix(x), iy = dz.Iy(y);
                if (!dz.InRange(ix, iy)) continue;
                float d = dz[ix, iy];
                if (float.IsNaN(d)) continue;
                res.Add(new GridLabel(dz.Cx(ix), dz.Cy(iy), z[ix, iy], d));
            }
        return res;
    }
}
