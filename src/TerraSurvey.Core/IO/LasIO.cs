using System.Buffers.Binary;
using System.Text;
using TerraSurvey.Core.PointClouds;

namespace TerraSurvey.Core.IO;

public sealed class LasVlr
{
    public string UserId { get; init; } = "";
    public ushort RecordId { get; init; }
    public string Description { get; init; } = "";
    public byte[] Data { get; init; } = [];
}

public sealed class LasHeader
{
    public byte VersionMajor { get; set; }
    public byte VersionMinor { get; set; }
    public ushort HeaderSize { get; set; }
    public uint OffsetToPoints { get; set; }
    public uint VlrCount { get; set; }
    public byte PointFormat { get; set; }
    public bool Compressed { get; set; }
    public ushort RecordLength { get; set; }
    public ulong PointCount { get; set; }
    public double ScaleX { get; set; }
    public double ScaleY { get; set; }
    public double ScaleZ { get; set; }
    public double OffsetX { get; set; }
    public double OffsetY { get; set; }
    public double OffsetZ { get; set; }
    public double MinX { get; set; }
    public double MinY { get; set; }
    public double MinZ { get; set; }
    public double MaxX { get; set; }
    public double MaxY { get; set; }
    public double MaxZ { get; set; }
    public string SystemId { get; set; } = "";
    public string Software { get; set; } = "";
    public List<LasVlr> Vlrs { get; } = new();

    public static bool HasGps(int f) => f is 1 or 3 or 4 or 5 or >= 6;
    public static bool HasRgb(int f) => f is 2 or 3 or 5 or 7 or 8 or 10;
    public static int BaseSize(int f) => f switch
    {
        0 => 20, 1 => 28, 2 => 26, 3 => 34, 4 => 57, 5 => 63, 6 => 30, 7 => 36, 8 => 38, 9 => 59, 10 => 67,
        _ => throw new NotSupportedException($"Формат точек LAS {f} не поддерживается")
    };
}

public sealed class ImportOptions
{
    /// <summary>Keep every n-th point while reading (1 = all).</summary>
    public int Stride { get; set; } = 1;
    /// <summary>Column order for text formats: auto, XYZ, YXZ, XYZI, XYZRGB, XYZIRGB, PENZD, PNEZD.</summary>
    public string ColumnOrder { get; set; } = "auto";
    /// <summary>For OBJ/PLY: model uses Y as vertical axis.</summary>
    public bool YUp { get; set; }
}

