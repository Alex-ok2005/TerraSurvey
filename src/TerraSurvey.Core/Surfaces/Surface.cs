using TerraSurvey.Core.Geometry;
using TerraSurvey.Core.PointClouds;

namespace TerraSurvey.Core.Surfaces;

public enum SurfaceKind
{
    /// <summary>Обычная TIN-поверхность по точкам.</summary>
    Tin,
    /// <summary>По 3D-модели (OBJ / PLY / LandXML).</summary>
    Mesh3D,
    /// <summary>Интерполированная (IDW по сетке).</summary>
    Interpolated,
    /// <summary>ЦММ — цифровая модель местности (верхняя поверхность, DSM).</summary>
    Dsm,
    /// <summary>ЦМР — цифровая модель рельефа (земля, DTM).</summary>
    Dtm
}

public enum MemberKind { PointGroup, Breakline, Mesh }

/// <summary>An object that contributes to a surface (добавление/удаление объектов).</summary>
public sealed class SurfaceMember
{
    public MemberKind Kind { get; set; }
    public string RefId { get; set; } = "";
}

public enum EditKind { Trim, Cutout, CutoutAndFill, DeleteInside, DeleteLongEdges, FillHoles }

public sealed class SurfaceEdit
{
    public EditKind Kind { get; set; }
    /// <summary>Polyline used as boundary (trim / cutout / delete).</summary>
    public string? PolylineId { get; set; }
    public double Value { get; set; }
}

public sealed class SurfaceOptions
{
    /// <summary>Grid cell (interpolated / DSM / DTM) or thinning cell for TIN (0 = none).</summary>
    public double CellSize { get; set; } = 1.0;
    public double IdwPower { get; set; } = 2.0;
    public int IdwNeighbours { get; set; } = 8;
    public double IdwRadius { get; set; } = 5.0;
    public bool UseClassification { get; set; } = true;
    public bool ExcludeNoise { get; set; } = true;
    public double BreaklineStep { get; set; } = 1.0;
    public bool RetriangulateMesh { get; set; }
    public GroundFilterOptions Ground { get; set; } = new();
}

/// <summary>Polyline / polygon object of the project (boundaries, breaklines) in local coordinates.</summary>
public sealed class Polyline3D
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "Полилиния";
    public List<Vec3> Points { get; set; } = new();
    public bool Closed { get; set; } = true;
    public bool Visible { get; set; } = true;
    public List<Vec2> Polygon2D() => Points.Select(p => p.XY).ToList();
}

public interface ISurfaceSources
{
    PointCloud? GetCloud(string id);
    Polyline3D? GetPolyline(string id);
    Tin? GetMesh(string id);
}

