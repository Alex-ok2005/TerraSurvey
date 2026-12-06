using System.Globalization;
using TerraSurvey.Core.PointClouds;

namespace TerraSurvey.Core.IO;

/// <summary>
/// Reader for ASCII point files (XYZ / CSV / TXT / PTS). Detects delimiter, decimal comma and header lines.
/// Supported column orders: XYZ, YXZ, XYZI, XYZRGB, XYZIRGB, PENZD (Name,E,N,Z,Desc), PNEZD (Name,N,E,Z,Desc).
/// </summary>
public static class TextPointReader
{
    public static PointCloud Read(string path, CoordinateFrame frame, ImportOptions? opt = null)
    {
        using var sr = new StreamReader(path, detectEncodingFromByteOrderMarks: true);
        return Read(sr, frame, opt);
    }

    public static PointCloud Read(TextReader reader, CoordinateFrame frame, ImportOptions? opt = null)
    {
        opt ??= new ImportOptions();
        var sample = new List<string>();
        string? line;
        while (sample.Count < 50 && (line = reader.ReadLine()) != null)
            if (!string.IsNullOrWhiteSpace(line)) sample.Add(line);
        if (sample.Count == 0) throw new InvalidDataException("Файл пуст");

        char delim = DetectDelimiter(sample);
        bool decimalComma = delim != ',' && sample.Any(s => s.Contains(',') && !s.Contains('.'));
        var order = opt.ColumnOrder.ToUpperInvariant();
        if (order == "AUTO") order = DetectOrder(sample, delim, decimalComma);

        var b = new PointCloudBuilder(frame)
        {
            HasIntensity = order.Contains('I'),
            HasColor = order.Contains("RGB")
        };
        int stride = Math.Max(1, opt.Stride);
        long n = 0;
        var fields = new string[32];
        void Handle(string l)
        {
            int cnt = Split(l, delim, fields);
            if (cnt < 3) return;
            if (!TryNum(fields[order.StartsWith('P') ? 1 : 0], decimalComma, out _)) return; // header or junk
            if (n++ % stride != 0) return;
            ParseRow(order, fields, cnt, decimalComma, b);
        }
        foreach (var s in sample) Handle(s);
        while ((line = reader.ReadLine()) != null)
            if (line.Length > 0) Handle(line);
        if (b.Count == 0) throw new InvalidDataException("Не удалось прочитать ни одной точки — проверьте порядок колонок");
        return b.Build();
    }

    private static void ParseRow(string order, string[] f, int cnt, bool dc, PointCloudBuilder b)
    {
        double x, y, z; byte r = 0, g = 0, bl = 0; ushort it = 0;
        switch (order)
        {
            case "PENZD":
                if (cnt < 4) return;
                TryNum(f[1], dc, out x); TryNum(f[2], dc, out y); TryNum(f[3], dc, out z); break;
            case "PNEZD":
                if (cnt < 4) return;
                TryNum(f[1], dc, out y); TryNum(f[2], dc, out x); TryNum(f[3], dc, out z); break;
            case "YXZ":
                TryNum(f[0], dc, out y); TryNum(f[1], dc, out x); TryNum(f[2], dc, out z); break;
            default:
                if (!TryNum(f[0], dc, out x) || !TryNum(f[1], dc, out y) || !TryNum(f[2], dc, out z)) return;
                int c = 3;
                if (order.Contains('I') && cnt > c) { TryNum(f[c], dc, out var iv); it = (ushort)Math.Clamp(iv, 0, 65535); c++; }
                if (order.Contains("RGB") && cnt >= c + 3)
                {
                    TryNum(f[c], dc, out var rv); TryNum(f[c + 1], dc, out var gv); TryNum(f[c + 2], dc, out var bv);
                    double scale = (rv <= 1 && gv <= 1 && bv <= 1 && (rv + gv + bv) > 0 && f[c].Contains('.')) ? 255 : (rv > 255 || gv > 255 || bv > 255 ? 1 / 257.0 : 1);
                    r = (byte)Math.Clamp(rv * scale, 0, 255); g = (byte)Math.Clamp(gv * scale, 0, 255); bl = (byte)Math.Clamp(bv * scale, 0, 255);
                }
                break;
        }
        b.Add(x, y, z, r, g, bl, it);
    }

    private static char DetectDelimiter(List<string> lines)
    {
        char[] cands = [';', '\t', ',', ' '];
        char best = ' '; double bestScore = -1;
        foreach (var c in cands)
        {
            var counts = lines.Select(l => Split(l, c, new string[64])).ToList();
            var mode = counts.GroupBy(v => v).OrderByDescending(g => g.Count()).First();
            if (mode.Key < 3) continue;
            double score = mode.Count() * 10 + mode.Key;
            if (c == ',' && lines.Any(l => l.Contains(';'))) score -= 100;
            if (score > bestScore) { bestScore = score; best = c; }
        }
        return best;
    }

    private static string DetectOrder(List<string> lines, char delim, bool dc)
    {
        var f = new string[64];
        // header hint
        var first = lines[0].ToUpperInvariant();
        int cnt0 = Split(lines[0], delim, f);
        if (!TryNum(f[0], dc, out _) && cnt0 >= 3 && !TryNum(f[1], dc, out _))
        {
            var names = f.Take(cnt0).Select(s => s.Trim().Trim('"').ToUpperInvariant()).ToList();
            int ix = names.FindIndex(s => s is "X" or "EASTING" or "E"), iy = names.FindIndex(s => s is "Y" or "NORTHING" or "N");
            if (ix > iy && iy >= 0) return names.Count > 3 && !names[0].StartsWith('X') && !names[0].StartsWith('Y') ? "PNEZD" : "YXZ";
            if (names.Any(n => n.StartsWith("INT")) && names.Any(n => n is "R" or "RED")) return "XYZIRGB";
            if (names.Any(n => n is "R" or "RED")) return "XYZRGB";
            if (names.Any(n => n.StartsWith("INT"))) return "XYZI";
            return "XYZ";
        }
        // data line: find a numeric one
        foreach (var l in lines)
        {
            int cnt = Split(l, delim, f);
            if (cnt < 3) continue;
            bool firstNum = TryNum(f[0], dc, out var v0);
            if (!firstNum) return "PENZD";
            bool lastNum = TryNum(f[cnt - 1], dc, out _);
            if (!lastNum && cnt >= 5) return "PENZD"; // point number, E, N, Z, description
            if (!TryNum(f[1], dc, out _) || !TryNum(f[2], dc, out _)) continue;
            // integer point id followed by three coordinates?
            if (cnt == 4 && Math.Abs(v0 - Math.Round(v0)) < 1e-9 && !f[0].Contains('.') && f[1].Contains('.')) return "PENZD";
            return cnt switch
            {
                3 => "XYZ",
                4 => "XYZI",
                6 => "XYZRGB",
                >= 7 => "XYZIRGB",
                _ => "XYZ"
            };
        }
        return "XYZ";
    }

    private static int Split(string line, char delim, string[] dst)
    {
        int n = 0;
        if (delim == ' ')
        {
            foreach (var p in line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            { if (n < dst.Length) dst[n] = p; n++; }
            return Math.Min(n, dst.Length);
        }
        foreach (var p in line.Split(delim))
        { if (n < dst.Length) dst[n] = p.Trim(); n++; }
        return Math.Min(n, dst.Length);
    }

    private static bool TryNum(string s, bool decimalComma, out double v)
    {
        s = s.Trim().Trim('"');
        if (decimalComma) s = s.Replace(',', '.');
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v);
    }
}
