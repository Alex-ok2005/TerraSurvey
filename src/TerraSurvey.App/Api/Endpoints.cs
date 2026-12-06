using System.Runtime.InteropServices;
using System.Text;
using TerraSurvey.App.Services;
using TerraSurvey.Core.Analysis;
using TerraSurvey.Core.Geometry;
using TerraSurvey.Core.IO;
using TerraSurvey.Core.PointClouds;
using TerraSurvey.Core.Project;
using TerraSurvey.Core.Surfaces;

namespace TerraSurvey.App.Api;

public static class Endpoints
{
    public static void Map(WebApplication app)
    {
        var api = app.MapGroup("/api");

        // ------------------------------------------------------------ project
        api.MapGet("/project", (ProjectService ps) => ps.Run(p => Results.Ok(ToDto(ps))));

        api.MapPost("/project/new", (ProjectService ps) => ps.Run(p =>
        {
            p.Clear(); ps.Selections.Clear(); ps.Maps.Clear();
            return Results.Ok(ToDto(ps));
        }));

        api.MapPost("/demo", (DemoRequest req, ProjectService ps) => ps.Run(p =>
        {
            p.Clear(); ps.Selections.Clear(); ps.Maps.Clear();
            p.Name = "Демо: площадка (2 эпохи)";
            var e1 = new PointCloudGroup { Name = "Съёмка 1 (до работ)", Cloud = DemoData.Generate(p.Frame, 1), Source = "демо" };
            var e2 = new PointCloudGroup { Name = "Съёмка 2 (после работ)", Cloud = DemoData.Generate(p.Frame, 2), Source = "демо", Visible = false };
            p.Groups.Add(e1); p.Groups.Add(e2);
            p.Polylines.AddRange(DemoData.Polygons());
            if (req.WithSurfaces)
            {
                foreach (var (g, n) in new[] { (e1, "ЦМР — съёмка 1"), (e2, "ЦМР — съёмка 2") })
                {
                    var s = new Surface { Name = n, Kind = SurfaceKind.Dtm, Visible = g == e1, Members = { new SurfaceMember { Kind = MemberKind.PointGroup, RefId = g.Id } } };
                    s.Rebuild(p);
                    p.Surfaces.Add(s);
                }
            }
            return Results.Ok(ToDto(ps));
        }));

        api.MapPost("/import", async (HttpRequest http, ProjectService ps) =>
        {
            if (!http.HasFormContentType) return Results.BadRequest(new { error = Loc.T("Ожидается multipart/form-data") });
            var form = await http.ReadFormAsync();
            var opt = new ImportOptions
            {
                ColumnOrder = form["columnOrder"].FirstOrDefault() ?? "auto",
                Stride = int.TryParse(form["stride"].FirstOrDefault(), out var st) ? Math.Max(1, st) : 1,
                YUp = form["yUp"].FirstOrDefault() == "true"
            };
            var results = new List<object>();
            foreach (var f in form.Files)
            {
                var tmp = Path.Combine(Path.GetTempPath(), "terrasurvey-" + Guid.NewGuid().ToString("N") + Path.GetExtension(f.FileName));
                await using (var fs = File.Create(tmp)) await f.CopyToAsync(fs);
                try
                {
                    var s = await ps.Run(p => p.Import(tmp, opt, f.FileName));
                    results.Add(new { file = f.FileName, s.Groups, s.Surfaces, s.Points, s.Triangles, Info = Loc.T(s.Info) });
                }
                finally { try { File.Delete(tmp); } catch { } }
            }
            return Results.Ok(new { results, project = await ps.Run(_ => ToDto(ps)) });
        }).DisableAntiforgery();

        api.MapPost("/import-path", (ImportPathRequest req, ProjectService ps) => ps.Run(p =>
        {
            if (!File.Exists(req.Path)) return Results.BadRequest(new { error = Loc.F("Файл не найден: {0}", req.Path) });
            var s = p.Import(req.Path, new ImportOptions { ColumnOrder = req.ColumnOrder, Stride = Math.Max(1, req.Stride), YUp = req.YUp });
            return Results.Ok(new { results = new[] { new { file = req.Path, s.Groups, s.Surfaces, s.Points, s.Triangles, Info = Loc.T(s.Info) } }, project = ToDto(ps) });
        }));

        // ------------------------------------------------------------ point clouds
        api.MapGet("/clouds/{id}/data", (string id, ProjectService ps) => ps.Run(p => Results.Bytes(CloudBinary(p.Group(id)), "application/octet-stream")));

        api.MapGet("/clouds/{id}/deviation", (string id, ProjectService ps) => ps.Run(p =>
        {
            var g = p.Group(id);
            var dev = g.Deviation ?? Enumerable.Repeat(float.NaN, g.Cloud.Count).ToArray();
            return Results.Bytes(MemoryMarshal.AsBytes(dev.AsSpan()).ToArray(), "application/octet-stream");
        }));

        api.MapGet("/clouds/{id}/selection", (string id, ProjectService ps) => ps.Run(p =>
        {
            var g = p.Group(id);
            var bytes = new byte[g.Cloud.Count];
            if (ps.Selections.TryGetValue(id, out var sel) && sel.Length == bytes.Length)
                for (int i = 0; i < bytes.Length; i++) bytes[i] = sel[i] ? (byte)1 : (byte)0;
            return Results.Bytes(bytes, "application/octet-stream");
        }));

        api.MapPost("/clouds/{id}/rename", (string id, RenameRequest r, ProjectService ps) => ps.Run(p => { p.Group(id).Name = r.Name; return Results.Ok(ToDto(ps)); }));
        api.MapPost("/clouds/{id}/visible", (string id, VisibleRequest r, ProjectService ps) => ps.Run(p => { p.Group(id).Visible = r.Visible; return Results.Ok(); }));
        api.MapDelete("/clouds/{id}", (string id, ProjectService ps) => ps.Run(p =>
        {
            var g = p.Group(id);
            if (p.Surfaces.Any(s => s.Members.Any(m => m.RefId == id)))
                return Results.BadRequest(new { error = Loc.T("Группа используется поверхностью — сначала удалите её из состава поверхности") });
            p.Groups.Remove(g); ps.InvalidateSelection(id);
            return Results.Ok(ToDto(ps));
        }));

        api.MapPost("/select", (SelectRequest req, ProjectService ps) => ps.Run(p =>
        {
            var poly = req.Polygon.Select(v => new Vec2(v[0], v[1])).ToList();
            var counts = new Dictionary<string, int>();
            foreach (var gid in req.GroupIds)
            {
                var g = p.Group(gid);
                var vis = PointCloudOps.VisibleMask(g.Cloud, req.Clip, req.Filter);
                var sel = PointCloudOps.SelectByScreenPolygon(g.Cloud, req.Mvp, poly, vis);
                if (req.Mode != "new" && ps.Selections.TryGetValue(gid, out var prev) && prev.Length == sel.Length)
                {
                    for (int i = 0; i < sel.Length; i++)
                        sel[i] = req.Mode == "add" ? prev[i] || sel[i] : prev[i] && !sel[i];
                }
                ps.Selections[gid] = sel;
                counts[gid] = sel.Count(b => b);
            }
            return Results.Ok(new { counts });
        }));

        api.MapPost("/select/clear", (ProjectService ps) => ps.Run(p => { ps.Selections.Clear(); return Results.Ok(); }));

        api.MapPost("/clouds/group", (NewGroupRequest req, ProjectService ps) => ps.Run(p =>
        {
            var parts = new List<PointCloud>();
            int moved = 0;
            foreach (var gid in req.SourceIds)
            {
                var g = p.Group(gid);
                bool[] mask = req.Mode switch
                {
                    "selection" => ps.Selections.TryGetValue(gid, out var s) && s.Length == g.Cloud.Count ? s : new bool[g.Cloud.Count],
                    "clip" => PointCloudOps.VisibleMask(g.Cloud, req.Clip, null),
                    "filter" => PointCloudOps.VisibleMask(g.Cloud, req.Clip, req.Filter),
                    "class" => ClassMask(g.Cloud, req.Classes ?? []),
                    _ => Enumerable.Repeat(true, g.Cloud.Count).ToArray()
                };
                var sub = g.Cloud.Subset(mask, true);
                if (sub.Count == 0) continue;
                parts.Add(sub);
                moved += sub.Count;
                if (req.Move && req.Mode != "all")
                {
                    g.Replace(g.Cloud.Subset(mask, false));
                    ps.RebuildDependents(gid);
                }
                ps.InvalidateSelection(gid);
            }
            if (parts.Count == 0) return Results.BadRequest(new { error = Loc.T("Нет точек, удовлетворяющих условию") });
            var ng = new PointCloudGroup { Name = p.UniqueName(req.Name, p.Groups.Select(x => x.Name)), Cloud = PointCloud.Merge(parts) };
            p.Groups.Add(ng);
            return Results.Ok(new { id = ng.Id, count = moved, project = ToDto(ps) });
        }));

        api.MapPost("/clouds/{id}/merge", (string id, MergeRequest req, ProjectService ps) => ps.Run(p =>
        {
            var src = p.Group(id); var dst = p.Group(req.IntoId);
            if (src == dst) return Results.BadRequest(new { error = Loc.T("Нельзя объединить группу с самой собой") });
            dst.Replace(PointCloud.Merge([dst.Cloud, src.Cloud]));
            if (!p.Surfaces.Any(s => s.Members.Any(m => m.RefId == id))) p.Groups.Remove(src);
            ps.InvalidateSelection(id); ps.InvalidateSelection(dst.Id);
            ps.RebuildDependents(dst.Id);
            return Results.Ok(ToDto(ps));
        }));

        api.MapPost("/clouds/{id}/delete-points", (string id, DeletePointsRequest req, ProjectService ps) => ps.Run(p =>
        {
            var g = p.Group(id);
            bool[] remove = req.Mode switch
            {
                "selection" => ps.Selections.TryGetValue(id, out var s) && s.Length == g.Cloud.Count ? s : new bool[g.Cloud.Count],
                "clipInside" => PointCloudOps.VisibleMask(g.Cloud, req.Clip, null),
                "clipOutside" => Invert(PointCloudOps.VisibleMask(g.Cloud, req.Clip, null)),
                "hidden" => Invert(PointCloudOps.VisibleMask(g.Cloud, req.Clip, req.Filter)),
                "classes" => ClassMask(g.Cloud, req.Classes ?? []),
                _ => throw new ArgumentException("Неизвестный режим удаления")
            };
            if (req.Mode == "clipInside" && (req.Clip == null || !req.Clip.IsActive))
                return Results.BadRequest(new { error = Loc.T("Обрезка не активна") });
            int n = remove.Count(b => b);
            if (n > 0)
            {
                g.Replace(g.Cloud.Subset(remove, false));
                ps.InvalidateSelection(id);
                ps.RebuildDependents(id);
            }
            return Results.Ok(new { removed = n, project = ToDto(ps) });
        }));

        api.MapPost("/clouds/{id}/clean", (string id, CleanRequest req, ProjectService ps) => ps.Run(p =>
        {
            var g = p.Group(id);
            var outl = req.Method == "radius"
                ? PointCloudOps.IsolatedPoints(g.Cloud, req.Radius, req.MinNeighbors)
                : PointCloudOps.StatisticalOutliers(g.Cloud, Math.Clamp(req.K, 2, 64), req.Std);
            int n = outl.Count(b => b);
            string? newId = null;
            if (n > 0)
            {
                switch (req.Action)
                {
                    case "classify":
                        for (int i = 0; i < g.Cloud.Count; i++) if (outl[i]) g.Cloud.Classification[i] = 7;
                        g.Cloud.HasClassification = true; g.Version++;
                        break;
                    case "group":
                    {
                        var ng = new PointCloudGroup { Name = p.UniqueName(g.Name + " — шум", p.Groups.Select(x => x.Name)), Cloud = g.Cloud.Subset(outl, true) };
                        p.Groups.Add(ng); newId = ng.Id;
                        g.Replace(g.Cloud.Subset(outl, false));
                        break;
                    }
                    default:
                        g.Replace(g.Cloud.Subset(outl, false));
                        break;
                }
                ps.InvalidateSelection(id);
                ps.RebuildDependents(id);
            }
            return Results.Ok(new { outliers = n, newId, project = ToDto(ps) });
        }));

        api.MapPost("/clouds/{id}/reduce", (string id, ReduceRequest req, ProjectService ps) => ps.Run(p =>
        {
            var g = p.Group(id);
            int before = g.Cloud.Count;
            var r = req.Method switch
            {
                "nth" => PointCloudOps.EveryNth(g.Cloud, Math.Max(1, req.N)),
                "random" => PointCloudOps.RandomReduce(g.Cloud, req.Fraction),
                _ => PointCloudOps.VoxelDownsample(g.Cloud, req.Voxel)
            };
            string? newId = null;
            if (req.NewGroup)
            {
                var ng = new PointCloudGroup { Name = p.UniqueName(g.Name + " — прорежено", p.Groups.Select(x => x.Name)), Cloud = r };
                p.Groups.Add(ng); newId = ng.Id;
            }
            else
            {
                g.Replace(r); ps.InvalidateSelection(id); ps.RebuildDependents(id);
            }
            return Results.Ok(new { before, after = r.Count, newId, project = ToDto(ps) });
        }));

        api.MapPost("/clouds/{id}/classify-ground", (string id, GroundRequest req, ProjectService ps) => ps.Run(p =>
        {
            var g = p.Group(id);
            var c = g.Cloud;
            var cand = new bool[c.Count];
            for (int i = 0; i < c.Count; i++) cand[i] = !c.HasClassification || (c.Classification[i] != 7 && c.Classification[i] != 18);
            var ground = GroundFilter.Classify(c, new GroundFilterOptions { Cell = req.Cell, MaxWindow = req.MaxWindow, Slope = req.Slope, FinalTolerance = req.Tolerance }, cand);
            int n = 0;
            for (int i = 0; i < c.Count; i++)
            {
                if (ground[i]) { c.Classification[i] = 2; n++; }
                else if (c.Classification[i] == 2 || !c.HasClassification) c.Classification[i] = 1;
            }
            c.HasClassification = true; g.Version++;
            ps.RebuildDependents(id);
            return Results.Ok(new { ground = n, project = ToDto(ps) });
        }));

        api.MapGet("/clouds/{id}/export", (string id, string format, ProjectService ps) => ps.Run(p =>
        {
            var g = p.Group(id);
            var tmp = Path.Combine(Path.GetTempPath(), "ts-export-" + Guid.NewGuid().ToString("N"));
            string ext;
            switch (format)
            {
                case "ply": ext = ".ply"; PlyWriter.WriteCloud(tmp, g.Cloud, p.Frame); break;
                case "xyz":
                {
                    ext = ".xyz";
                    using var w = new StreamWriter(tmp, false, new UTF8Encoding(false));
                    var o = p.Frame.Origin; var ci = System.Globalization.CultureInfo.InvariantCulture;
                    for (int i = 0; i < g.Cloud.Count; i++)
                        w.WriteLine(string.Format(ci, "{0:0.###} {1:0.###} {2:0.###} {3} {4} {5} {6}", g.Cloud.X[i] + o.X, g.Cloud.Y[i] + o.Y, g.Cloud.Z[i] + o.Z, g.Cloud.R[i], g.Cloud.G[i], g.Cloud.B[i], g.Cloud.Intensity[i]));
                    break;
                }
                default: ext = ".las"; LasWriter.Write(tmp, g.Cloud, p.Frame); break;
            }
            return FileResult(tmp, Safe(Loc.T(g.Name)) + ext);
        }));

        // ------------------------------------------------------------ surfaces
        api.MapPost("/surfaces", (CreateSurfaceRequest req, ProjectService ps) => ps.Run(p =>
        {
            var s = new Surface { Name = p.UniqueName(req.Name, p.Surfaces.Select(x => x.Name)), Kind = req.Kind, Members = req.Members, Options = req.Options ?? new SurfaceOptions() };
            s.Rebuild(p);
            if (s.Tin == null || s.Tin.TriangleCount == 0) return Results.BadRequest(new { error = Loc.T("Поверхность получилась пустой — проверьте параметры") });
            p.Surfaces.Add(s);
            return Results.Ok(new { id = s.Id, project = ToDto(ps) });
        }));

        api.MapGet("/surfaces/{id}/mesh", (string id, ProjectService ps) => ps.Run(p =>
        {
            var tin = p.Surface(id).Tin ?? throw new InvalidOperationException("Поверхность не построена");
            return Results.Bytes(MeshBinary(tin), "application/octet-stream");
        }));

        api.MapPost("/surfaces/{id}/rename", (string id, RenameRequest r, ProjectService ps) => ps.Run(p => { p.Surface(id).Name = r.Name; return Results.Ok(ToDto(ps)); }));
        api.MapPost("/surfaces/{id}/visible", (string id, VisibleRequest r, ProjectService ps) => ps.Run(p => { p.Surface(id).Visible = r.Visible; return Results.Ok(); }));
        api.MapDelete("/surfaces/{id}", (string id, ProjectService ps) => ps.Run(p => { p.Surfaces.Remove(p.Surface(id)); return Results.Ok(ToDto(ps)); }));

        api.MapPost("/surfaces/{id}/members/add", (string id, MemberRequest r, ProjectService ps) => ps.Run(p =>
        {
            var s = p.Surface(id);
            if (s.Members.Any(m => m.RefId == r.RefId)) return Results.BadRequest(new { error = Loc.T("Объект уже входит в поверхность") });
            s.Members.Add(new SurfaceMember { Kind = r.Kind, RefId = r.RefId });
            try { s.Rebuild(p); } catch { s.Members.RemoveAt(s.Members.Count - 1); throw; }
            return Results.Ok(ToDto(ps));
        }));

        api.MapPost("/surfaces/{id}/members/remove", (string id, MemberRequest r, ProjectService ps) => ps.Run(p =>
        {
            var s = p.Surface(id);
            var m = s.Members.FirstOrDefault(x => x.RefId == r.RefId) ?? throw new KeyNotFoundException("Объект не входит в поверхность");
            if (s.Members.Count == 1) return Results.BadRequest(new { error = Loc.T("Нельзя удалить последний объект поверхности") });
            s.Members.Remove(m);
            s.Rebuild(p);
            return Results.Ok(ToDto(ps));
        }));

        api.MapPost("/surfaces/{id}/edits", (string id, SurfaceEdit e, ProjectService ps) => ps.Run(p =>
        {
            var s = p.Surface(id);
            s.Edits.Add(e);
            try { s.Rebuild(p); } catch { s.Edits.RemoveAt(s.Edits.Count - 1); s.Rebuild(p); throw; }
            return Results.Ok(ToDto(ps));
        }));

        api.MapDelete("/surfaces/{id}/edits/{index:int}", (string id, int index, ProjectService ps) => ps.Run(p =>
        {
            var s = p.Surface(id);
            if (index < 0 || index >= s.Edits.Count) return Results.BadRequest(new { error = Loc.T("Нет такой операции") });
            s.Edits.RemoveAt(index);
            s.Rebuild(p);
            return Results.Ok(ToDto(ps));
        }));

        api.MapPost("/surfaces/{id}/options", (string id, SurfaceOptions o, ProjectService ps) => ps.Run(p =>
        {
            var s = p.Surface(id); var old = s.Options;
            s.Options = o;
            try { s.Rebuild(p); } catch { s.Options = old; s.Rebuild(p); throw; }
            return Results.Ok(ToDto(ps));
        }));

        api.MapGet("/surfaces/{id}/contours", (string id, double interval, int? major, ProjectService ps) => ps.Run(p =>
        {
            var tin = p.Surface(id).Tin ?? throw new InvalidOperationException("Поверхность не построена");
            var oz = p.Frame.Origin.Z;
            // contour levels are round in world elevations
            var lines = ContourGenerator.Generate(tin, interval, major ?? 5, baseLevel: -oz);
            return Results.Ok(new
            {
                count = lines.Count,
                lines = lines.Select(l => new
                {
                    level = Math.Round(l.Level + oz, 3), major = l.Major, closed = l.Closed,
                    pts = l.Points.SelectMany(v => new[] { Math.Round(v.X, 3), Math.Round(v.Y, 3), Math.Round(v.Z, 3) }).ToArray()
                })
            });
        }));

        api.MapGet("/surfaces/{id}/export", (string id, string format, double? interval, int? major, ProjectService ps) => ps.Run(p =>
        {
            var s = p.Surface(id);
            var tin = s.Tin ?? throw new InvalidOperationException("Поверхность не построена");
            var tmp = Path.Combine(Path.GetTempPath(), "ts-export-" + Guid.NewGuid().ToString("N"));
            string name = Safe(Loc.T(s.Name));
            switch (format)
            {
                case "obj": ObjIO.WriteMesh(tmp, tin, p.Frame); return FileResult(tmp, name + ".obj");
                case "ply": PlyWriter.WriteMesh(tmp, tin, p.Frame); return FileResult(tmp, name + ".ply");
                case "dxf":
                    using (var dxf = new DxfWriter(tmp, p.Frame))
                        for (int t = 0; t < tin.T.Length; t += 3) dxf.Face(tin.V(tin.T[t]), tin.V(tin.T[t + 1]), tin.V(tin.T[t + 2]), "TIN");
                    return FileResult(tmp, name + "_tin.dxf");
                case "contours-dxf":
                {
                    var oz = p.Frame.Origin.Z;
                    var lines = ContourGenerator.Generate(tin, interval ?? 1, major ?? 5, -oz);
                    using (var dxf = new DxfWriter(tmp, p.Frame))
                        foreach (var l in lines)
                        {
                            dxf.Polyline3D(l.Points, l.Closed, l.Major ? "CONTOUR_MAJOR" : "CONTOUR_MINOR", l.Major ? 1 : 8);
                            if (l.Major && l.Points.Count > 2)
                                dxf.Text(l.Points[l.Points.Count / 2], 1.0, (l.Level + oz).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture), "CONTOUR_LABEL");
                        }
                    return FileResult(tmp, name + "_contours.dxf");
                }
                default: LandXmlIO.WriteSurface(tmp, Loc.T(s.Name), tin, p.Frame); return FileResult(tmp, name + ".xml");
            }
        }));