public sealed class Surface
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "Поверхность";
    public SurfaceKind Kind { get; set; }
    public List<SurfaceMember> Members { get; set; } = new();
    public List<SurfaceEdit> Edits { get; set; } = new();
    public SurfaceOptions Options { get; set; } = new();
    public bool Visible { get; set; } = true;
    public Tin? Tin { get; private set; }
    public string? LastWarning { get; private set; }

    public void SetTin(Tin tin) => Tin = tin;

    /// <summary>Rebuild the TIN from members, then apply edits in order.</summary>
    public void Rebuild(ISurfaceSources src)
    {
        LastWarning = null;
        var tin = BuildBase(src);
        foreach (var e in Edits) tin = ApplyEdit(tin, e, src);
        Tin = tin;
    }

    private Tin BuildBase(ISurfaceSources src)
    {
        var o = Options;
        if (Kind == SurfaceKind.Mesh3D)
        {
            var meshes = Members.Where(m => m.Kind == MemberKind.Mesh).Select(m => src.GetMesh(m.RefId)).Where(m => m != null).ToList();
            if (meshes.Count == 0) throw new InvalidOperationException("Поверхность по 3D-модели требует импортированную модель");
            var merged = MergeMeshes(meshes!);
            if (o.RetriangulateMesh) merged = Tin.FromArrays(merged.X, merged.Y, merged.Z);
            return merged;
        }

        var clouds = Members.Where(m => m.Kind == MemberKind.PointGroup).Select(m => src.GetCloud(m.RefId)).Where(c => c != null).Cast<PointCloud>().ToList();
        var breaklines = Members.Where(m => m.Kind == MemberKind.Breakline).Select(m => src.GetPolyline(m.RefId)).Where(p => p != null).Cast<Polyline3D>().ToList();
        if (clouds.Count == 0 && breaklines.Count == 0)
            throw new InvalidOperationException("Добавьте в поверхность хотя бы одну группу облака точек или линию");
        var cloud = clouds.Count == 1 ? clouds[0] : PointCloud.Merge(clouds);

        double[] xs, ys, zs;
        switch (Kind)
        {
            case SurfaceKind.Tin:
            {
                var use = NoiseMask(cloud);
                int[] idx = o.CellSize > 0 ? PointCloudOps.GridThinLowest(cloud, o.CellSize, use)
                    : Enumerable.Range(0, cloud.Count).Where(i => use == null || use[i]).ToArray();
                (xs, ys, zs) = Gather(cloud, idx, breaklines, o.BreaklineStep);
                return Triangulate(xs, ys, zs, src);
            }
            case SurfaceKind.Dtm:
            {
                var use = NoiseMask(cloud);
                bool[] ground;
                int classGround = 0;
                if (o.UseClassification && cloud.HasClassification)
                    for (int i = 0; i < cloud.Count; i++) if (cloud.Classification[i] == 2) classGround++;
                if (classGround > 100)
                {
                    ground = new bool[cloud.Count];
                    for (int i = 0; i < cloud.Count; i++) ground[i] = cloud.Classification[i] == 2;
                }
                else
                {
                    ground = GroundFilter.Classify(cloud, o.Ground, use);
                }
                double thin = o.CellSize > 0 ? o.CellSize : 0.5;
                var idx = PointCloudOps.GridThinLowest(cloud, thin, ground);
                if (idx.Length < 3) throw new InvalidOperationException("Не найдено точек земли");
                (xs, ys, zs) = Gather(cloud, idx, breaklines, o.BreaklineStep);
                return Triangulate(xs, ys, zs, src);
            }
            case SurfaceKind.Dsm:
            {
                double cell = o.CellSize > 0 ? o.CellSize : 0.5;
                var g = Rasterize.FromCloud(cloud, cell, Rasterize.Mode.Max, NoiseMask(cloud));
                g.FillGaps(2, 3);
                BurnBreaklines(g, breaklines);
                return g.ToTin();
            }
            case SurfaceKind.Interpolated:
            {
                double cell = o.CellSize > 0 ? o.CellSize : 1.0;
                var use = NoiseMask(cloud);
                var thinIdx = PointCloudOps.GridThinLowest(cloud, Math.Max(cell / 2, 0.05), use);
                (xs, ys, zs) = Gather(cloud, thinIdx, breaklines, o.BreaklineStep);
                if (xs.Length < 3) throw new InvalidOperationException("Недостаточно точек");
                var pg = new PointGrid2D(xs, ys, zs, Math.Max(cell, o.IdwRadius / 3));
                var g = Grid2.Cover(xs.Min(), ys.Min(), xs.Max(), ys.Max(), cell);
                int k = Math.Max(1, o.IdwNeighbours);
                double radius = o.IdwRadius > 0 ? o.IdwRadius : cell * 3;
                Parallel.For(0, g.Ny, () => new KnnBuffer(k), (iy, _, buf) =>
                {
                    for (int ix = 0; ix < g.Nx; ix++)
                        g.V[iy * g.Nx + ix] = (float)pg.Idw(g.Cx(ix), g.Cy(iy), k, radius, o.IdwPower, buf);
                    return buf;
                }, _ => { });
                return g.ToTin();
            }
            default:
                throw new NotSupportedException(Kind.ToString());
        }
    }

    private bool[]? NoiseMask(PointCloud c)
    {
        if (!Options.ExcludeNoise || !c.HasClassification) return null;
        var m = new bool[c.Count];
        for (int i = 0; i < c.Count; i++) m[i] = c.Classification[i] != 7 && c.Classification[i] != 18;
        return m;
    }

    private static (double[], double[], double[]) Gather(PointCloud c, int[] idx, List<Polyline3D> breaklines, double step)
    {
        var extra = breaklines.SelectMany(b => SurfaceEdits.Densify(b.Points, Math.Max(0.05, step), b.Closed)).ToList();
        int n = idx.Length + extra.Count;
        var x = new double[n]; var y = new double[n]; var z = new double[n];
        for (int k = 0; k < idx.Length; k++) { x[k] = c.X[idx[k]]; y[k] = c.Y[idx[k]]; z[k] = c.Z[idx[k]]; }
        for (int k = 0; k < extra.Count; k++) { x[idx.Length + k] = extra[k].X; y[idx.Length + k] = extra[k].Y; z[idx.Length + k] = extra[k].Z; }
        return (x, y, z);
    }

    private static void BurnBreaklines(Grid2 g, List<Polyline3D> breaklines)
    {
        foreach (var b in breaklines)
            foreach (var p in SurfaceEdits.Densify(b.Points, g.Cell / 2, b.Closed))
            {
                int ix = g.Ix(p.X), iy = g.Iy(p.Y);
                if (g.InRange(ix, iy)) g[ix, iy] = (float)p.Z;
            }
    }

    /// <summary>Delaunay with boundary vertices of trim/cutout polygons inserted so that edits follow the polygons.</summary>
    private Tin Triangulate(double[] xs, double[] ys, double[] zs, ISurfaceSources src)
    {
        if (xs.Length < 3) throw new InvalidOperationException("Недостаточно точек для триангуляции");
        var tin = Tin.FromArrays(xs, ys, zs);
        var polys = Edits.Where(e => e.Kind is EditKind.Trim or EditKind.Cutout or EditKind.CutoutAndFill or EditKind.DeleteInside && e.PolylineId != null)
            .Select(e => src.GetPolyline(e.PolylineId!)).Where(p => p != null).ToList();
        if (polys.Count == 0) return tin;
        double spacing = Math.Sqrt(Math.Max(1e-6, tin.Area2D()) / Math.Max(1, xs.Length)) * 1.0;
        var add = new List<Vec3>();
        foreach (var p in polys)
            foreach (var v in SurfaceEdits.Densify(p!.Points, spacing, true))
            {
                double z = tin.ZAt(v.X, v.Y);
                if (!double.IsNaN(z)) add.Add(new Vec3(v.X, v.Y, z));
            }
        if (add.Count == 0) return tin;
        var x2 = xs.Concat(add.Select(a => a.X)).ToArray();
        var y2 = ys.Concat(add.Select(a => a.Y)).ToArray();
        var z2 = zs.Concat(add.Select(a => a.Z)).ToArray();
        return Tin.FromArrays(x2, y2, z2);
    }

    private Tin ApplyEdit(Tin tin, SurfaceEdit e, ISurfaceSources src)
    {
        List<Vec2> Poly()
        {
            var pl = e.PolylineId != null ? src.GetPolyline(e.PolylineId) : null;
            if (pl == null || pl.Points.Count < 3) throw new InvalidOperationException("Для операции нужен замкнутый полигон (≥3 вершин)");
            return pl.Polygon2D();
        }
        switch (e.Kind)
        {
            case EditKind.Trim: return SurfaceEdits.TrimOutside(tin, Poly());
            case EditKind.Cutout:
            case EditKind.DeleteInside: return SurfaceEdits.RemoveInside(tin, Poly());
            case EditKind.CutoutAndFill:
            {
                var poly = Poly();
                var cut = SurfaceEdits.RemoveInside(tin, poly);
                var area = Math.Abs(Poly2.SignedArea(poly));
                return SurfaceEdits.FillHoles(cut, area * 2 + 1, poly);
            }
            case EditKind.DeleteLongEdges: return SurfaceEdits.RemoveLongEdges(tin, e.Value > 0 ? e.Value : 10, boundaryOnly: true);
            case EditKind.FillHoles: return SurfaceEdits.FillHoles(tin, e.Value > 0 ? e.Value : double.PositiveInfinity);
            default: return tin;
        }
    }

    public static Tin MergeMeshes(IReadOnlyList<Tin> meshes)
    {
        if (meshes.Count == 1) return meshes[0];
        int nv = meshes.Sum(m => m.VertexCount), nt = meshes.Sum(m => m.T.Length);
        var x = new double[nv]; var y = new double[nv]; var z = new double[nv]; var t = new int[nt];
        int vo = 0, to = 0;
        foreach (var m in meshes)
        {
            Array.Copy(m.X, 0, x, vo, m.VertexCount); Array.Copy(m.Y, 0, y, vo, m.VertexCount); Array.Copy(m.Z, 0, z, vo, m.VertexCount);
            for (int i = 0; i < m.T.Length; i++) t[to + i] = m.T[i] + vo;
            vo += m.VertexCount; to += m.T.Length;
        }
        return new Tin(x, y, z, t);
    }
}
