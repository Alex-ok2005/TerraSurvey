using System.Diagnostics;
using TerraSurvey.Core.Analysis;
using TerraSurvey.Core.Geometry;
using TerraSurvey.Core.IO;
using TerraSurvey.Core.PointClouds;
using TerraSurvey.Core.Project;
using TerraSurvey.Core.Surfaces;

// Minimal test runner (no NuGet dependencies). Usage: dotnet run --project tests/TerraSurvey.Tests [filter]
var tests = new List<(string name, Action body)>();
void Test(string name, Action body) => tests.Add((name, body));
static void Assert(bool cond, string msg) { if (!cond) throw new Exception(msg); }
static void Near(double a, double b, double tol, string what) =>
    Assert(Math.Abs(a - b) <= tol, $"{what}: ожидалось {b:0.######}, получено {a:0.######} (допуск {tol})");
var tmp = Path.Combine(Path.GetTempPath(), "terrasurvey-tests");
Directory.CreateDirectory(tmp);

Test("Delaunay: число треугольников и пустые окружности", () =>
{
    var rnd = new Random(1);
    int n = 3000;
    var x = new double[n]; var y = new double[n];
    for (int i = 0; i < n; i++) { x[i] = rnd.NextDouble() * 100; y[i] = rnd.NextDouble() * 100; }
    var tin = new Tin(x, y, new double[n], Delaunay.Triangulate(x, y));
    int hull = tin.BoundaryLoops().Sum(l => l.Count);
    Assert(tin.TriangleCount == 2 * n - hull - 2, $"треугольников {tin.TriangleCount}, ожидалось {2 * n - hull - 2}");
    for (int t = 0; t < tin.TriangleCount; t += 7)
    {
        int a = tin.T[3 * t], b = tin.T[3 * t + 1], c = tin.T[3 * t + 2];
        Assert(Geo.TriArea2D(x[a], y[a], x[b], y[b], x[c], y[c]) > 0, "треугольник не CCW");
        // circumcircle
        double ax = x[a], ay = y[a], bx = x[b], by = y[b], cx = x[c], cy = y[c];
        double d = 2 * (ax * (by - cy) + bx * (cy - ay) + cx * (ay - by));
        double ux = ((ax * ax + ay * ay) * (by - cy) + (bx * bx + by * by) * (cy - ay) + (cx * cx + cy * cy) * (ay - by)) / d;
        double uy = ((ax * ax + ay * ay) * (cx - bx) + (bx * bx + by * by) * (ax - cx) + (cx * cx + cy * cy) * (bx - ax)) / d;
        double r2 = (ax - ux) * (ax - ux) + (ay - uy) * (ay - uy);
        for (int i = 0; i < n; i++)
        {
            if (i == a || i == b || i == c) continue;
            double dd = (x[i] - ux) * (x[i] - ux) + (y[i] - uy) * (y[i] - uy);
            Assert(dd >= r2 * (1 - 1e-9), $"точка {i} внутри описанной окружности треугольника {t}");
        }
    }
});

Test("Delaunay: регулярная сетка и дубликаты", () =>
{
    var pts = new List<Vec3>();
    for (int i = 0; i < 50; i++) for (int j = 0; j < 40; j++) { pts.Add(new(i, j, 0)); if ((i + j) % 9 == 0) pts.Add(new(i, j, 1)); }
    var tin = Tin.FromPoints(pts);
    Near(tin.Area2D(), 49 * 39, 1e-6, "площадь");
});

