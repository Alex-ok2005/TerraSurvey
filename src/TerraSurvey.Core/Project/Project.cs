using TerraSurvey.Core.Geometry;
using TerraSurvey.Core.IO;
using TerraSurvey.Core.PointClouds;
using TerraSurvey.Core.Surfaces;

namespace TerraSurvey.Core.Project;

public sealed class PointCloudGroup
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "Группа";
    public PointCloud Cloud { get; set; } = new(0);
    public bool Visible { get; set; } = true;
    public string? Source { get; set; }
    /// <summary>Per-point deviation from a surface (comparison map), optional.</summary>
    public float[]? Deviation { get; set; }
    public string? DeviationSurface { get; set; }
    public int Version { get; set; }

    public void Replace(PointCloud pc)
    {
        Cloud = pc;
        Deviation = null;
        Version++;
    }
}

public sealed class MeshObject
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "Модель";
    public Tin Tin { get; set; } = null!;
}

public sealed class SurveyProject : ISurfaceSources
{
    public string Name { get; set; } = "Новый проект";
    public CoordinateFrame Frame { get; } = new();
    public List<PointCloudGroup> Groups { get; } = new();
    public List<Surface> Surfaces { get; } = new();
    public List<Polyline3D> Polylines { get; } = new();
    public List<MeshObject> Meshes { get; } = new();

    public PointCloud? GetCloud(string id) => Groups.FirstOrDefault(g => g.Id == id)?.Cloud;
    public Polyline3D? GetPolyline(string id) => Polylines.FirstOrDefault(p => p.Id == id);
    public Tin? GetMesh(string id) => Meshes.FirstOrDefault(m => m.Id == id)?.Tin;

    public PointCloudGroup Group(string id) => Groups.FirstOrDefault(g => g.Id == id) ?? throw new KeyNotFoundException("Группа облака не найдена");
    public Surface Surface(string id) => Surfaces.FirstOrDefault(s => s.Id == id) ?? throw new KeyNotFoundException("Поверхность не найдена");
    public Polyline3D Polyline(string id) => Polylines.FirstOrDefault(p => p.Id == id) ?? throw new KeyNotFoundException("Полилиния не найдена");

    public void Clear()
    {
        Groups.Clear(); Surfaces.Clear(); Polylines.Clear(); Meshes.Clear();
        Frame.Reset();
        Name = "Новый проект";
    }

    public string UniqueName(string baseName, IEnumerable<string> existing)
    {
        var set = existing.ToHashSet();
        if (!set.Contains(baseName)) return baseName;
        for (int i = 2; ; i++) if (!set.Contains($"{baseName} ({i})")) return $"{baseName} ({i})";
    }

    public BBox3 Bounds()
    {
        var b = BBox3.Empty;
        foreach (var g in Groups) if (g.Cloud.Count > 0) b.Add(g.Cloud.Bounds());
        foreach (var s in Surfaces) if (s.Tin != null && s.Tin.TriangleCount > 0) b.Add(s.Tin.Bounds());
        foreach (var p in Polylines) foreach (var v in p.Points) b.Add(v.X, v.Y, v.Z);
        return b;
    }

    public static readonly string[] SupportedExtensions = [".las", ".laz", ".xyz", ".txt", ".csv", ".pts", ".ply", ".obj", ".xml", ".landxml"];

    /// <summary>Import a file; creates point groups, mesh objects (+ Mesh3D surfaces) and returns a summary.</summary>
    public ImportSummary Import(string path, ImportOptions? opt = null, string? displayName = null)
    {
        opt ??= new ImportOptions();
        var ext = Path.GetExtension(displayName ?? path).ToLowerInvariant();
        var name = Path.GetFileNameWithoutExtension(displayName ?? path);
        var summary = new ImportSummary();
        switch (ext)
        {
            case ".las":
            case ".laz":
            {
                var (pc, h) = LasReader.Read(path, Frame, opt);
                AddGroup(name, pc, summary, path);
                summary.Info = $"LAS {h.VersionMajor}.{h.VersionMinor}, формат точек {h.PointFormat}{(h.Compressed ? " (LAZ)" : "")}, {h.PointCount:N0} точек в файле";
                break;
            }
            case ".xyz":
            case ".txt":
            case ".csv":
            case ".pts":
            {
                var pc = TextPointReader.Read(path, Frame, opt);
                AddGroup(name, pc, summary, path);
                break;
            }
            case ".ply":
                AddResult(PlyReader.Read(path, Frame, opt), name, summary, path);
                break;
            case ".obj":
                AddResult(ObjIO.Read(path, Frame, opt), name, summary, path);
                break;
            case ".xml":
            case ".landxml":
                AddResult(LandXmlIO.Read(path, Frame), name, summary, path);
                break;
            default:
                throw new NotSupportedException($"Формат {ext} не поддерживается");
        }
        return summary;
    }

    private void AddGroup(string name, PointCloud pc, ImportSummary s, string source)
    {
        var g = new PointCloudGroup { Name = UniqueName(name, Groups.Select(x => x.Name)), Cloud = pc, Source = source };
        Groups.Add(g);
        s.Groups.Add(g.Id);
        s.Points += pc.Count;
    }

    private void AddResult(ImportResult r, string name, ImportSummary s, string source)
    {
        if (r.Points != null) AddGroup(name, r.Points, s, source);
        foreach (var (rawName, tin) in r.Meshes)
        {
            // readers name meshes after the file on disk (a temp file for uploads) — use the display name instead
            var mname = rawName == r.Name ? name : rawName;
            var m = new MeshObject { Name = UniqueName(mname, Meshes.Select(x => x.Name)), Tin = tin };
            Meshes.Add(m);
            var surf = new Surface
            {
                Name = UniqueName(mname, Surfaces.Select(x => x.Name)),
                Kind = SurfaceKind.Mesh3D,
                Members = { new SurfaceMember { Kind = MemberKind.Mesh, RefId = m.Id } }
            };
            surf.Rebuild(this);
            Surfaces.Add(surf);
            s.Surfaces.Add(surf.Id);
            s.Triangles += tin.TriangleCount;
        }
        Polylines.AddRange(r.Polylines);
    }
}

public sealed class ImportSummary
{
    public List<string> Groups { get; } = new();
    public List<string> Surfaces { get; } = new();
    public long Points { get; set; }
    public long Triangles { get; set; }
    public string? Info { get; set; }
}