        // ------------------------------------------------------------ polylines
        api.MapPost("/polylines", (PolylineRequest r, ProjectService ps) => ps.Run(p =>
        {
            if (r.Points.Length < 2) return Results.BadRequest(new { error = Loc.T("Нужно минимум 2 вершины") });
            var o = p.Frame.Origin;
            var pl = new Polyline3D
            {
                Name = p.UniqueName(r.Name, p.Polylines.Select(x => x.Name)), Closed = r.Closed,
                Points = r.Points.Select(v => r.World ? new Vec3(v[0] - o.X, v[1] - o.Y, (v.Length > 2 ? v[2] : 0) - o.Z) : new Vec3(v[0], v[1], v.Length > 2 ? v[2] : 0)).ToList()
            };
            p.Polylines.Add(pl);
            return Results.Ok(new { id = pl.Id, project = ToDto(ps) });
        }));
        api.MapPost("/polylines/{id}/rename", (string id, RenameRequest r, ProjectService ps) => ps.Run(p => { p.Polyline(id).Name = r.Name; return Results.Ok(ToDto(ps)); }));
        api.MapPost("/polylines/{id}/visible", (string id, VisibleRequest r, ProjectService ps) => ps.Run(p => { p.Polyline(id).Visible = r.Visible; return Results.Ok(); }));
        api.MapDelete("/polylines/{id}", (string id, ProjectService ps) => ps.Run(p =>
        {
            if (p.Surfaces.Any(s => s.Members.Any(m => m.RefId == id) || s.Edits.Any(e => e.PolylineId == id)))
                return Results.BadRequest(new { error = Loc.T("Полилиния используется поверхностью (состав или операция редактирования)") });
            p.Polylines.Remove(p.Polyline(id));
            return Results.Ok(ToDto(ps));
        }));

