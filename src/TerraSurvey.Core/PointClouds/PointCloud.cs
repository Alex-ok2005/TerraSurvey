using TerraSurvey.Core.Geometry;

namespace TerraSurvey.Core.PointClouds;

/// <summary>
/// Project-wide local coordinate frame. World coordinates (e.g. UTM) are stored relative to
/// <see cref="Origin"/> so that float32 keeps millimetre precision.
/// </summary>
public sealed class CoordinateFrame
{
    public bool HasOrigin { get; private set; }
    public Vec3 Origin { get; private set; }

    public void Ensure(double x, double y, double z)
    {
        if (HasOrigin) return;
        Origin = new Vec3(Math.Floor(x / 100) * 100, Math.Floor(y / 100) * 100, Math.Floor(z / 10) * 10);
        HasOrigin = true;
    }

    public void Set(Vec3 origin) { Origin = origin; HasOrigin = true; }
    public void Reset() { HasOrigin = false; Origin = default; }
    public Vec3 ToLocal(Vec3 w) => w - Origin;
    public Vec3 ToWorld(Vec3 l) => l + Origin;
}

/// <summary>Structure-of-arrays point cloud in local coordinates.</summary>
public sealed class PointCloud
{
    public int Count { get; }
    public float[] X { get; }
    public float[] Y { get; }
    public float[] Z { get; }
    public byte[] R { get; }
    public byte[] G { get; }
    public byte[] B { get; }
    public ushort[] Intensity { get; }
    public byte[] Classification { get; }
    public byte[] ReturnNumber { get; }
    public bool HasColor { get; set; }
    public bool HasIntensity { get; set; }
    public bool HasClassification { get; set; }

    public PointCloud(int count)
    {
        Count = count;
        X = new float[count]; Y = new float[count]; Z = new float[count];
        R = new byte[count]; G = new byte[count]; B = new byte[count];
        Intensity = new ushort[count]; Classification = new byte[count]; ReturnNumber = new byte[count];
    }

    public BBox3 Bounds()
    {
        var b = BBox3.Empty;
        for (int i = 0; i < Count; i++) b.Add(X[i], Y[i], Z[i]);
        return b;
    }

    public void CopyPoint(int src, PointCloud dst, int di)
    {
        dst.X[di] = X[src]; dst.Y[di] = Y[src]; dst.Z[di] = Z[src];
        dst.R[di] = R[src]; dst.G[di] = G[src]; dst.B[di] = B[src];
        dst.Intensity[di] = Intensity[src]; dst.Classification[di] = Classification[src];
        dst.ReturnNumber[di] = ReturnNumber[src];
    }

    /// <summary>Returns a new cloud with the points whose mask value equals <paramref name="keep"/>.</summary>
    public PointCloud Subset(bool[] mask, bool keep = true)
    {
        int n = 0;
        for (int i = 0; i < Count; i++) if (mask[i] == keep) n++;
        var r = new PointCloud(n) { HasColor = HasColor, HasIntensity = HasIntensity, HasClassification = HasClassification };
        int k = 0;
        for (int i = 0; i < Count; i++) if (mask[i] == keep) CopyPoint(i, r, k++);
        return r;
    }

    public PointCloud Subset(IReadOnlyList<int> indices)
    {
        var r = new PointCloud(indices.Count) { HasColor = HasColor, HasIntensity = HasIntensity, HasClassification = HasClassification };
        for (int k = 0; k < indices.Count; k++) CopyPoint(indices[k], r, k);
        return r;
    }

    public static PointCloud Merge(IReadOnlyList<PointCloud> clouds)
    {
        long total = clouds.Sum(c => (long)c.Count);
        if (total > int.MaxValue) throw new InvalidOperationException("Слишком много точек для одной группы");
        var r = new PointCloud((int)total)
        {
            HasColor = clouds.Any(c => c.HasColor),
            HasIntensity = clouds.Any(c => c.HasIntensity),
            HasClassification = clouds.Any(c => c.HasClassification)
        };
        int k = 0;
        foreach (var c in clouds)
            for (int i = 0; i < c.Count; i++) c.CopyPoint(i, r, k++);
        return r;
    }