public static class LasReader
{
    public static LasHeader ReadHeader(Stream s)
    {
        var buf = new byte[375];
        s.Position = 0;
        int n = ReadAtMost(s, buf, 0, 227);
        if (n < 227 || buf[0] != 'L' || buf[1] != 'A' || buf[2] != 'S' || buf[3] != 'F')
            throw new InvalidDataException("Файл не является LAS/LAZ (нет сигнатуры LASF)");
        var span = buf.AsSpan();
        var h = new LasHeader
        {
            VersionMajor = buf[24],
            VersionMinor = buf[25],
            SystemId = Encoding.ASCII.GetString(buf, 26, 32).TrimEnd('\0', ' '),
            Software = Encoding.ASCII.GetString(buf, 58, 32).TrimEnd('\0', ' '),
            HeaderSize = BinaryPrimitives.ReadUInt16LittleEndian(span[94..]),
            OffsetToPoints = BinaryPrimitives.ReadUInt32LittleEndian(span[96..]),
            VlrCount = BinaryPrimitives.ReadUInt32LittleEndian(span[100..]),
            PointFormat = (byte)(buf[104] & 0x3F),
            Compressed = (buf[104] & 0x80) != 0 || (buf[104] & 0x40) != 0,
            RecordLength = BinaryPrimitives.ReadUInt16LittleEndian(span[105..]),
            PointCount = BinaryPrimitives.ReadUInt32LittleEndian(span[107..]),
            ScaleX = BinaryPrimitives.ReadDoubleLittleEndian(span[131..]),
            ScaleY = BinaryPrimitives.ReadDoubleLittleEndian(span[139..]),
            ScaleZ = BinaryPrimitives.ReadDoubleLittleEndian(span[147..]),
            OffsetX = BinaryPrimitives.ReadDoubleLittleEndian(span[155..]),
            OffsetY = BinaryPrimitives.ReadDoubleLittleEndian(span[163..]),
            OffsetZ = BinaryPrimitives.ReadDoubleLittleEndian(span[171..]),
            MaxX = BinaryPrimitives.ReadDoubleLittleEndian(span[179..]),
            MinX = BinaryPrimitives.ReadDoubleLittleEndian(span[187..]),
            MaxY = BinaryPrimitives.ReadDoubleLittleEndian(span[195..]),
            MinY = BinaryPrimitives.ReadDoubleLittleEndian(span[203..]),
            MaxZ = BinaryPrimitives.ReadDoubleLittleEndian(span[211..]),
            MinZ = BinaryPrimitives.ReadDoubleLittleEndian(span[219..]),
        };
        if (h.VersionMinor >= 4 && h.HeaderSize >= 375)
        {
            ReadAtMost(s, buf, 227, 375 - 227);
            ulong c64 = BinaryPrimitives.ReadUInt64LittleEndian(span[247..]);
            if (c64 > 0) h.PointCount = c64;
        }
        // VLRs
        s.Position = h.HeaderSize;
        var vh = new byte[54];
        for (int i = 0; i < h.VlrCount; i++)
        {
            if (ReadAtMost(s, vh, 0, 54) < 54) break;
            var len = BinaryPrimitives.ReadUInt16LittleEndian(vh.AsSpan(20));
            var data = new byte[len];
            ReadAtMost(s, data, 0, len);
            h.Vlrs.Add(new LasVlr
            {
                UserId = Encoding.ASCII.GetString(vh, 2, 16).TrimEnd('\0', ' '),
                RecordId = BinaryPrimitives.ReadUInt16LittleEndian(vh.AsSpan(18)),
                Description = Encoding.ASCII.GetString(vh, 22, 32).TrimEnd('\0', ' '),
                Data = data
            });
        }
        return h;
    }

    internal static int ReadAtMost(Stream s, byte[] buf, int off, int count)
    {
        int total = 0;
        while (total < count)
        {
            int r = s.Read(buf, off + total, count - total);
            if (r <= 0) break;
            total += r;
        }
        return total;
    }

    public static (PointCloud cloud, LasHeader header) Read(string path, CoordinateFrame frame, ImportOptions? opt = null)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        return Read(fs, frame, opt);
    }

    public static (PointCloud cloud, LasHeader header) Read(Stream s, CoordinateFrame frame, ImportOptions? opt = null)
    {
        opt ??= new ImportOptions();
        var h = ReadHeader(s);
        if (h.PointCount > int.MaxValue) throw new InvalidDataException("Слишком много точек в файле");
        frame.Ensure(h.MinX, h.MinY, h.MinZ);
        int stride = Math.Max(1, opt.Stride);
        var builder = new PointCloudBuilder(frame, (int)Math.Min((long)h.PointCount / stride + 16, 1 << 26))
        {
            HasColor = LasHeader.HasRgb(h.PointFormat),
            HasIntensity = true,
            HasClassification = true
        };
        var sink = new LasPointSink(h, builder, stride);
        if (h.Compressed)
        {
            LazDecoder.Decode(s, h, sink.Consume);
        }
        else
        {
            s.Position = h.OffsetToPoints;
            int rl = h.RecordLength;
            const int batch = 65536;
            var buf = new byte[rl * batch];
            ulong remaining = h.PointCount;
            while (remaining > 0)
            {
                int take = (int)Math.Min((ulong)batch, remaining);
                int got = ReadAtMost(s, buf, 0, take * rl);
                int recs = got / rl;
                for (int r = 0; r < recs; r++) sink.Consume(buf.AsSpan(r * rl, rl));
                remaining -= (ulong)take;
                if (recs < take) break;
            }
        }
        var pc = builder.Build();
        sink.FinishColor(pc);
        return (pc, h);
    }
}

