using TerraSurvey.Core.Geometry;

namespace TerraSurvey.Core.Surfaces;

/// <summary>Triangle-level editing operations on a TIN.</summary>
public static class SurfaceEdits
{
    /// <summary>Keep only triangles whose centroid lies inside the boundary (обрезка).</summary>
    public static Tin TrimOutside(Tin tin, IReadOnlyList<Vec2> boundary)
    {
        var tester = new Poly2.Tester(boundary);
        var remove = new bool[tin.TriangleCount];
        Parallel.For(0, tin.TriangleCount, t => { var (x, y) = tin.Centroid(t); remove[t] = !tester.Contains(x, y); });
        return tin.RemoveTriangles(remove);
    }

    /// <summary>Remove triangles whose centroid lies inside the polygon (вырезка / удаление).</summary>
    public static Tin RemoveInside(Tin tin, IReadOnlyList<Vec2> polygon)
    {
        var tester = new Poly2.Tester(polygon);
        var remove = new bool[tin.TriangleCount];
        Parallel.For(0, tin.TriangleCount, t => { var (x, y) = tin.Centroid(t); remove[t] = tester.Contains(x, y); });
        return tin.RemoveTriangles(remove);
    }

    /// <summary>Remove triangles with any 2D edge longer than maxEdge.</summary>
    public static Tin RemoveLongEdges(Tin tin, double maxEdge, bool boundaryOnly = true)
    {
        if (!boundaryOnly)
        {
            var rm = new bool[tin.TriangleCount];
            Parallel.For(0, tin.TriangleCount, t => rm[t] = tin.MaxEdge2D(t) > maxEdge);
            return tin.RemoveTriangles(rm);
        }
        // Peel from the outside: repeatedly remove boundary triangles with long edges
        // (keeps legitimately large interior triangles, removes convex-hull "webbing").
        var cur = tin;
        for (int pass = 0; pass < 10_000; pass++)
        {
            var edges = new HashSet<long>(LongKeyComparer.Instance);
            var T = cur.T;
            for (int t = 0; t < T.Length; t += 3)
                for (int k = 0; k < 3; k++) edges.Add(Tin.EdgeKey(T[t + k], T[t + (k + 1) % 3]));
            var rm = new bool[cur.TriangleCount];
            bool any = false;
            for (int t = 0; t < cur.TriangleCount; t++)
            {
                for (int k = 0; k < 3; k++)
                {
                    int a = T[3 * t + k], b = T[3 * t + (k + 1) % 3];
                    if (edges.Contains(Tin.EdgeKey(b, a))) continue; // interior edge
                    double len = Math.Sqrt(Math.Pow(cur.X[a] - cur.X[b], 2) + Math.Pow(cur.Y[a] - cur.Y[b], 2));
                    if (len > maxEdge) { rm[t] = true; any = true; break; }
                }
            }
            if (!any) break;
            cur = cur.RemoveTriangles(rm);
        }
        return cur;
    }

    /// <summary>Fill interior holes (заполнение пустот) whose area is below maxArea using ear clipping.</summary>
    public static Tin FillHoles(Tin tin, double maxArea = double.PositiveInfinity, IReadOnlyList<Vec2>? onlyInside = null)
    {
        var loops = tin.BoundaryLoops();
        if (loops.Count <= 1 && onlyInside == null)
        {
            // a single loop is the outer boundary unless clockwise
            if (loops.Count == 0 || tin.LoopSignedArea(loops[0]) > 0) return tin;
        }
        Poly2.Tester? region = onlyInside != null ? new Poly2.Tester(onlyInside) : null;
        var tris = new List<int>(tin.T);
        foreach (var loop in loops)
        {
            double a = tin.LoopSignedArea(loop);
            if (a >= 0) continue; // outer boundary (CCW)
            if (-a > maxArea) continue;
            if (loop.Count > 20_000) continue;
            if (region != null)
            {
                double cx = loop.Average(i => tin.X[i]), cy = loop.Average(i => tin.Y[i]);
                if (!region.Contains(cx, cy)) continue;
            }
            var ccw = new List<int>(loop);
            ccw.Reverse();
            EarClip(tin, ccw, tris);
        }
        return tin.WithTriangles(tris.ToArray());
    }

