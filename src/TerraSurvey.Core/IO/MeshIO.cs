using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Xml;
using TerraSurvey.Core.Geometry;
using TerraSurvey.Core.PointClouds;
using TerraSurvey.Core.Surfaces;

namespace TerraSurvey.Core.IO;

public sealed class ImportResult
{
    public string Name { get; set; } = "";
    public PointCloud? Points { get; set; }
    public List<(string name, Tin tin)> Meshes { get; } = new();
    public List<Polyline3D> Polylines { get; } = new();
}

internal static class MeshUtil
{
    /// <summary>Orient triangles CCW in plan view (vertical triangles kept as-is).</summary>
    public static void OrientCcw(double[] x, double[] y, int[] t)
    {
        for (int i = 0; i < t.Length; i += 3)
        {
            int a = t[i], b = t[i + 1], c = t[i + 2];
            if ((x[b] - x[a]) * (y[c] - y[a]) - (y[b] - y[a]) * (x[c] - x[a]) < 0) { t[i + 1] = c; t[i + 2] = b; }
        }
    }

    public static Tin BuildTin(List<double> wx, List<double> wy, List<double> wz, List<int> tris, CoordinateFrame frame)
    {
        if (wx.Count > 0) frame.Ensure(wx.Min(), wy.Min(), wz.Min());
        var o = frame.Origin;
        var x = wx.Select(v => v - o.X).ToArray();
        var y = wy.Select(v => v - o.Y).ToArray();
        var z = wz.Select(v => v - o.Z).ToArray();
        var t = tris.ToArray();
        OrientCcw(x, y, t);
        return new Tin(x, y, z, t).Compact();
    }
}

public static class PlyReader
{
    private sealed record Prop(string Name, string Type, bool IsList, string CountType);
    private sealed record Element(string Name, long Count, List<Prop> Props);