        // ------------------------------------------------------------ volumes & maps
        api.MapPost("/volumes", (VolumeRequest r, ProjectService ps) => ps.Run(p =>
        {
            var s = p.Surface(r.SurfaceId);
            var tin = s.Tin ?? throw new InvalidOperationException("Поверхность не построена");
            List<Vec2>? boundary = r.BoundaryId != null ? p.Polyline(r.BoundaryId).Polygon2D() : null;
            var oz = p.Frame.Origin.Z;
            VolumeResult res;
            string title;
            switch (r.Type)
            {
                case "elevation":
                    res = VolumeCalculator.SurfaceToPlane(tin, PlaneZ.Horizontal(r.Elevation - oz), boundary);
                    title = Loc.F("«{0}» к отметке {1}", s.Name, r.Elevation.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
                    res.Description = "Выемка — материал выше отметки, насыпь — объём до отметки ниже поверхности";
                    break;
                case "point":
                {
                    var pt = r.Point ?? throw new ArgumentException("Не задана точка");
                    double z = pt.Length > 2 ? pt[2] : tin.ZAt(pt[0], pt[1]);
                    res = VolumeCalculator.SurfaceToPlane(tin, PlaneZ.Horizontal(z), boundary);
                    title = Loc.F("«{0}» к точке (отметка {1})", s.Name, (z + oz).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
                    res.Description = "Горизонтальная плоскость через выбранную точку";
                    break;
                }
                case "surfaces":
                {
                    var s2 = p.Surface(r.Surface2Id ?? throw new ArgumentException("Не выбрана вторая поверхность"));
                    var (vr, dz, zf) = VolumeCalculator.SurfaceToSurface(tin, s2.Tin!, Math.Max(0.05, r.CellSize), boundary);
                    res = vr;
                    title = Loc.F("«{0}» → «{1}»", s.Name, s2.Name);
                    break;
                }
                default:
                    res = VolumeCalculator.Stockpile(tin, boundary, r.BaseMode);
                    title = boundary != null ? Loc.F("Насыпь «{0}» в границе «{1}»", s.Name, p.Polyline(r.BoundaryId!).Name) : Loc.F("Насыпь «{0}»", s.Name);
                    break;
            }
            if (res.BaseElevation != null) res.BaseElevation += oz;
            res.Method = Loc.T(res.Method); res.Description = Loc.T(res.Description);
            return Results.Ok(new { title, result = res });
        }));

        api.MapPost("/maps/cutfill", (MapRequest r, ProjectService ps) => ps.Run(p =>
        {
            var a = p.Surface(r.InitialId);
            List<Vec2>? boundary = r.BoundaryId != null ? p.Polyline(r.BoundaryId).Polygon2D() : null;
            double cell = Math.Max(0.1, r.CellSize);
            Grid2 dz, z; VolumeResult vol; string name;
            if (r.Mode == "elevation")
            {
                var plane = PlaneZ.Horizontal(r.Elevation - p.Frame.Origin.Z);
                (dz, z) = VolumeCalculator.SurfaceVsPlaneGrid(a.Tin!, plane, cell, boundary);
                vol = Summarise(dz);
                var ci = System.Globalization.CultureInfo.InvariantCulture;
                vol.Method = $"Сеточный (ячейка {cell.ToString("0.###", ci)} м)";
                vol.Description = $"Проект: отметка {r.Elevation.ToString("0.###", ci)}; dz = проект − поверхность";
                name = r.Name ?? $"Выемки/насыпи: {a.Name} ↔ {r.Elevation.ToString("0.##", ci)}";
            }
            else
            {
                var b = p.Surface(r.FinalId ?? throw new ArgumentException("Не выбрана конечная поверхность"));
                (vol, dz, z) = VolumeCalculator.SurfaceToSurface(a.Tin!, b.Tin!, cell, boundary);
                name = r.Name ?? $"{(r.Labels ? "Сравнение" : "Выемки/насыпи")}: {a.Name} → {b.Name}";
            }
            var m = new MapOverlay { Name = name, Kind = r.Labels ? "compare" : "cutfill", Dz = dz, Z = z, Volume = vol };
            if (r.Labels) m.Labels = Comparison.Labels(dz, z, Math.Max(cell, r.LabelSpacing));
            ps.Maps[m.Id] = m;
            return Results.Ok(new { id = m.Id, project = ToDto(ps) });
        }));

        api.MapGet("/maps/{id}/grid", (string id, ProjectService ps) => ps.Run(p =>
        {
            var m = ps.Maps.TryGetValue(id, out var mm) ? mm : throw new KeyNotFoundException("Карта не найдена");
            return Results.Bytes(GridBinary(m.Dz, m.Z), "application/octet-stream");
        }));

        api.MapGet("/maps/{id}/labels", (string id, ProjectService ps) => ps.Run(p =>
        {
            var m = ps.Maps.TryGetValue(id, out var mm) ? mm : throw new KeyNotFoundException("Карта не найдена");
            return Results.Ok((m.Labels ?? []).Select(l => new[] { Math.Round(l.X, 3), Math.Round(l.Y, 3), Math.Round(l.Z, 3), Math.Round(l.Dz, 3) }));
        }));

        api.MapPost("/maps/{id}/visible", (string id, VisibleRequest r, ProjectService ps) => ps.Run(p => { if (ps.Maps.TryGetValue(id, out var m)) m.Visible = r.Visible; return Results.Ok(); }));
        api.MapDelete("/maps/{id}", (string id, ProjectService ps) => ps.Run(p => { ps.Maps.Remove(id); return Results.Ok(ToDto(ps)); }));

        api.MapPost("/compare/cloud", (CompareCloudRequest r, ProjectService ps) => ps.Run(p =>
        {
            var g = p.Group(r.GroupId); var s = p.Surface(r.SurfaceId);
            var (dev, stats) = Comparison.CloudToSurface(g.Cloud, s.Tin!, r.Tolerance);
            g.Deviation = dev; g.DeviationSurface = s.Name;
            return Results.Ok(new { stats, project = ToDto(ps) });
        }));
    }

    // ------------------------------------------------------------ helpers

    private static VolumeResult Summarise(Grid2 dz)
    {
        double ca = dz.Cell * dz.Cell, cut = 0, fill = 0, cutA = 0, fillA = 0, area = 0, mn = double.MaxValue, mx = double.MinValue;
        foreach (var v in dz.V)
        {
            if (float.IsNaN(v)) continue;
            area += ca;
            if (v > 0) { fill += v * ca; fillA += ca; } else if (v < 0) { cut += -v * ca; cutA += ca; }
            mn = Math.Min(mn, v); mx = Math.Max(mx, v);
        }
        return new VolumeResult { Cut = cut, Fill = fill, CutArea = cutA, FillArea = fillA, Area = area, CellSize = dz.Cell, MinDz = area > 0 ? mn : 0, MaxDz = area > 0 ? mx : 0 };
    }

    private static bool[] ClassMask(PointCloud c, int[] classes)
    {
        var set = new bool[256];
        foreach (var k in classes) if (k is >= 0 and < 256) set[k] = true;
        var m = new bool[c.Count];
        for (int i = 0; i < c.Count; i++) m[i] = set[c.Classification[i]];
        return m;
    }

    private static bool[] Invert(bool[] m) { var r = new bool[m.Length]; for (int i = 0; i < m.Length; i++) r[i] = !m[i]; return r; }

    private static string Safe(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name) sb.Append(char.IsLetterOrDigit(ch) || ch is ' ' or '-' or '_' or '.' ? ch : '_');
        var s = sb.ToString().Trim();
        return s.Length == 0 ? "export" : s;
    }