Test("PositivePart совпадает с численным интегрированием", () =>
{
    var rnd = new Random(3);
    for (int k = 0; k < 200; k++)
    {
        double d0 = rnd.NextDouble() * 4 - 2, d1 = rnd.NextDouble() * 4 - 2, d2 = rnd.NextDouble() * 4 - 2;
        var (v, a) = VolumeCalculator.PositivePart(1.0, d0, d1, d2);
        // numeric over unit-area triangle using barycentric sampling
        int N = 400; double s = 0, sa = 0; int cnt = 0;
        for (int i = 0; i < N; i++)
            for (int j = 0; j < N - i; j++)
            {
                double u = (i + 1.0 / 3) / N, w = (j + 1.0 / 3) / N, l = 1 - u - w;
                double d = u * d0 + w * d1 + l * d2;
                if (d > 0) { s += d; sa++; }
                cnt++;
            }
        Near(v, s / cnt, 0.01, "объём");
        Near(a, sa / cnt, 0.01, "площадь");
    }
});

Test("Объём: наклонная плоскость к отметке (точно)", () =>
{
    var pts = new List<Vec3>();
    for (int i = 0; i <= 20; i++) for (int j = 0; j <= 10; j++) pts.Add(new(i, j, 0.5 * i));
    var tin = Tin.FromPoints(pts);
    var r = VolumeCalculator.SurfaceToPlane(tin, PlaneZ.Horizontal(5));
    // z = 0.5x, plane 5: above for x>10: ∫10..20 (0.5x-5) dx * 10 = 25*10 = 250; below same
    Near(r.Cut, 250, 1e-6, "выемка");
    Near(r.Fill, 250, 1e-6, "насыпь");
    Near(r.CutArea, 100, 1e-6, "площадь выемки");
});

Test("Объём: конус (насыпь) ~ πr²h/3", () =>
{
    var pts = new List<Vec3>();
    double R = 20, H = 6;
    for (double x = -30; x <= 30; x += 0.25) for (double y = -30; y <= 30; y += 0.25)
    {
        double r = Math.Sqrt(x * x + y * y);
        pts.Add(new(x, y, 100 + Math.Max(0, H * (1 - r / R))));
    }
    var tin = Tin.FromPoints(pts);
    var st = VolumeCalculator.Stockpile(tin, null, StockpileBase.PerimeterPlane);
    double exact = Math.PI * R * R * H / 3;
    Near(st.Cut, exact, exact * 0.005, "объём склада");
    var circle = Enumerable.Range(0, 64).Select(i => new Vec2(25 * Math.Cos(i * Math.PI / 32), 25 * Math.Sin(i * Math.PI / 32))).ToList();
    var st2 = VolumeCalculator.Stockpile(tin, circle);
    Near(st2.Cut, exact, exact * 0.01, "объём склада в границе");
});

Test("Объём между поверхностями: сдвиг на 1 м = площадь", () =>
{
    var a = new List<Vec3>(); var b = new List<Vec3>();
    for (int i = 0; i <= 50; i++) for (int j = 0; j <= 50; j++) { a.Add(new(i, j, Math.Sin(i * 0.2))); b.Add(new(i, j, Math.Sin(i * 0.2) + 1)); }
    var (r, dz, _) = VolumeCalculator.SurfaceToSurface(Tin.FromPoints(a), Tin.FromPoints(b), 0.5);
    Near(r.Fill, 2500, 1.0, "насыпь");
    Near(r.Cut, 0, 1e-6, "выемка");
    Assert(dz.V.Where(v => !float.IsNaN(v)).All(v => Math.Abs(v - 1) < 1e-4), "dz должен быть 1");
});

Test("Горизонтали конуса — окружности правильного радиуса", () =>
{
    var pts = new List<Vec3>();
    for (double x = -25; x <= 25; x += 0.5) for (double y = -25; y <= 25; y += 0.5)
        pts.Add(new(x, y, Math.Max(0, 10 - Math.Sqrt(x * x + y * y) / 2)));
    var tin = Tin.FromPoints(pts);
    var lines = ContourGenerator.Generate(tin, 1.0, 5);
    var c5 = lines.Where(l => Math.Abs(l.Level - 5) < 1e-9).ToList();
    Assert(c5.Count == 1, $"на отметке 5 ожидалась 1 линия, получено {c5.Count}");
    Assert(c5[0].Closed, "линия должна быть замкнутой");
    Assert(c5[0].Major, "отметка 5 — утолщённая");
    foreach (var p in c5[0].Points) Near(Math.Sqrt(p.X * p.X + p.Y * p.Y), 10, 0.3, "радиус");
});