    public static ImportResult Read(string path, CoordinateFrame frame, ImportOptions? opt = null)
    {
        opt ??= new ImportOptions();
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        // header
        var headerLines = new List<string>();
        var sb = new StringBuilder();
        while (true)
        {
            int c = fs.ReadByte();
            if (c < 0) throw new InvalidDataException("Неожиданный конец заголовка PLY");
            if (c == '\n')
            {
                var l = sb.ToString().TrimEnd('\r'); sb.Clear();
                headerLines.Add(l);
                if (l == "end_header") break;
            }
            else sb.Append((char)c);
        }
        if (headerLines[0] != "ply") throw new InvalidDataException("Не PLY файл");
        string format = "ascii";
        var elements = new List<Element>();
        foreach (var l in headerLines.Skip(1))
        {
            var p = l.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (p.Length == 0) continue;
            if (p[0] == "format") format = p[1];
            else if (p[0] == "element") elements.Add(new Element(p[1], long.Parse(p[2], CultureInfo.InvariantCulture), new List<Prop>()));
            else if (p[0] == "property" && elements.Count > 0)
            {
                if (p[1] == "list") elements[^1].Props.Add(new Prop(p[4], p[3], true, p[2]));
                else elements[^1].Props.Add(new Prop(p[2], p[1], false, ""));
            }
        }
        bool ascii = format == "ascii", be = format == "binary_big_endian";
        var res = new ImportResult { Name = Path.GetFileNameWithoutExtension(path) };
        var vx = new List<double>(); var vy = new List<double>(); var vz = new List<double>();
        var vr = new List<byte>(); var vg = new List<byte>(); var vb = new List<byte>(); var vi = new List<ushort>(); var vc = new List<byte>();
        var tris = new List<int>();
        bool hasColor = false, hasInt = false, hasCls = false;
        TextReader? tr = ascii ? new StreamReader(fs, Encoding.ASCII) : null;
        var br = ascii ? null : new BinaryReader(fs);
        foreach (var el in elements)
        {
            for (long k = 0; k < el.Count; k++)
            {
                string[]? tok = null; int ti = 0;
                if (ascii)
                {
                    string? line;
                    do { line = tr!.ReadLine(); } while (line != null && line.Trim().Length == 0);
                    if (line == null) throw new InvalidDataException("Неожиданный конец данных PLY");
                    tok = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                }
                double Next(string type) => ascii ? double.Parse(tok![ti++], CultureInfo.InvariantCulture) : ReadBin(br!, type, be);
                if (el.Name == "vertex")
                {
                    double x = 0, y = 0, z = 0, r = 0, g = 0, b = 0, it = 0, cl = 0; bool cf = false;
                    foreach (var p in el.Props)
                    {
                        if (p.IsList) { int cnt = (int)Next(p.CountType); for (int j = 0; j < cnt; j++) Next(p.Type); continue; }
                        double v = Next(p.Type);
                        switch (p.Name.ToLowerInvariant())
                        {
                            case "x": x = v; break;
                            case "y": y = v; break;
                            case "z": z = v; break;
                            case "red": case "diffuse_red": case "r": r = v; hasColor = true; cf = p.Type.StartsWith("float") || p.Type == "double"; break;
                            case "green": case "diffuse_green": case "g": g = v; break;
                            case "blue": case "diffuse_blue": case "b": b = v; break;
                            case "intensity": case "scalar_intensity": case "reflectance": hasInt = true; it = v; break;
                            case "classification": case "scalar_classification": case "class": hasCls = true; cl = v; break;
                        }
                    }
                    if (opt.YUp) (y, z) = (-z, y);
                    double cs = cf ? 255 : (r > 255 || g > 255 || b > 255 ? 1 / 257.0 : 1);
                    vx.Add(x); vy.Add(y); vz.Add(z);
                    vr.Add((byte)Math.Clamp(r * cs, 0, 255)); vg.Add((byte)Math.Clamp(g * cs, 0, 255)); vb.Add((byte)Math.Clamp(b * cs, 0, 255));
                    vi.Add((ushort)Math.Clamp(it <= 1 && it > 0 ? it * 65535 : it, 0, 65535)); vc.Add((byte)Math.Clamp(cl, 0, 255));
                }
                else if (el.Name == "face")
                {
                    foreach (var p in el.Props)
                    {
                        if (!p.IsList) { Next(p.Type); continue; }
                        int cnt = (int)Next(p.CountType);
                        var idx = new int[cnt];
                        for (int j = 0; j < cnt; j++) idx[j] = (int)Next(p.Type);
                        if (p.Name is "vertex_indices" or "vertex_index")
                            for (int j = 1; j + 1 < cnt; j++) { tris.Add(idx[0]); tris.Add(idx[j]); tris.Add(idx[j + 1]); }
                    }
                }
                else
                {
                    foreach (var p in el.Props)
                    {
                        if (p.IsList) { int cnt = (int)Next(p.CountType); for (int j = 0; j < cnt; j++) Next(p.Type); }
                        else Next(p.Type);
                    }
                }
            }
        }
        if (vx.Count == 0) throw new InvalidDataException("В PLY нет вершин");
        frame.Ensure(vx.Min(), vy.Min(), vz.Min());
        if (tris.Count > 0)
        {
            res.Meshes.Add((res.Name, MeshUtil.BuildTin(vx, vy, vz, tris, frame)));
        }
        else
        {
            var bld = new PointCloudBuilder(frame, vx.Count) { HasColor = hasColor, HasIntensity = hasInt, HasClassification = hasCls };
            for (int i = 0; i < vx.Count; i++) bld.Add(vx[i], vy[i], vz[i], vr[i], vg[i], vb[i], vi[i], vc[i]);
            res.Points = bld.Build();
        }
        return res;
    }

    private static double ReadBin(BinaryReader br, string type, bool be)
    {
        switch (type)
        {
            case "char": case "int8": return br.ReadSByte();
            case "uchar": case "uint8": return br.ReadByte();
            case "short": case "int16": { var v = br.ReadInt16(); return be ? BinaryPrimitives.ReverseEndianness(v) : v; }
            case "ushort": case "uint16": { var v = br.ReadUInt16(); return be ? BinaryPrimitives.ReverseEndianness(v) : v; }
            case "int": case "int32": { var v = br.ReadInt32(); return be ? BinaryPrimitives.ReverseEndianness(v) : v; }
            case "uint": case "uint32": { var v = br.ReadUInt32(); return be ? BinaryPrimitives.ReverseEndianness(v) : v; }
            case "float": case "float32":
            {
                var bytes = br.ReadBytes(4);
                return be ? BinaryPrimitives.ReadSingleBigEndian(bytes) : BinaryPrimitives.ReadSingleLittleEndian(bytes);
            }
            case "double": case "float64":
            {
                var bytes = br.ReadBytes(8);
                return be ? BinaryPrimitives.ReadDoubleBigEndian(bytes) : BinaryPrimitives.ReadDoubleLittleEndian(bytes);
            }
            default: throw new InvalidDataException($"Неизвестный тип PLY: {type}");
        }
    }
}