    private static IResult FileResult(string tmp, string downloadName)
    {
        var bytes = File.ReadAllBytes(tmp);
        try { File.Delete(tmp); } catch { }
        return Results.File(bytes, "application/octet-stream", downloadName);
    }

    public static ProjectDto ToDto(ProjectService ps)
    {
        var p = ps.Project;
        var b = p.Bounds();
        return new ProjectDto(
            Loc.T(p.Name),
            [p.Frame.Origin.X, p.Frame.Origin.Y, p.Frame.Origin.Z],
            p.Frame.HasOrigin,
            b.IsEmpty ? null : [b.MinX, b.MinY, b.MinZ, b.MaxX, b.MaxY, b.MaxZ],
            p.Groups.Select(g => new GroupDto(g.Id, Loc.T(g.Name), g.Cloud.Count, g.Visible, g.Cloud.HasColor, g.Cloud.HasIntensity, g.Cloud.HasClassification,
                PointCloudOps.ZRange(g.Cloud), PointCloudOps.ClassHistogram(g.Cloud), g.Version, g.Deviation != null, g.DeviationSurface,
                ps.Selections.TryGetValue(g.Id, out var sel) ? sel.Count(x => x) : 0, Loc.T(g.Source))).ToList(),
            p.Surfaces.Select(s =>
            {
                var t = s.Tin;
                var (zmin, zmax) = t?.ZRange() ?? (0, 0);
                return new SurfaceDto(s.Id, Loc.T(s.Name), s.Kind, s.Visible, t?.TriangleCount ?? 0, t?.VertexCount ?? 0, t?.Area2D() ?? 0, t?.Area3D() ?? 0,
                    [zmin, zmax], s.Members, s.Edits, s.Options, s.LastWarning);
            }).ToList(),
            p.Polylines.Select(l => new PolylineDto(l.Id, Loc.T(l.Name), l.Closed, l.Visible, l.Points.Select(v => new[] { v.X, v.Y, v.Z }).ToArray())).ToList(),
            p.Meshes.Select(m => (object)new { m.Id, Name = Loc.T(m.Name), triangles = m.Tin.TriangleCount }).ToList(),
            ps.Maps.Values.Select(m => new MapDto(m.Id, Loc.T(m.Name), m.Kind, m.Visible, Localized(m.Volume), m.Dz.Nx, m.Dz.Ny, m.Dz.Cell, m.Labels?.Count ?? 0)).ToList(),
            LasClasses.Names.ToDictionary(k => k.Key, k => Loc.T(k.Value)));
    }