Test("Редактирование: вырезка и заполнение пустот", () =>
{
    var pts = new List<Vec3>();
    for (int i = 0; i <= 40; i++) for (int j = 0; j <= 40; j++) pts.Add(new(i, j, i * 0.1));
    var tin = Tin.FromPoints(pts);
    var poly = new List<Vec2> { new(10.5, 10.5), new(20.5, 10.5), new(20.5, 20.5), new(10.5, 20.5) };
    var cut = SurfaceEdits.RemoveInside(tin, poly);
    Assert(cut.Area2D() < 1600 - 90, "дыра не вырезана");
    var filled = SurfaceEdits.FillHoles(cut);
    Near(filled.Area2D(), 1600, 1e-6, "площадь после заполнения");
    var trimmed = SurfaceEdits.TrimOutside(tin, poly);
    Near(trimmed.Area2D(), 100, 15, "площадь после обрезки");
    Assert(!double.IsNaN(filled.ZAt(15, 15)), "заполненная область должна иметь отметку");
    Near(filled.ZAt(15, 15), 1.5, 0.11, "отметка в заполненной области");
});

Test("Удаление длинных рёбер (по границе)", () =>
{
    var pts = new List<Vec3>();
    for (int i = 0; i <= 20; i++) for (int j = 0; j <= 20; j++) pts.Add(new(i, j, 0));
    pts.Add(new(60, 10, 0)); // isolated far point creates long hull edges
    var tin = Tin.FromPoints(pts);
    var cleaned = SurfaceEdits.RemoveLongEdges(tin, 5);
    Near(cleaned.Area2D(), 400, 1e-6, "площадь");
});

Test("LAS: запись и чтение", () =>
{
    var frame = new CoordinateFrame(); frame.Set(new Vec3(500000, 6000000, 100));
    var pc = new PointCloud(1000) { HasColor = true, HasIntensity = true, HasClassification = true };
    var rnd = new Random(5);
    for (int i = 0; i < pc.Count; i++)
    {
        pc.X[i] = (float)(rnd.NextDouble() * 100); pc.Y[i] = (float)(rnd.NextDouble() * 100); pc.Z[i] = (float)(rnd.NextDouble() * 10);
        pc.R[i] = (byte)rnd.Next(256); pc.G[i] = (byte)rnd.Next(256); pc.B[i] = (byte)rnd.Next(256);
        pc.Intensity[i] = (ushort)rnd.Next(65536); pc.Classification[i] = (byte)rnd.Next(10); pc.ReturnNumber[i] = 1;
    }
    var path = Path.Combine(tmp, "t.las");
    LasWriter.Write(path, pc, frame);
    var f2 = new CoordinateFrame();
    var (r, h) = LasReader.Read(path, f2);
    Assert(r.Count == pc.Count, "число точек");
    Assert(h.PointFormat == 3, "формат");
    for (int i = 0; i < pc.Count; i++)
    {
        double wx1 = pc.X[i] + frame.Origin.X, wx2 = r.X[i] + f2.Origin.X;
        Near(wx2, wx1, 0.001, "X");
        Assert(r.R[i] == pc.R[i] && r.Classification[i] == pc.Classification[i] && r.Intensity[i] == pc.Intensity[i], "атрибуты");
    }
});