public static class PlyWriter
{
    /// <summary>Binary little-endian PLY with colour and intensity (world coordinates as double).</summary>
    public static void WriteCloud(string path, PointCloud pc, CoordinateFrame frame)
    {
        using var fs = new FileStream(path, FileMode.Create);
        var header = "ply\nformat binary_little_endian 1.0\ncomment TerraSurvey\n" +
                     $"element vertex {pc.Count}\nproperty double x\nproperty double y\nproperty double z\n" +
                     "property uchar red\nproperty uchar green\nproperty uchar blue\nproperty ushort intensity\nproperty uchar classification\nend_header\n";
        fs.Write(Encoding.ASCII.GetBytes(header));
        using var bw = new BinaryWriter(fs);
        var o = frame.Origin;
        for (int i = 0; i < pc.Count; i++)
        {
            bw.Write(pc.X[i] + o.X); bw.Write(pc.Y[i] + o.Y); bw.Write(pc.Z[i] + o.Z);
            bw.Write(pc.R[i]); bw.Write(pc.G[i]); bw.Write(pc.B[i]); bw.Write(pc.Intensity[i]); bw.Write(pc.Classification[i]);
        }
    }

    public static void WriteMesh(string path, Tin tin, CoordinateFrame frame)
    {
        using var fs = new FileStream(path, FileMode.Create);
        var header = "ply\nformat binary_little_endian 1.0\ncomment TerraSurvey surface\n" +
                     $"element vertex {tin.VertexCount}\nproperty double x\nproperty double y\nproperty double z\n" +
                     $"element face {tin.TriangleCount}\nproperty list uchar int vertex_indices\nend_header\n";
        fs.Write(Encoding.ASCII.GetBytes(header));
        using var bw = new BinaryWriter(fs);
        var o = frame.Origin;
        for (int i = 0; i < tin.VertexCount; i++) { bw.Write(tin.X[i] + o.X); bw.Write(tin.Y[i] + o.Y); bw.Write(tin.Z[i] + o.Z); }
        for (int t = 0; t < tin.T.Length; t += 3) { bw.Write((byte)3); bw.Write(tin.T[t]); bw.Write(tin.T[t + 1]); bw.Write(tin.T[t + 2]); }
    }
}

public static class ObjIO
{
    public static ImportResult Read(string path, CoordinateFrame frame, ImportOptions? opt = null)
    {
        opt ??= new ImportOptions();
        var res = new ImportResult { Name = Path.GetFileNameWithoutExtension(path) };
        var vx = new List<double>(); var vy = new List<double>(); var vz = new List<double>();
        var tris = new List<int>();
        var ci = CultureInfo.InvariantCulture;
        foreach (var raw in File.ReadLines(path))
        {
            var line = raw.Trim();
            if (line.StartsWith("v "))
            {
                var p = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                double x = double.Parse(p[1], ci), y = double.Parse(p[2], ci), z = double.Parse(p[3], ci);
                if (opt.YUp) (y, z) = (-z, y);
                vx.Add(x); vy.Add(y); vz.Add(z);
            }
            else if (line.StartsWith("f "))
            {
                var p = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                var idx = new int[p.Length - 1];
                for (int i = 1; i < p.Length; i++)
                {
                    var s = p[i];
                    int slash = s.IndexOf('/');
                    int v = int.Parse(slash >= 0 ? s[..slash] : s, ci);
                    idx[i - 1] = v < 0 ? vx.Count + v : v - 1;
                }
                for (int j = 1; j + 1 < idx.Length; j++) { tris.Add(idx[0]); tris.Add(idx[j]); tris.Add(idx[j + 1]); }
            }
        }
        if (vx.Count == 0) throw new InvalidDataException("В OBJ нет вершин");
        if (tris.Count > 0) res.Meshes.Add((res.Name, MeshUtil.BuildTin(vx, vy, vz, tris, frame)));
        else
        {
            var b = new PointCloudBuilder(frame, vx.Count);
            for (int i = 0; i < vx.Count; i++) b.Add(vx[i], vy[i], vz[i]);
            res.Points = b.Build();
        }
        return res;
    }

    public static void WriteMesh(string path, Tin tin, CoordinateFrame frame)
    {
        using var w = new StreamWriter(path, false, new UTF8Encoding(false));
        var ci = CultureInfo.InvariantCulture;
        var o = frame.Origin;
        w.WriteLine("# TerraSurvey surface export (Z up)");
        for (int i = 0; i < tin.VertexCount; i++)
            w.WriteLine(string.Format(ci, "v {0:0.####} {1:0.####} {2:0.####}", tin.X[i] + o.X, tin.Y[i] + o.Y, tin.Z[i] + o.Z));
        for (int t = 0; t < tin.T.Length; t += 3)
            w.WriteLine($"f {tin.T[t] + 1} {tin.T[t + 1] + 1} {tin.T[t + 2] + 1}");
    }
}