    public long MemoryBytes => (long)Count * 18;
}

/// <summary>Growable builder used by readers.</summary>
public sealed class PointCloudBuilder
{
    private readonly CoordinateFrame _frame;
    private float[] _x, _y, _z; private byte[] _r, _g, _b, _c, _ret; private ushort[] _i;
    public int Count { get; private set; }
    public bool HasColor { get; set; }
    public bool HasIntensity { get; set; }
    public bool HasClassification { get; set; }

    public PointCloudBuilder(CoordinateFrame frame, int capacity = 1 << 16)
    {
        _frame = frame;
        capacity = Math.Max(16, capacity);
        _x = new float[capacity]; _y = new float[capacity]; _z = new float[capacity];
        _r = new byte[capacity]; _g = new byte[capacity]; _b = new byte[capacity];
        _c = new byte[capacity]; _ret = new byte[capacity]; _i = new ushort[capacity];
    }

    private void Grow()
    {
        long nc = (long)_x.Length * 2;
        if (nc > Array.MaxLength) nc = Array.MaxLength;
        if (nc <= _x.Length) throw new InvalidOperationException("Превышен максимальный размер облака");
        int n = (int)nc;
        Array.Resize(ref _x, n); Array.Resize(ref _y, n); Array.Resize(ref _z, n);
        Array.Resize(ref _r, n); Array.Resize(ref _g, n); Array.Resize(ref _b, n);
        Array.Resize(ref _c, n); Array.Resize(ref _ret, n); Array.Resize(ref _i, n);
    }

    public void Add(double wx, double wy, double wz, byte r = 0, byte g = 0, byte b = 0,
        ushort intensity = 0, byte cls = 0, byte ret = 1)
    {
        if (!double.IsFinite(wx) || !double.IsFinite(wy) || !double.IsFinite(wz)) return;
        _frame.Ensure(wx, wy, wz);
        if (Count == _x.Length) Grow();
        var o = _frame.Origin;
        int k = Count++;
        _x[k] = (float)(wx - o.X); _y[k] = (float)(wy - o.Y); _z[k] = (float)(wz - o.Z);
        _r[k] = r; _g[k] = g; _b[k] = b; _i[k] = intensity; _c[k] = cls; _ret[k] = ret;
    }

    public PointCloud Build()
    {
        var pc = new PointCloud(Count) { HasColor = HasColor, HasIntensity = HasIntensity, HasClassification = HasClassification };
        Array.Copy(_x, pc.X, Count); Array.Copy(_y, pc.Y, Count); Array.Copy(_z, pc.Z, Count);
        Array.Copy(_r, pc.R, Count); Array.Copy(_g, pc.G, Count); Array.Copy(_b, pc.B, Count);
        Array.Copy(_i, pc.Intensity, Count); Array.Copy(_c, pc.Classification, Count); Array.Copy(_ret, pc.ReturnNumber, Count);
        return pc;
    }
}

/// <summary>ASPRS LAS standard classes (Russian names for UI).</summary>
public static class LasClasses
{
    public static readonly IReadOnlyDictionary<int, string> Names = new Dictionary<int, string>
    {
        [0] = "Не классифицировано (0)", [1] = "Не определено (1)", [2] = "Земля (2)",
        [3] = "Низкая растительность (3)", [4] = "Средняя растительность (4)", [5] = "Высокая растительность (5)",
        [6] = "Здания (6)", [7] = "Шум (7)", [8] = "Ключевые точки (8)", [9] = "Вода (9)",
        [10] = "Ж/д (10)", [11] = "Дорожное покрытие (11)", [13] = "Провода: экран (13)",
        [14] = "Провода (14)", [15] = "Опоры ЛЭП (15)", [17] = "Мосты (17)", [18] = "Высокий шум (18)"
    };
}