/// <summary>Converts raw LAS point records into cloud points.</summary>
internal sealed class LasPointSink
{
    private readonly LasHeader _h;
    private readonly PointCloudBuilder _b;
    private readonly int _stride;
    private readonly bool _ext, _rgb;
    private readonly int _rgbOff;
    private long _n;
    private ushort[]? _r16, _g16, _b16;
    private int _maxColor;
    private int _kept;

    public LasPointSink(LasHeader h, PointCloudBuilder b, int stride)
    {
        _h = h; _b = b; _stride = stride;
        _ext = h.PointFormat >= 6;
        _rgb = LasHeader.HasRgb(h.PointFormat);
        _rgbOff = h.PointFormat switch { 2 => 20, 3 or 5 => 28, 7 or 8 or 10 => 30, _ => 0 };
        if (_rgb) { _r16 = new ushort[1 << 16]; _g16 = new ushort[1 << 16]; _b16 = new ushort[1 << 16]; }
    }

    public void Consume(ReadOnlySpan<byte> rec)
    {
        if (_n++ % _stride != 0) return;
        double x = BinaryPrimitives.ReadInt32LittleEndian(rec) * _h.ScaleX + _h.OffsetX;
        double y = BinaryPrimitives.ReadInt32LittleEndian(rec[4..]) * _h.ScaleY + _h.OffsetY;
        double z = BinaryPrimitives.ReadInt32LittleEndian(rec[8..]) * _h.ScaleZ + _h.OffsetZ;
        ushort intensity = BinaryPrimitives.ReadUInt16LittleEndian(rec[12..]);
        byte ret, cls;
        if (_ext) { ret = (byte)(rec[14] & 0x0F); cls = rec[16]; }
        else { ret = (byte)(rec[14] & 0x07); cls = (byte)(rec[15] & 0x1F); }
        ushort r = 0, g = 0, bb = 0;
        if (_rgb)
        {
            r = BinaryPrimitives.ReadUInt16LittleEndian(rec[_rgbOff..]);
            g = BinaryPrimitives.ReadUInt16LittleEndian(rec[(_rgbOff + 2)..]);
            bb = BinaryPrimitives.ReadUInt16LittleEndian(rec[(_rgbOff + 4)..]);
            _maxColor = Math.Max(_maxColor, Math.Max(r, Math.Max(g, bb)));
            int k = _b.Count;
            if (k >= _r16!.Length)
            {
                Array.Resize(ref _r16, _r16.Length * 2); Array.Resize(ref _g16, _r16.Length); Array.Resize(ref _b16, _r16.Length);
            }
            _r16[k] = r; _g16![k] = g; _b16![k] = bb;
        }
        int before = _b.Count;
        _b.Add(x, y, z, 0, 0, 0, intensity, cls, ret);
        if (_b.Count > before) _kept++;
    }

    /// <summary>LAS stores 16-bit colour; many writers store 8-bit values. Scale accordingly.</summary>
    public void FinishColor(PointCloud pc)
    {
        if (!_rgb) return;
        int shift = _maxColor > 255 ? 8 : 0;
        for (int i = 0; i < pc.Count; i++)
        {
            pc.R[i] = (byte)(_r16![i] >> shift); pc.G[i] = (byte)(_g16![i] >> shift); pc.B[i] = (byte)(_b16![i] >> shift);
        }
        pc.HasColor = _maxColor > 0;
    }
}