public static class LandXmlIO
{
    /// <summary>Reads TIN surfaces (Pnts/Faces) and CgPoints. LandXML coordinates are "Northing Easting Elevation".</summary>
    public static ImportResult Read(string path, CoordinateFrame frame)
    {
        var res = new ImportResult { Name = Path.GetFileNameWithoutExtension(path) };
        var ci = CultureInfo.InvariantCulture;
        var settings = new XmlReaderSettings { IgnoreComments = true, IgnoreWhitespace = true, DtdProcessing = DtdProcessing.Ignore };
        using var xr = XmlReader.Create(path, settings);
        string? surfName = null;
        Dictionary<string, int>? ids = null;
        List<double>? sx = null, sy = null, sz = null; List<int>? tris = null;
        var cgx = new List<double>(); var cgy = new List<double>(); var cgz = new List<double>();
        xr.Read();
        while (!xr.EOF)
        {
            bool consumed = false;
            if (xr.NodeType == XmlNodeType.Element)
            {
                switch (xr.LocalName)
                {
                    case "Surface":
                        surfName = xr.GetAttribute("name") ?? $"Surface {res.Meshes.Count + 1}";
                        ids = new Dictionary<string, int>(); sx = new(); sy = new(); sz = new(); tris = new();
                        break;
                    case "P" when ids != null:
                    {
                        var id = xr.GetAttribute("id") ?? (sx!.Count + 1).ToString(ci);
                        var txt = xr.ReadElementContentAsString(); consumed = true;
                        var p = txt.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                        if (p.Length >= 3)
                        {
                            ids[id] = sx!.Count;
                            sy!.Add(double.Parse(p[0], ci)); sx.Add(double.Parse(p[1], ci)); sz!.Add(double.Parse(p[2], ci));
                        }
                        break;
                    }
                    case "F" when ids != null:
                    {
                        bool invisible = xr.GetAttribute("i") == "1";
                        var txt = xr.ReadElementContentAsString(); consumed = true;
                        if (invisible) break;
                        var p = txt.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                        if (p.Length >= 3 && ids.TryGetValue(p[0], out var a) && ids.TryGetValue(p[1], out var b) && ids.TryGetValue(p[2], out var c))
                        { tris!.Add(a); tris.Add(b); tris.Add(c); }
                        break;
                    }
                    case "CgPoint":
                    {
                        var txt = xr.ReadElementContentAsString(); consumed = true;
                        var p = txt.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                        if (p.Length >= 3)
                        {
                            cgy.Add(double.Parse(p[0], ci)); cgx.Add(double.Parse(p[1], ci)); cgz.Add(double.Parse(p[2], ci));
                        }
                        break;
                    }
                }
            }
            else if (xr.NodeType == XmlNodeType.EndElement && xr.LocalName == "Surface" && ids != null)
            {
                if (tris!.Count > 0) res.Meshes.Add((surfName!, MeshUtil.BuildTin(sx!, sy!, sz!, tris, frame)));
                else if (sx!.Count >= 3)
                {
                    frame.Ensure(sx.Min(), sy!.Min(), sz!.Min());
                    var o = frame.Origin;
                    res.Meshes.Add((surfName!, Tin.FromArrays(sx.Select(v => v - o.X).ToArray(), sy!.Select(v => v - o.Y).ToArray(), sz!.Select(v => v - o.Z).ToArray())));
                }
                ids = null;
            }
            if (!consumed) xr.Read();
        }
        if (cgx.Count > 0)
        {
            var b = new PointCloudBuilder(frame, cgx.Count);
            for (int i = 0; i < cgx.Count; i++) b.Add(cgx[i], cgy[i], cgz[i]);
            res.Points = b.Build();
        }
        if (res.Meshes.Count == 0 && res.Points == null) throw new InvalidDataException("В LandXML не найдено поверхностей или точек");
        return res;
    }