    /// <summary>Copy of a volume result with method/description in the request language.</summary>
    private static VolumeResult Localized(VolumeResult v) => new()
    {
        Method = Loc.T(v.Method), Description = Loc.T(v.Description), Cut = v.Cut, Fill = v.Fill, CutArea = v.CutArea, FillArea = v.FillArea,
        Area = v.Area, BaseElevation = v.BaseElevation, BasePlane = v.BasePlane, CellSize = v.CellSize, MinDz = v.MinDz, MaxDz = v.MaxDz
    };

    private static int Align4(int v) => (v + 3) & ~3;

    public static byte[] CloudBinary(PointCloudGroup g)
    {
        var c = g.Cloud;
        int n = c.Count;
        int pPos = 16, pCol = pPos + 12 * n, pInt = Align4(pCol + 3 * n), pCls = Align4(pInt + 2 * n), pRet = Align4(pCls + n), total = Align4(pRet + n);
        var buf = new byte[total];
        "TSPC"u8.CopyTo(buf);
        BitConverter.TryWriteBytes(buf.AsSpan(4), n);
        int flags = (c.HasColor ? 1 : 0) | (c.HasIntensity ? 2 : 0) | (c.HasClassification ? 4 : 0);
        BitConverter.TryWriteBytes(buf.AsSpan(8), flags);
        BitConverter.TryWriteBytes(buf.AsSpan(12), g.Version);
        var pos = MemoryMarshal.Cast<byte, float>(buf.AsSpan(pPos, 12 * n));
        for (int i = 0; i < n; i++) { pos[3 * i] = c.X[i]; pos[3 * i + 1] = c.Y[i]; pos[3 * i + 2] = c.Z[i]; }
        var col = buf.AsSpan(pCol, 3 * n);
        for (int i = 0; i < n; i++) { col[3 * i] = c.R[i]; col[3 * i + 1] = c.G[i]; col[3 * i + 2] = c.B[i]; }
        MemoryMarshal.AsBytes(c.Intensity.AsSpan()).CopyTo(buf.AsSpan(pInt));
        c.Classification.CopyTo(buf, pCls);
        c.ReturnNumber.CopyTo(buf, pRet);
        return buf;
    }