public static class LasWriter
{
    /// <summary>Write LAS 1.2, point format 3 (GPS time + RGB), coordinates in world frame.</summary>
    public static void Write(string path, PointCloud pc, CoordinateFrame frame, double scale = 0.001)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        Write(fs, pc, frame, scale);
    }

    public static void Write(Stream s, PointCloud pc, CoordinateFrame frame, double scale = 0.001)
    {
        var o = frame.Origin;
        var b = pc.Bounds();
        if (pc.Count == 0) b = new Geometry.BBox3();
        var hdr = new byte[227];
        var sp = hdr.AsSpan();
        "LASF"u8.CopyTo(sp);
        hdr[24] = 1; hdr[25] = 2;
        Encoding.ASCII.GetBytes("TerraSurvey").CopyTo(hdr, 26);
        Encoding.ASCII.GetBytes("TerraSurvey 1.0").CopyTo(hdr, 58);
        BinaryPrimitives.WriteUInt16LittleEndian(sp[90..], (ushort)DateTime.UtcNow.DayOfYear);
        BinaryPrimitives.WriteUInt16LittleEndian(sp[92..], (ushort)DateTime.UtcNow.Year);
        BinaryPrimitives.WriteUInt16LittleEndian(sp[94..], 227);
        BinaryPrimitives.WriteUInt32LittleEndian(sp[96..], 227);
        BinaryPrimitives.WriteUInt32LittleEndian(sp[100..], 0);
        hdr[104] = 3;
        BinaryPrimitives.WriteUInt16LittleEndian(sp[105..], 34);
        BinaryPrimitives.WriteUInt32LittleEndian(sp[107..], (uint)pc.Count);
        var byRet = new uint[5];
        for (int i = 0; i < pc.Count; i++) { int r = Math.Clamp((int)pc.ReturnNumber[i], 1, 5); byRet[r - 1]++; }
        for (int i = 0; i < 5; i++) BinaryPrimitives.WriteUInt32LittleEndian(sp[(111 + 4 * i)..], byRet[i]);
        BinaryPrimitives.WriteDoubleLittleEndian(sp[131..], scale);
        BinaryPrimitives.WriteDoubleLittleEndian(sp[139..], scale);
        BinaryPrimitives.WriteDoubleLittleEndian(sp[147..], scale);
        BinaryPrimitives.WriteDoubleLittleEndian(sp[155..], o.X);
        BinaryPrimitives.WriteDoubleLittleEndian(sp[163..], o.Y);
        BinaryPrimitives.WriteDoubleLittleEndian(sp[171..], o.Z);
        BinaryPrimitives.WriteDoubleLittleEndian(sp[179..], b.MaxX + o.X);
        BinaryPrimitives.WriteDoubleLittleEndian(sp[187..], b.MinX + o.X);
        BinaryPrimitives.WriteDoubleLittleEndian(sp[195..], b.MaxY + o.Y);
        BinaryPrimitives.WriteDoubleLittleEndian(sp[203..], b.MinY + o.Y);
        BinaryPrimitives.WriteDoubleLittleEndian(sp[211..], b.MaxZ + o.Z);
        BinaryPrimitives.WriteDoubleLittleEndian(sp[219..], b.MinZ + o.Z);
        s.Write(hdr);
        var rec = new byte[34 * 4096];
        int k = 0;
        for (int i = 0; i < pc.Count; i++)
        {
            var r = rec.AsSpan(k * 34, 34);
            r.Clear();
            BinaryPrimitives.WriteInt32LittleEndian(r, (int)Math.Round(pc.X[i] / scale));
            BinaryPrimitives.WriteInt32LittleEndian(r[4..], (int)Math.Round(pc.Y[i] / scale));
            BinaryPrimitives.WriteInt32LittleEndian(r[8..], (int)Math.Round(pc.Z[i] / scale));
            BinaryPrimitives.WriteUInt16LittleEndian(r[12..], pc.Intensity[i]);
            int ret = Math.Clamp((int)pc.ReturnNumber[i], 1, 7);
            r[14] = (byte)(ret | (ret << 3));
            r[15] = (byte)(pc.Classification[i] & 0x1F);
            BinaryPrimitives.WriteUInt16LittleEndian(r[28..], (ushort)(pc.R[i] * 257));
            BinaryPrimitives.WriteUInt16LittleEndian(r[30..], (ushort)(pc.G[i] * 257));
            BinaryPrimitives.WriteUInt16LittleEndian(r[32..], (ushort)(pc.B[i] * 257));
            if (++k == 4096) { s.Write(rec, 0, k * 34); k = 0; }
        }
        if (k > 0) s.Write(rec, 0, k * 34);
    }
}