    public static void WriteSurface(string path, string name, Tin tin, CoordinateFrame frame)
    {
        var ci = CultureInfo.InvariantCulture;
        var o = frame.Origin;
        var settings = new XmlWriterSettings { Indent = true, Encoding = new UTF8Encoding(false) };
        using var w = XmlWriter.Create(path, settings);
        const string ns = "http://www.landxml.org/schema/LandXML-1.2";
        w.WriteStartDocument();
        w.WriteStartElement("LandXML", ns);
        w.WriteAttributeString("version", "1.2");
        w.WriteAttributeString("date", DateTime.Now.ToString("yyyy-MM-dd", ci));
        w.WriteAttributeString("time", DateTime.Now.ToString("HH:mm:ss", ci));
        w.WriteStartElement("Units", ns);
        w.WriteStartElement("Metric", ns);
        w.WriteAttributeString("linearUnit", "meter"); w.WriteAttributeString("areaUnit", "squareMeter"); w.WriteAttributeString("volumeUnit", "cubicMeter");
        w.WriteEndElement(); w.WriteEndElement();
        w.WriteStartElement("Application", ns); w.WriteAttributeString("name", "TerraSurvey"); w.WriteEndElement();
        w.WriteStartElement("Surfaces", ns);
        w.WriteStartElement("Surface", ns); w.WriteAttributeString("name", name);
        w.WriteStartElement("Definition", ns); w.WriteAttributeString("surfType", "TIN");
        w.WriteStartElement("Pnts", ns);
        for (int i = 0; i < tin.VertexCount; i++)
        {
            w.WriteStartElement("P", ns); w.WriteAttributeString("id", (i + 1).ToString(ci));
            w.WriteString(string.Format(ci, "{0:0.####} {1:0.####} {2:0.####}", tin.Y[i] + o.Y, tin.X[i] + o.X, tin.Z[i] + o.Z));
            w.WriteEndElement();
        }
        w.WriteEndElement();
        w.WriteStartElement("Faces", ns);
        for (int t = 0; t < tin.T.Length; t += 3)
        {
            w.WriteStartElement("F", ns);
            w.WriteString($"{tin.T[t] + 1} {tin.T[t + 1] + 1} {tin.T[t + 2] + 1}");
            w.WriteEndElement();
        }
        w.WriteEndElement(); w.WriteEndElement(); w.WriteEndElement(); w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndDocument();
    }
}

/// <summary>Minimal ASCII DXF (R12) writer: 3D polylines and 3DFACE entities.</summary>
public sealed class DxfWriter : IDisposable
{
    private readonly StreamWriter _w;
    private readonly Vec3 _o;
    private static readonly CultureInfo Ci = CultureInfo.InvariantCulture;

    public DxfWriter(string path, CoordinateFrame frame)
    {
        _w = new StreamWriter(path, false, Encoding.ASCII);
        _o = frame.Origin;
        P(0, "SECTION"); P(2, "ENTITIES");
    }

    private void P(int code, string v) { _w.Write(code); _w.Write('\n'); _w.Write(v); _w.Write('\n'); }
    private void P(int code, double v) => P(code, v.ToString("0.####", Ci));

    public void Polyline3D(IReadOnlyList<Vec3> pts, bool closed, string layer, int color = 256)
    {
        if (pts.Count < 2) return;
        P(0, "POLYLINE"); P(8, layer); P(62, color.ToString(Ci)); P(66, "1"); P(10, 0.0); P(20, 0.0); P(30, 0.0); P(70, (8 | (closed ? 1 : 0)).ToString(Ci));
        foreach (var p in pts)
        {
            P(0, "VERTEX"); P(8, layer); P(10, p.X + _o.X); P(20, p.Y + _o.Y); P(30, p.Z + _o.Z); P(70, "32");
        }
        P(0, "SEQEND"); P(8, layer);
    }

    public void Face(Vec3 a, Vec3 b, Vec3 c, string layer)
    {
        P(0, "3DFACE"); P(8, layer);
        P(10, a.X + _o.X); P(20, a.Y + _o.Y); P(30, a.Z + _o.Z);
        P(11, b.X + _o.X); P(21, b.Y + _o.Y); P(31, b.Z + _o.Z);
        P(12, c.X + _o.X); P(22, c.Y + _o.Y); P(32, c.Z + _o.Z);
        P(13, c.X + _o.X); P(23, c.Y + _o.Y); P(33, c.Z + _o.Z);
    }

    public void Text(Vec3 at, double height, string text, string layer)
    {
        P(0, "TEXT"); P(8, layer); P(10, at.X + _o.X); P(20, at.Y + _o.Y); P(30, at.Z + _o.Z); P(40, height); P(1, text);
    }

    public void Dispose()
    {
        P(0, "ENDSEC"); P(0, "EOF");
        _w.Dispose();
    }
}
