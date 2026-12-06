using TerraSurvey.Core.Geometry;

namespace TerraSurvey.Core.Surfaces;

public sealed class ContourLine
{
    public double Level { get; init; }
    public bool Major { get; init; }
    public bool Closed { get; init; }
    public List<Vec3> Points { get; init; } = new();
}

public static class ContourGenerator
{
    /// <summary>Generate contour polylines from a TIN.</summary>
    /// <param name="interval">Minor interval (m).</param>
    /// <param name="majorEvery">Every n-th contour is major.</param>
    public static List<ContourLine> Generate(Tin tin, double interval, int majorEvery = 5, double baseLevel = 0)
    {
        if (interval <= 0) throw new ArgumentException("Интервал должен быть > 0");
        var (zmin, zmax) = tin.ZRange();
        long first = (long)Math.Ceiling((zmin - baseLevel) / interval);
        long last = (long)Math.Floor((zmax - baseLevel) / interval);
        if (last - first > 5000) throw new InvalidOperationException("Слишком много горизонталей — увеличьте интервал");
        var result = new List<ContourLine>();
        var X = tin.X; var Y = tin.Y; var Z = tin.Z; var T = tin.T;

        var perLevel = new List<ContourLine>[Math.Max(0, (int)(last - first + 1))];
        Parallel.For(0, perLevel.Length, li =>
        {
            long idx = first + li;
            double level = baseLevel + idx * interval;
            // segments keyed by edge
            var segs = new List<(long ea, long eb)>();
            var pointOf = new Dictionary<long, Vec3>(LongKeyComparer.Instance);
            Span<long> hits = stackalloc long[3];
            for (int t = 0; t < T.Length; t += 3)
            {
                int a = T[t], b = T[t + 1], c = T[t + 2];
                double za = Adj(Z[a], level), zb = Adj(Z[b], level), zc = Adj(Z[c], level);
                double mn = Math.Min(za, Math.Min(zb, zc)), mx = Math.Max(za, Math.Max(zb, zc));
                if (level < mn || level > mx) continue;
                int h = 0;
                TryEdge(a, b, za, zb, ref h, hits);
                TryEdge(b, c, zb, zc, ref h, hits);
                TryEdge(c, a, zc, za, ref h, hits);
                if (h == 2) segs.Add((hits[0], hits[1]));
            }
            void TryEdge(int i, int j, double zi, double zj, ref int h, Span<long> hits)
            {
                if ((zi < level) == (zj < level)) return;
                long key = i < j ? Tin.EdgeKey(i, j) : Tin.EdgeKey(j, i);
                if (!pointOf.ContainsKey(key))
                {
                    double tt = (level - zi) / (zj - zi);
                    pointOf[key] = new Vec3(X[i] + (X[j] - X[i]) * tt, Y[i] + (Y[j] - Y[i]) * tt, level);
                }
                if (h < 3) hits[h++] = key;
            }
            perLevel[li] = Chain(segs, pointOf, level, majorEvery > 0 && idx % majorEvery == 0);
        });
        foreach (var l in perLevel) result.AddRange(l);
        return result;
    }

    private static double Adj(double z, double level) => z == level ? z + 1e-9 : z;

    private static List<ContourLine> Chain(List<(long a, long b)> segs, Dictionary<long, Vec3> pts, double level, bool major)
    {
        var adj = new Dictionary<long, List<int>>(LongKeyComparer.Instance);
        for (int i = 0; i < segs.Count; i++)
        {
            Add(segs[i].a, i); Add(segs[i].b, i);
        }
        void Add(long k, int i) { if (!adj.TryGetValue(k, out var l)) adj[k] = l = new List<int>(2); l.Add(i); }
        var used = new bool[segs.Count];
        var lines = new List<ContourLine>();
        // start from open ends first (nodes with degree 1), then remaining loops
        var starts = adj.Where(kv => kv.Value.Count == 1).Select(kv => kv.Key).ToList();
        foreach (var s in starts) Walk(s);
        for (int i = 0; i < segs.Count; i++) if (!used[i]) Walk(segs[i].a);
        return lines;

        void Walk(long start)
        {
            var keys = new List<long> { start };
            long cur = start;
            while (true)
            {
                int next = -1;
                foreach (var si in adj[cur]) if (!used[si]) { next = si; break; }
                if (next < 0) break;
                used[next] = true;
                cur = segs[next].a == cur ? segs[next].b : segs[next].a;
                keys.Add(cur);
                if (cur == start) break;
            }
            if (keys.Count < 2) return;
            bool closed = keys[0] == keys[^1] && keys.Count > 3;
            lines.Add(new ContourLine { Level = level, Major = major, Closed = closed, Points = keys.Select(k => pts[k]).ToList() });
        }
    }
}