Test("LAZ: декодирование pf1/pf3/pf6/pf8 совпадает с LAS", () =>
{
    var dataDir = Path.Combine(AppContext.BaseDirectory, "data");
    foreach (var name in new[] { "small_pf1", "small_pf3", "small_pf6", "small_pf8" })
    {
        var fa = new CoordinateFrame(); var fb = new CoordinateFrame();
        var (a, ha) = LasReader.Read(Path.Combine(dataDir, name + ".las"), fa);
        var (b, hb) = LasReader.Read(Path.Combine(dataDir, name + ".laz"), fb);
        Assert(hb.Compressed && !ha.Compressed, name + ": флаги сжатия");
        Assert(a.Count == b.Count && a.Count > 50_000, name + ": число точек");
        for (int i = 0; i < a.Count; i++)
        {
            if (a.X[i] != b.X[i] || a.Y[i] != b.Y[i] || a.Z[i] != b.Z[i] || a.Intensity[i] != b.Intensity[i] ||
                a.Classification[i] != b.Classification[i] || a.R[i] != b.R[i] || a.G[i] != b.G[i] || a.B[i] != b.B[i] || a.ReturnNumber[i] != b.ReturnNumber[i])
                throw new Exception($"{name}: точка {i} отличается");
        }
    }
});

Test("XYZ/CSV: автоопределение формата", () =>
{
    var p1 = Path.Combine(tmp, "a.xyz");
    File.WriteAllText(p1, "412001.123 6123001.5 151.2 120 200 30\n412002.1 6123002.5 151.4 121 201 31\n412003.1 6123003.5 151.6 122 202 32\n");
    var pc1 = TextPointReader.Read(p1, new CoordinateFrame());
    Assert(pc1.Count == 3 && pc1.HasColor && pc1.R[1] == 121, "XYZRGB");
    var p2 = Path.Combine(tmp, "b.csv");
    File.WriteAllText(p2, "P;N;E;Z;D\n1;6123001,5;412001,1;151,2;угол\n2;6123002,5;412002,1;151,4;ось\n");
    var f2 = new CoordinateFrame();
    var pc2 = TextPointReader.Read(p2, f2);
    Assert(pc2.Count == 2, "число точек PNEZD");
    Near(pc2.X[0] + f2.Origin.X, 412001.1, 1e-3, "E→X");
    Near(pc2.Y[0] + f2.Origin.Y, 6123001.5, 1e-3, "N→Y");
    var p3 = Path.Combine(tmp, "c.txt");
    File.WriteAllText(p3, "1,412001.1,6123001.5,151.2,КТ\n2,412002.1,6123002.5,151.4,КТ\n");
    var f3 = new CoordinateFrame();
    var pc3 = TextPointReader.Read(p3, f3);
    Near(pc3.Z[1] + f3.Origin.Z, 151.4, 1e-3, "PENZD Z");
});

Test("PLY / OBJ / LandXML: экспорт и импорт", () =>
{
    var frame = new CoordinateFrame(); frame.Set(new Vec3(1000, 2000, 10));
    var pts = new List<Vec3>();
    for (int i = 0; i <= 10; i++) for (int j = 0; j <= 10; j++) pts.Add(new(i, j, i * 0.3 + j * 0.1));
    var tin = Tin.FromPoints(pts);
    foreach (var (ext, write, read) in new (string, Action<string>, Func<string, CoordinateFrame, ImportResult>)[]
    {
        (".ply", p => PlyWriter.WriteMesh(p, tin, frame), (p, f) => PlyReader.Read(p, f)),
        (".obj", p => ObjIO.WriteMesh(p, tin, frame), (p, f) => ObjIO.Read(p, f)),
        (".xml", p => LandXmlIO.WriteSurface(p, "S1", tin, frame), (p, f) => LandXmlIO.Read(p, f)),
    })
    {
        var path = Path.Combine(tmp, "m" + ext);
        write(path);
        var f2 = new CoordinateFrame();
        var r = read(path, f2);
        Assert(r.Meshes.Count == 1, ext + ": нет поверхности");
        var m = r.Meshes[0].tin;
        Assert(m.TriangleCount == tin.TriangleCount, ext + ": число треугольников");
        Near(m.Area2D(), 100, 1e-3, ext + ": площадь");
        double z = m.ZAt(5.5 + frame.Origin.X - f2.Origin.X, 5.5 + frame.Origin.Y - f2.Origin.Y) + f2.Origin.Z;
        Near(z, 10 + 5.5 * 0.3 + 5.5 * 0.1, 1e-3, ext + ": отметка");
    }
    // PLY point cloud roundtrip
    var pc = new PointCloud(10) { HasColor = true };
    for (int i = 0; i < 10; i++) { pc.X[i] = i; pc.Y[i] = i * 2; pc.Z[i] = 1; pc.R[i] = (byte)(i * 20); }
    var pp = Path.Combine(tmp, "pc.ply");
    PlyWriter.WriteCloud(pp, pc, frame);
    var rr = PlyReader.Read(pp, new CoordinateFrame());
    Assert(rr.Points != null && rr.Points.Count == 10 && rr.Points.R[3] == 60, "PLY облако");
});