    public static byte[] MeshBinary(Tin tin)
    {
        int nv = tin.VertexCount, nt = tin.TriangleCount;
        var buf = new byte[16 + 12 * nv + 12 * nt];
        "TSSF"u8.CopyTo(buf);
        BitConverter.TryWriteBytes(buf.AsSpan(4), nv);
        BitConverter.TryWriteBytes(buf.AsSpan(8), nt);
        var pos = MemoryMarshal.Cast<byte, float>(buf.AsSpan(16, 12 * nv));
        for (int i = 0; i < nv; i++) { pos[3 * i] = (float)tin.X[i]; pos[3 * i + 1] = (float)tin.Y[i]; pos[3 * i + 2] = (float)tin.Z[i]; }
        MemoryMarshal.AsBytes(tin.T.AsSpan()).CopyTo(buf.AsSpan(16 + 12 * nv));
        return buf;
    }

    public static byte[] GridBinary(Grid2 dz, Grid2 z)
    {
        int n = dz.V.Length;
        var buf = new byte[40 + 8 * n];
        "TSMP"u8.CopyTo(buf);
        BitConverter.TryWriteBytes(buf.AsSpan(4), dz.Nx);
        BitConverter.TryWriteBytes(buf.AsSpan(8), dz.Ny);
        BitConverter.TryWriteBytes(buf.AsSpan(16), dz.X0);
        BitConverter.TryWriteBytes(buf.AsSpan(24), dz.Y0);
        BitConverter.TryWriteBytes(buf.AsSpan(32), dz.Cell);
        MemoryMarshal.AsBytes(dz.V.AsSpan()).CopyTo(buf.AsSpan(40));
        MemoryMarshal.AsBytes(z.V.AsSpan()).CopyTo(buf.AsSpan(40 + 4 * n));
        return buf;
    }
}