    /// <summary>Ear clipping of a simple CCW polygon given by vertex indices of the TIN.</summary>
    public static void EarClip(Tin tin, List<int> poly, List<int> output)
    {
        var v = new List<int>(poly);
        int guard = 0;
        while (v.Count > 3 && guard++ < 1_000_000)
        {
            if (TryClip(tin, v, output, strictDiagonal: true)) continue;
            if (TryClip(tin, v, output, strictDiagonal: false)) continue;
            // remove a degenerate (collinear) vertex and retry
            int col = -1;
            for (int i = 0; i < v.Count && col < 0; i++)
                if (Math.Abs(Cross(tin, v[(i - 1 + v.Count) % v.Count], v[i], v[(i + 1) % v.Count])) <= 1e-12) col = i;
            if (col >= 0) { v.RemoveAt(col); continue; }
            // give up: fan, keeping only positively oriented triangles
            for (int i = 1; i < v.Count - 1; i++)
                if (Cross(tin, v[0], v[i], v[i + 1]) > 0) { output.Add(v[0]); output.Add(v[i]); output.Add(v[i + 1]); }
            return;
        }
        if (v.Count == 3 && Cross(tin, v[0], v[1], v[2]) > 0) { output.Add(v[0]); output.Add(v[1]); output.Add(v[2]); }
    }

    private static bool TryClip(Tin tin, List<int> v, List<int> output, bool strictDiagonal)
    {
        for (int i = 0; i < v.Count; i++)
        {
            int ip = v[(i - 1 + v.Count) % v.Count], ic = v[i], inx = v[(i + 1) % v.Count];
            if (Cross(tin, ip, ic, inx) <= 1e-12) continue; // reflex or degenerate
            bool contains = false;
            for (int j = 0; j < v.Count; j++)
            {
                int q = v[j];
                if (q == ip || q == ic || q == inx) continue;
                if (InTri(tin, q, ip, ic, inx, strictDiagonal)) { contains = true; break; }
            }
            if (contains) continue;
            output.Add(ip); output.Add(ic); output.Add(inx);
            v.RemoveAt(i);
            return true;
        }
        return false;
    }

    private static double Cross(Tin t, int a, int b, int c) =>
        (t.X[b] - t.X[a]) * (t.Y[c] - t.Y[a]) - (t.Y[b] - t.Y[a]) * (t.X[c] - t.X[a]);

    /// <summary>
    /// Is p inside ear (a,b,c)? Points on the polygon edges a-b / b-c don't block the ear (collinear
    /// vertices), points on the diagonal c-a do (they would create a T-junction).
    /// </summary>
    private static bool InTri(Tin t, int p, int a, int b, int c, bool strictDiagonal)
    {
        if ((t.X[p] == t.X[a] && t.Y[p] == t.Y[a]) || (t.X[p] == t.X[c] && t.Y[p] == t.Y[c])) return false;
        double d1 = Cross(t, a, b, p), d2 = Cross(t, b, c, p), d3 = Cross(t, c, a, p);
        return d1 > 0 && d2 > 0 && (strictDiagonal ? d3 >= 0 : d3 > 0);
    }

    /// <summary>Densify a polyline/polygon: returns points spaced at most <paramref name="step"/> apart.</summary>
    public static List<Vec3> Densify(IReadOnlyList<Vec3> pts, double step, bool closed)
    {
        var r = new List<Vec3>();
        int n = pts.Count;
        int segs = closed ? n : n - 1;
        for (int i = 0; i < segs; i++)
        {
            var a = pts[i]; var b = pts[(i + 1) % n];
            double len = (b - a).XY.Length;
            int k = Math.Max(1, (int)Math.Ceiling(len / step));
            for (int j = 0; j < k; j++) r.Add(a + (b - a) * (j / (double)k));
        }
        if (!closed && n > 0) r.Add(pts[n - 1]);
        return r;
    }
}