Test("Демо: фильтр земли (ЦМР), SOR и прореживание", () =>
{
    var frame = new CoordinateFrame();
    var sw = Stopwatch.StartNew();
    var pc = DemoData.Generate(frame, 1);
    Console.Write($"[{pc.Count:N0} точек, {sw.ElapsedMilliseconds} мс] ");
    var truthGround = pc.Classification.Select(c => c == 2).ToArray();
    var ground = GroundFilter.Classify(pc, new GroundFilterOptions(), pc.Classification.Select(c => c != 7).ToArray());
    int tp = 0, fp = 0, fn = 0;
    for (int i = 0; i < pc.Count; i++)
    {
        if (ground[i] && truthGround[i]) tp++; else if (ground[i]) fp++; else if (truthGround[i]) fn++;
    }
    double precision = tp / (double)(tp + fp), recall = tp / (double)(tp + fn);
    Console.Write($"[земля: точность {precision:P1}, полнота {recall:P1}] ");
    Assert(precision > 0.97, "точность фильтра земли");
    Assert(recall > 0.90, "полнота фильтра земли");

    var outl = PointCloudOps.StatisticalOutliers(pc, 10, 2.5);
    int noise = pc.Classification.Count(c => c == 7), found = 0, wrong = 0;
    for (int i = 0; i < pc.Count; i++) { if (outl[i] && pc.Classification[i] == 7) found++; else if (outl[i]) wrong++; }
    Console.Write($"[SOR: найдено {found}/{noise} шумовых, ложных {wrong}] ");
    Assert(found > noise * 0.8, "SOR должен находить шум");
    Assert(wrong < pc.Count * 0.02, "SOR — слишком много ложных");

    var vox = PointCloudOps.VoxelDownsample(pc, 1.0);
    Assert(vox.Count < pc.Count / 4 && vox.Count > 30_000, $"воксели: {vox.Count}");
});

Test("Демо: объём склада и объёмы между эпохами", () =>
{
    var proj = new SurveyProject();
    var e1 = new PointCloudGroup { Name = "E1", Cloud = DemoData.Generate(proj.Frame, 1) };
    var e2 = new PointCloudGroup { Name = "E2", Cloud = DemoData.Generate(proj.Frame, 2) };
    proj.Groups.Add(e1); proj.Groups.Add(e2);
    proj.Polylines.AddRange(DemoData.Polygons());
    var s1 = new Surface { Name = "ЦМР 1", Kind = SurfaceKind.Dtm, Members = { new() { Kind = MemberKind.PointGroup, RefId = e1.Id } } };
    var s2 = new Surface { Name = "ЦМР 2", Kind = SurfaceKind.Dtm, Members = { new() { Kind = MemberKind.PointGroup, RefId = e2.Id } } };
    var sw = Stopwatch.StartNew();
    s1.Rebuild(proj); s2.Rebuild(proj);
    Console.Write($"[ЦМР: {s1.Tin!.TriangleCount:N0} тр., {sw.ElapsedMilliseconds} мс] ");
    // analytic stockpile volume (epoch 1)
    double exact = 0, h = 0.05;
    for (double x = 140; x < 200; x += h) for (double y = 30; y < 90; y += h) exact += DemoData.StockpileHeight(x + h / 2, y + h / 2, 1) * h * h;
    var boundary = proj.Polylines[0].Polygon2D();
    var st = VolumeCalculator.Stockpile(s1.Tin, boundary);
    Console.Write($"[склад: {st.Cut:0.0} м³, эталон {exact:0.0}] ");
    Near(st.Cut, exact, exact * 0.04, "объём склада");

    // between epochs: expected change = Δstockpile + mound − pit
    double dExact = 0;
    for (double x = 5; x < 235; x += 0.1) for (double y = 30; y < 195; y += 0.1)
    {
        double xx = x + 0.05, yy = y + 0.05;
        dExact += (DemoData.TerrainEpoch(xx, yy, 2) - DemoData.TerrainEpoch(xx, yy, 1)) * 0.01;
    }
    var area = proj.Polylines[2].Polygon2D();
    var (r, _, _) = VolumeCalculator.SurfaceToSurface(s1.Tin, s2.Tin, 0.5, area);
    Console.Write($"[Δ: насыпь {r.Fill:0} выемка {r.Cut:0} нетто {r.Net:0}, эталон нетто {dExact:0}] ");
    Near(r.Net, dExact, Math.Abs(dExact) * 0.06 + 30, "нетто-объём");
    // building must not be part of DTM
    double zb = s1.Tin.ZAt(70, 60);
    Near(zb, DemoData.Ground(70, 60), 0.5, "ЦМР под зданием");
    // DSM must contain the roof
    var dsm = new Surface { Kind = SurfaceKind.Dsm, Options = { CellSize = 0.5 }, Members = { new() { Kind = MemberKind.PointGroup, RefId = e1.Id } } };
    dsm.Rebuild(proj);
    Assert(dsm.Tin!.ZAt(70, 60) > DemoData.Ground(70, 60) + 7, "ЦММ должна содержать крышу");
    // cut out + fill building in DSM
    var bpoly = proj.Polylines[1];
    dsm.Edits.Add(new SurfaceEdit { Kind = EditKind.CutoutAndFill, PolylineId = bpoly.Id });
    dsm.Rebuild(proj);
    Assert(dsm.Tin!.ZAt(70, 60) < DemoData.Ground(70, 60) + 1.5, "после вырезки и заполнения крыши быть не должно");
    var interp = new Surface { Kind = SurfaceKind.Interpolated, Options = { CellSize = 1, IdwRadius = 4 }, Members = { new() { Kind = MemberKind.PointGroup, RefId = e1.Id } } };
    interp.Rebuild(proj);
    Assert(interp.Tin!.TriangleCount > 50_000, "интерполированная поверхность");
    // cloud-to-surface comparison
    var (dev, stats) = Comparison.CloudToSurface(e2.Cloud, s1.Tin, 0.05);
    Assert(stats.Count > 0 && stats.Min < -2 && stats.Max > 2, "сравнение облака с поверхностью");
});

var filter = args.Length > 0 ? args[0] : null;
int pass = 0, fail = 0;
foreach (var (name, body) in tests)
{
    if (filter != null && !name.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
    var sw = Stopwatch.StartNew();
    Console.Write($"• {name} ... ");
    try { body(); Console.ForegroundColor = ConsoleColor.Green; Console.WriteLine($"OK ({sw.ElapsedMilliseconds} мс)"); pass++; }
    catch (Exception e) { Console.ForegroundColor = ConsoleColor.Red; Console.WriteLine($"ОШИБКА: {e.Message}\n{e.StackTrace}"); fail++; }
    Console.ResetColor();
}
Console.WriteLine($"\nИтого: {pass} успешно, {fail} с ошибками");
return fail == 0 ? 0 : 1;
