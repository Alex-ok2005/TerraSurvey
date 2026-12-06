// LASzip (LAZ) decompression for TerraSurvey.
//
// Implements the LASzip arithmetic coder and the item decompressors needed for
//   * point formats 0–5:  POINT10 v2, GPSTIME11 v2, RGB12 v2, BYTE v2 (point-wise chunked);
//   * point formats 6–8:  POINT14 v3/v4, RGB14 v3/v4, RGBNIR14 v3/v4, BYTE14 v3/v4 (layered chunked).
// Waveform items and legacy v1 items are not supported.
//
// The format follows LASzip by Martin Isenburg (rapidlasso). The implementation was cross-checked
// against the laz-rs crate (Apache License 2.0, https://github.com/laz-rs/laz-rs); see NOTICE.md.

using System.Buffers.Binary;

namespace TerraSurvey.Core.IO;

public static class LazDecoder
{
    public delegate void RecordHandler(ReadOnlySpan<byte> record);

    private sealed record Item(int Type, int Size, int Version);

    public static void Decode(Stream s, LasHeader h, RecordHandler sink)
    {
        var vlr = h.Vlrs.FirstOrDefault(v => v.UserId == "laszip encoded" && v.RecordId == 22204)
                  ?? throw new InvalidDataException("LAZ: не найден VLR LASzip");
        var d = vlr.Data;
        int compressor = BinaryPrimitives.ReadUInt16LittleEndian(d);
        uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(12));
        int numItems = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(32));
        var items = new List<Item>();
        for (int i = 0; i < numItems; i++)
        {
            int o = 34 + i * 6;
            items.Add(new Item(BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(o)), BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(o + 2)),
                BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(o + 4))));
        }
        foreach (var it in items)
        {
            if (it.Type is 9 or 13) throw new NotSupportedException("LAZ: волновые формы (waveform) не поддерживаются");
            if (it.Type <= 8 && it.Version != 2) throw new NotSupportedException($"LAZ: версия элемента {it.Type} v{it.Version} не поддерживается (нужна v2)");
            if (it.Type >= 10 && it.Version is not (3 or 4)) throw new NotSupportedException($"LAZ: версия элемента {it.Type} v{it.Version} не поддерживается");
        }
        bool layered = items.Any(i => i.Type >= 10);
        int recLen = items.Sum(i => i.Size);
        ulong total = h.PointCount;
        if (total == 0) return;

        s.Position = h.OffsetToPoints;
        var chunks = new List<(long start, long end, long count)>();
        if (compressor == 1)
        {
            chunks.Add((h.OffsetToPoints, s.Length, (long)total));
        }
        else
        {
            long tablePos = ReadI64(s);
            long chunksStart = h.OffsetToPoints + 8;
            if (tablePos <= h.OffsetToPoints)
            {
                s.Seek(-8, SeekOrigin.End);
                tablePos = ReadI64(s);
                if (tablePos <= h.OffsetToPoints) throw new InvalidDataException("LAZ: таблица чанков не найдена");
            }
            s.Position = tablePos;
            var hdr = new byte[8];
            LasReader.ReadAtMost(s, hdr, 0, 8);
            uint nChunks = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(4));
            var tableBytes = new byte[Math.Max(0, s.Length - s.Position)];
            LasReader.ReadAtMost(s, tableBytes, 0, tableBytes.Length);
            var dec = new ArithDecoder();
            dec.Init(tableBytes, 0, tableBytes.Length);
            var ic = new IntDecompressor(dec, 32, 2);
            bool variable = chunkSize == uint.MaxValue;
            long prevCount = 0, prevBytes = 0, pos = chunksStart, remaining = (long)total;
            for (int i = 0; i < nChunks; i++)
            {
                long cnt = variable ? (uint)ic.Decompress((int)prevCount, 0) : Math.Min(chunkSize, remaining);
                long bytes = (uint)ic.Decompress((int)prevBytes, 1);
                if (variable) prevCount = cnt;
                prevBytes = bytes;
                chunks.Add((pos, pos + bytes, cnt));
                pos += bytes;
                remaining -= cnt;
            }
        }

        var rec = new byte[recLen];
        long decoded = 0;
        foreach (var (start, end, count) in chunks)
        {
            if (decoded >= (long)total) break;
            long n = Math.Min(count, (long)total - decoded);
            if (n <= 0) continue;
            int len = (int)Math.Min(end - start, int.MaxValue);
            var buf = new byte[len];
            s.Position = start;
            int got = LasReader.ReadAtMost(s, buf, 0, len);
            if (got < recLen) throw new InvalidDataException("LAZ: неожиданный конец данных");
            if (layered) DecodeLayeredChunk(buf, got, n, items, recLen, rec, sink);
            else DecodePointwiseChunk(buf, got, n, items, recLen, rec, sink);
            decoded += n;
        }
    }

    private static long ReadI64(Stream s)
    {
        Span<byte> b = stackalloc byte[8];
        s.ReadExactly(b);
        return BinaryPrimitives.ReadInt64LittleEndian(b);
    }

    // ---------------------------------------------------------------- point-wise (formats 0-5)

    private interface IItemV2
    {
        void Init(ReadOnlySpan<byte> first);
        void Read(Span<byte> dst);
    }

    private static void DecodePointwiseChunk(byte[] buf, int len, long count, List<Item> items, int recLen, byte[] rec, RecordHandler sink)
    {
        var dec = new ArithDecoder();
        var readers = new List<(IItemV2 r, int off, int size)>();
        int off = 0;
        foreach (var it in items)
        {
            IItemV2 r = it.Type switch
            {
                6 => new Point10V2(dec),
                7 => new Gps11V2(dec),
                8 => new Rgb12V2(dec),
                0 => new BytesV2(dec, it.Size),
                _ => throw new NotSupportedException($"LAZ: тип элемента {it.Type} не поддерживается")
            };
            readers.Add((r, off, it.Size));
            off += it.Size;
        }
        var first = buf.AsSpan(0, recLen);
        foreach (var (r, o, sz) in readers) r.Init(first.Slice(o, sz));
        sink(first);
        if (count <= 1) return;
        dec.Init(buf, recLen, len);
        for (long i = 1; i < count; i++)
        {
            foreach (var (r, o, sz) in readers) r.Read(rec.AsSpan(o, sz));
            sink(rec);
        }
    }

    private static readonly byte[,] NumberReturnMap =
    {
        { 15, 14, 13, 12, 11, 10, 9, 8 }, { 14, 0, 1, 3, 6, 10, 10, 9 }, { 13, 1, 2, 4, 7, 11, 11, 10 }, { 12, 3, 4, 5, 8, 12, 12, 11 },
        { 11, 6, 7, 8, 9, 13, 13, 12 }, { 10, 10, 11, 12, 13, 14, 14, 13 }, { 9, 10, 11, 12, 13, 14, 15, 14 }, { 8, 9, 10, 11, 12, 13, 14, 15 }
    };

    private static readonly byte[,] NumberReturnLevel =
    {
        { 0, 1, 2, 3, 4, 5, 6, 7 }, { 1, 0, 1, 2, 3, 4, 5, 6 }, { 2, 1, 0, 1, 2, 3, 4, 5 }, { 3, 2, 1, 0, 1, 2, 3, 4 },
        { 4, 3, 2, 1, 0, 1, 2, 3 }, { 5, 4, 3, 2, 1, 0, 1, 2 }, { 6, 5, 4, 3, 2, 1, 0, 1 }, { 7, 6, 5, 4, 3, 2, 1, 0 }
    };

    private static int Fold(int n) => n < 0 ? n + 256 : n > 255 ? n - 256 : n;
    private static int Clamp8(int n) => n <= 0 ? 0 : n >= 255 ? 255 : n;
    private static uint ZeroBit0(uint n) => n & ~1u;

    private sealed class Point10V2 : IItemV2
    {
        private readonly ArithDecoder _d;
        private readonly SymModel _changed = new(64);
        private readonly IntDecompressor _icIntensity, _icPsid, _icDx, _icDy, _icZ;
        private readonly SymModel[] _scanAngle = [new(256), new(256)];
        private readonly SymModel?[] _bitByte = new SymModel?[256], _cls = new SymModel?[256], _ud = new SymModel?[256];
        private readonly StreamingMedian5[] _mx = new StreamingMedian5[16], _my = new StreamingMedian5[16];
        private readonly ushort[] _lastIntensity = new ushort[16];
        private readonly int[] _lastHeight = new int[8];
        private int _x, _y, _z; private ushort _intensity, _psid; private byte _b14, _cl, _sar, _udv;

        public Point10V2(ArithDecoder d)
        {
            _d = d;
            _icIntensity = new IntDecompressor(d, 16, 4);
            _icPsid = new IntDecompressor(d, 16, 1);
            _icDx = new IntDecompressor(d, 32, 2);
            _icDy = new IntDecompressor(d, 32, 22);
            _icZ = new IntDecompressor(d, 32, 20);
            for (int i = 0; i < 16; i++) { _mx[i] = new StreamingMedian5(); _my[i] = new StreamingMedian5(); }
        }

        public void Init(ReadOnlySpan<byte> p)
        {
            _x = BinaryPrimitives.ReadInt32LittleEndian(p); _y = BinaryPrimitives.ReadInt32LittleEndian(p[4..]); _z = BinaryPrimitives.ReadInt32LittleEndian(p[8..]);
            _intensity = 0; // LASzip v2 resets intensity of the reference point
            _b14 = p[14]; _cl = p[15]; _sar = p[16]; _udv = p[17]; _psid = BinaryPrimitives.ReadUInt16LittleEndian(p[18..]);
        }

        public void Read(Span<byte> o)
        {
            uint changed = _d.DecodeSymbol(_changed);
            int r, n, m, l;
            if (changed != 0)
            {
                if ((changed & 32) != 0)
                {
                    var mdl = _bitByte[_b14] ??= new SymModel(256);
                    _b14 = (byte)_d.DecodeSymbol(mdl);
                }
                r = _b14 & 7; n = (_b14 >> 3) & 7;
                m = NumberReturnMap[n, r]; l = NumberReturnLevel[n, r];
                if ((changed & 16) != 0)
                {
                    _intensity = (ushort)_icIntensity.Decompress(_lastIntensity[m], (uint)(m < 3 ? m : 3));
                    _lastIntensity[m] = _intensity;
                }
                else _intensity = _lastIntensity[m];
                if ((changed & 8) != 0)
                {
                    var mdl = _cls[_cl] ??= new SymModel(256);
                    _cl = (byte)_d.DecodeSymbol(mdl);
                }
                if ((changed & 4) != 0)
                {
                    int val = (int)_d.DecodeSymbol(_scanAngle[(_b14 >> 6) & 1]);
                    _sar = (byte)Fold(val + _sar);
                }
                if ((changed & 2) != 0)
                {
                    var mdl = _ud[_udv] ??= new SymModel(256);
                    _udv = (byte)_d.DecodeSymbol(mdl);
                }
                if ((changed & 1) != 0) _psid = (ushort)_icPsid.Decompress(_psid, 0);
            }
            else
            {
                r = _b14 & 7; n = (_b14 >> 3) & 7;
                m = NumberReturnMap[n, r]; l = NumberReturnLevel[n, r];
            }
            int median = _mx[m].Get();
            int diff = _icDx.Decompress(median, n == 1 ? 1u : 0u);
            _x += diff; _mx[m].Add(diff);

            median = _my[m].Get();
            uint kb = _icDx.K;
            diff = _icDy.Decompress(median, (n == 1 ? 1u : 0u) + (kb < 20 ? ZeroBit0(kb) : 20u));
            _y += diff; _my[m].Add(diff);

            kb = (_icDx.K + _icDy.K) / 2;
            _z = _icZ.Decompress(_lastHeight[l], (n == 1 ? 1u : 0u) + (kb < 18 ? ZeroBit0(kb) : 18u));
            _lastHeight[l] = _z;

            BinaryPrimitives.WriteInt32LittleEndian(o, _x); BinaryPrimitives.WriteInt32LittleEndian(o[4..], _y); BinaryPrimitives.WriteInt32LittleEndian(o[8..], _z);
            BinaryPrimitives.WriteUInt16LittleEndian(o[12..], _intensity);
            o[14] = _b14; o[15] = _cl; o[16] = _sar; o[17] = _udv;
            BinaryPrimitives.WriteUInt16LittleEndian(o[18..], _psid);
        }
    }

    private sealed class Gps11V2 : IItemV2
    {
        private const int Multi = 500, MultiMinus = -10, MultiUnchanged = Multi - MultiMinus + 1, MultiCodeFull = Multi - MultiMinus + 2, MultiTotal = Multi - MultiMinus + 6;
        private readonly ArithDecoder _d;
        private readonly SymModel _multi = new(MultiTotal), _zero = new(6);
        private readonly IntDecompressor _ic;
        private int _last, _next;
        private readonly long[] _times = new long[4];
        private readonly int[] _diffs = new int[4], _extreme = new int[4];

        public Gps11V2(ArithDecoder d) { _d = d; _ic = new IntDecompressor(d, 32, 9); }

        public void Init(ReadOnlySpan<byte> p) { _times[0] = BinaryPrimitives.ReadInt64LittleEndian(p); }

        public void Read(Span<byte> o)
        {
            Step();
            BinaryPrimitives.WriteInt64LittleEndian(o, _times[_last]);
        }

        private void Step()
        {
            int multi;
            if (_diffs[_last] == 0)
            {
                multi = (int)_d.DecodeSymbol(_zero);
                if (multi == 1)
                {
                    _diffs[_last] = _ic.Decompress(0, 0);
                    _times[_last] += _diffs[_last];
                    _extreme[_last] = 0;
                }
                else if (multi == 2)
                {
                    _next = (_next + 1) & 3;
                    long hi = _ic.Decompress((int)(_times[_last] >> 32), 8);
                    _times[_next] = (hi << 32) | _d.ReadInt();
                    _last = _next; _diffs[_last] = 0; _extreme[_last] = 0;
                }
                else if (multi > 2)
                {
                    _last = (_last + multi - 2) & 3;
                    Step();
                }
            }
            else
            {
                multi = (int)_d.DecodeSymbol(_multi);
                if (multi == 1)
                {
                    _times[_last] += _ic.Decompress(_diffs[_last], 1);
                    _extreme[_last] = 0;
                }
                else if (multi < MultiUnchanged)
                {
                    int diff;
                    if (multi == 0)
                    {
                        diff = _ic.Decompress(0, 7);
                        if (++_extreme[_last] > 3) { _diffs[_last] = diff; _extreme[_last] = 0; }
                    }
                    else if (multi < Multi)
                    {
                        diff = _ic.Decompress(unchecked(multi * _diffs[_last]), multi < 10 ? 2u : 3u);
                    }
                    else if (multi == Multi)
                    {
                        diff = _ic.Decompress(unchecked(Multi * _diffs[_last]), 4);
                        if (++_extreme[_last] > 3) { _diffs[_last] = diff; _extreme[_last] = 0; }
                    }
                    else
                    {
                        multi = Multi - multi;
                        if (multi > MultiMinus) diff = _ic.Decompress(unchecked(multi * _diffs[_last]), 5);
                        else
                        {
                            diff = _ic.Decompress(unchecked(MultiMinus * _diffs[_last]), 6);
                            if (++_extreme[_last] > 3) { _diffs[_last] = diff; _extreme[_last] = 0; }
                        }
                    }
                    _times[_last] += diff;
                }
                else if (multi == MultiCodeFull)
                {
                    _next = (_next + 1) & 3;
                    long hi = _ic.Decompress((int)(_times[_last] >> 32), 8);
                    _times[_next] = (hi << 32) | _d.ReadInt();
                    _last = _next; _diffs[_last] = 0; _extreme[_last] = 0;
                }
                else if (multi > MultiCodeFull)
                {
                    _last = (_last + multi - MultiCodeFull) & 3;
                    Step();
                }
            }
        }
    }

    private sealed class RgbModels
    {
        public readonly SymModel Used = new(128);
        public readonly SymModel[] Diff = [new(256), new(256), new(256), new(256), new(256), new(256)];
    }

    /// <summary>Shared RGB v2 algorithm (also used by v3 per context).</summary>
    private static void DecodeRgb(ArithDecoder d, RgbModels m, ushort[] last, ushort[] cur)
    {
        uint sym = d.DecodeSymbol(m.Used);
        int r, g, b;
        if ((sym & 1) != 0) r = Fold((int)d.DecodeSymbol(m.Diff[0]) + (last[0] & 255)); else r = last[0] & 0xFF;
        if ((sym & 2) != 0) r |= Fold((int)d.DecodeSymbol(m.Diff[1]) + (last[0] >> 8)) << 8; else r |= last[0] & 0xFF00;
        if ((sym & 64) != 0)
        {
            int diff = (r & 0xFF) - (last[0] & 0xFF);
            if ((sym & 4) != 0) g = Fold((int)d.DecodeSymbol(m.Diff[2]) + Clamp8(diff + (last[1] & 255))); else g = last[1] & 0xFF;
            if ((sym & 16) != 0)
            {
                int c = (int)d.DecodeSymbol(m.Diff[4]);
                diff = (diff + ((g & 0xFF) - (last[1] & 0xFF))) / 2;
                b = Fold(c + Clamp8(diff + (last[2] & 255)));
            }
            else b = last[2] & 0xFF;
            diff = (r >> 8) - (last[0] >> 8);
            if ((sym & 8) != 0) g |= Fold((int)d.DecodeSymbol(m.Diff[3]) + Clamp8(diff + (last[1] >> 8))) << 8; else g |= last[1] & 0xFF00;
            if ((sym & 32) != 0)
            {
                int c = (int)d.DecodeSymbol(m.Diff[5]);
                diff = (diff + ((g >> 8) - (last[1] >> 8))) / 2;
                b |= Fold(c + Clamp8(diff + (last[2] >> 8))) << 8;
            }
            else b |= last[2] & 0xFF00;
        }
        else { g = r; b = r; }
        cur[0] = (ushort)r; cur[1] = (ushort)g; cur[2] = (ushort)b;
    }

    private sealed class Rgb12V2 : IItemV2
    {
        private readonly ArithDecoder _d;
        private readonly RgbModels _m = new();
        private readonly ushort[] _last = new ushort[3], _cur = new ushort[3];
        public Rgb12V2(ArithDecoder d) => _d = d;
        public void Init(ReadOnlySpan<byte> p) { for (int i = 0; i < 3; i++) _last[i] = BinaryPrimitives.ReadUInt16LittleEndian(p[(2 * i)..]); }
        public void Read(Span<byte> o)
        {
            DecodeRgb(_d, _m, _last, _cur);
            for (int i = 0; i < 3; i++) { _last[i] = _cur[i]; BinaryPrimitives.WriteUInt16LittleEndian(o[(2 * i)..], _cur[i]); }
        }
    }

    private sealed class BytesV2 : IItemV2
    {
        private readonly ArithDecoder _d;
        private readonly SymModel[] _m;
        private readonly byte[] _last;
        public BytesV2(ArithDecoder d, int n) { _d = d; _m = Enumerable.Range(0, n).Select(_ => new SymModel(256)).ToArray(); _last = new byte[n]; }
        public void Init(ReadOnlySpan<byte> p) => p.CopyTo(_last);
        public void Read(Span<byte> o)
        {
            for (int i = 0; i < _last.Length; i++) _last[i] = (byte)Fold(_last[i] + (int)_d.DecodeSymbol(_m[i]));
            _last.CopyTo(o);
        }
    }

    // ---------------------------------------------------------------- layered (formats 6-8)

    private interface IItemV3
    {
        void Init(ReadOnlySpan<byte> first, ref int context);
        void ReadLayerSizes(byte[] buf, ref int pos);
        void ReadLayers(byte[] buf, ref int pos, int len);
        void Read(Span<byte> dst, ref int context);
    }

    private static uint U32(byte[] b, ref int pos)
    {
        uint v = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(pos));
        pos += 4;
        return v;
    }

    /// <summary>Init a layer decoder over [pos, pos+size); returns whether the layer carries data.</summary>
    private static bool Layer(ArithDecoder d, byte[] buf, ref int pos, uint size, int len, bool requested = true)
    {
        int start = pos;
        pos += (int)size;
        if (size == 0 || !requested) return false;
        d.Init(buf, start, Math.Min(pos, len));
        return true;
    }

    private static void DecodeLayeredChunk(byte[] buf, int len, long count, List<Item> items, int recLen, byte[] rec, RecordHandler sink)
    {
        var readers = new List<(IItemV3 r, int off, int size)>();
        int off = 0;
        foreach (var it in items)
        {
            IItemV3 r = it.Type switch
            {
                10 => new Point14V3(),
                11 => new Rgb14V3(),
                12 => new RgbNir14V3(),
                14 => new Bytes14V3(it.Size),
                0 => new Bytes14V3(it.Size),
                _ => throw new NotSupportedException($"LAZ: тип элемента {it.Type} не поддерживается")
            };
            readers.Add((r, off, it.Size));
            off += it.Size;
        }
        var first = buf.AsSpan(0, recLen);
        int pos = recLen;
        uint inChunk = U32(buf, ref pos);
        int context = 0;
        foreach (var (r, o, sz) in readers) r.Init(first.Slice(o, sz), ref context);
        foreach (var (r, _, _) in readers) r.ReadLayerSizes(buf, ref pos);
        foreach (var (r, _, _) in readers) r.ReadLayers(buf, ref pos, len);
        sink(first);
        long n = Math.Min(count, inChunk);
        for (long i = 1; i < n; i++)
        {
            // As in LASzip, the context is a per-point variable that starts at 0 and is only
            // updated by the POINT14 reader when the scanner channel changes.
            context = 0;
            foreach (var (r, o, sz) in readers) r.Read(rec.AsSpan(o, sz), ref context);
            sink(rec);
        }
    }

    private static readonly byte[,] NumberReturnMap6 =
    {
        { 0, 1, 2, 3, 4, 5, 3, 4, 4, 5, 5, 5, 5, 5, 5, 5 }, { 1, 0, 1, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3 },
        { 2, 1, 2, 4, 4, 4, 4, 4, 4, 4, 4, 3, 3, 3, 3, 3 }, { 3, 3, 4, 5, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4 },
        { 4, 3, 4, 4, 5, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4 }, { 5, 3, 4, 4, 4, 5, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4 },
        { 3, 3, 4, 4, 4, 4, 5, 4, 4, 4, 4, 4, 4, 4, 4, 4 }, { 4, 3, 4, 4, 4, 4, 4, 5, 4, 4, 4, 4, 4, 4, 4, 4 },
        { 4, 3, 4, 4, 4, 4, 4, 4, 5, 4, 4, 4, 4, 4, 4, 4 }, { 5, 3, 4, 4, 4, 4, 4, 4, 4, 5, 4, 4, 4, 4, 4, 4 },
        { 5, 3, 4, 4, 4, 4, 4, 4, 4, 4, 5, 4, 4, 4, 4, 4 }, { 5, 3, 3, 4, 4, 4, 4, 4, 4, 4, 4, 5, 5, 4, 4, 4 },
        { 5, 3, 3, 4, 4, 4, 4, 4, 4, 4, 4, 5, 5, 5, 4, 4 }, { 5, 3, 3, 4, 4, 4, 4, 4, 4, 4, 4, 4, 5, 5, 5, 4 },
        { 5, 3, 3, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 5, 5, 5 }, { 5, 3, 3, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 5, 5 }
    };

    private static int Level8(int n, int r) => Math.Min(7, Math.Abs(n - r));

    private sealed class P14
    {
        public int X, Y, Z; public ushort Intensity; public int Ret, Num; public int ClassFlags, Channel; public bool ScanDir, Edge;
        public byte Cls, UserData; public short ScanAngle; public ushort Psid; public double Gps; public bool GpsChange;
        public P14 Clone() => (P14)MemberwiseClone();

        public static P14 Parse(ReadOnlySpan<byte> p) => new()
        {
            X = BinaryPrimitives.ReadInt32LittleEndian(p), Y = BinaryPrimitives.ReadInt32LittleEndian(p[4..]), Z = BinaryPrimitives.ReadInt32LittleEndian(p[8..]),
            Intensity = BinaryPrimitives.ReadUInt16LittleEndian(p[12..]),
            Ret = p[14] & 15, Num = p[14] >> 4,
            ClassFlags = p[15] & 15, Channel = (p[15] >> 4) & 3, ScanDir = (p[15] & 64) != 0, Edge = (p[15] & 128) != 0,
            Cls = p[16], UserData = p[17], ScanAngle = BinaryPrimitives.ReadInt16LittleEndian(p[18..]), Psid = BinaryPrimitives.ReadUInt16LittleEndian(p[20..]),
            Gps = BinaryPrimitives.ReadDoubleLittleEndian(p[22..])
        };

        public void Write(Span<byte> o)
        {
            BinaryPrimitives.WriteInt32LittleEndian(o, X); BinaryPrimitives.WriteInt32LittleEndian(o[4..], Y); BinaryPrimitives.WriteInt32LittleEndian(o[8..], Z);
            BinaryPrimitives.WriteUInt16LittleEndian(o[12..], Intensity);
            o[14] = (byte)((Ret & 15) | (Num << 4));
            o[15] = (byte)((ClassFlags & 15) | ((Channel & 3) << 4) | (ScanDir ? 64 : 0) | (Edge ? 128 : 0));
            o[16] = Cls; o[17] = UserData;
            BinaryPrimitives.WriteInt16LittleEndian(o[18..], ScanAngle); BinaryPrimitives.WriteUInt16LittleEndian(o[20..], Psid);
            BinaryPrimitives.WriteDoubleLittleEndian(o[22..], Gps);
        }
    }

    private sealed class P14Context
    {
        public bool Unused = true;
        public P14 Last = new();
        public readonly ushort[] LastIntensity = new ushort[8];
        public readonly StreamingMedian5[] Mx = new StreamingMedian5[12], My = new StreamingMedian5[12];
        public readonly int[] LastZ = new int[8];
        public SymModel[] Changed = null!; public SymModel Scanner = null!; public SymModel?[] NumRet = null!, RetNum = null!; public SymModel RetGpsSame = null!;
        public SymModel?[] Cls = null!, Flags = null!, Ud = null!;
        public IntDecompressor Dx = null!, Dy = null!, Iz = null!, Ii = null!, Isa = null!, Ips = null!;

        public void Create(ArithDecoder xy, ArithDecoder z, ArithDecoder inten, ArithDecoder sa, ArithDecoder ps, P14 from)
        {
            Changed = Enumerable.Range(0, 8).Select(_ => new SymModel(128)).ToArray();
            Scanner = new SymModel(3);
            NumRet = new SymModel?[16]; RetNum = new SymModel?[16];
            RetGpsSame = new SymModel(13);
            Cls = new SymModel?[64]; Flags = new SymModel?[64]; Ud = new SymModel?[64];
            Dx = new IntDecompressor(xy, 32, 2); Dy = new IntDecompressor(xy, 32, 22);
            Iz = new IntDecompressor(z, 32, 20); Ii = new IntDecompressor(inten, 16, 4);
            Isa = new IntDecompressor(sa, 16, 2); Ips = new IntDecompressor(ps, 16, 1);
            for (int i = 0; i < 12; i++) { Mx[i] = new StreamingMedian5(); My[i] = new StreamingMedian5(); }
            Last = from.Clone();
            Last.GpsChange = false;
            Array.Fill(LastZ, from.Z);
            Array.Fill(LastIntensity, from.Intensity);
            Unused = false;
        }
    }

    private sealed class Point14V3 : IItemV3
    {
        private readonly ArithDecoder _xy = new(), _z = new(), _cls = new(), _flags = new(), _int = new(), _sa = new(), _ud = new(), _ps = new(), _gps = new();
        private readonly uint[] _sizes = new uint[9];
        private bool _hasZ, _hasCls, _hasFlags, _hasInt, _hasSa, _hasUd, _hasPs;
        private readonly P14Context[] _ctx = [new(), new(), new(), new()];
        private int _cur;

        public void Init(ReadOnlySpan<byte> first, ref int context)
        {
            var p = P14.Parse(first);
            _cur = p.Channel;
            context = _cur;
            _ctx[_cur].Create(_xy, _z, _int, _sa, _ps, p);
        }

        public void ReadLayerSizes(byte[] buf, ref int pos) { for (int i = 0; i < 9; i++) _sizes[i] = U32(buf, ref pos); }

        public void ReadLayers(byte[] buf, ref int pos, int len)
        {
            Layer(_xy, buf, ref pos, _sizes[0], len);
            _hasZ = Layer(_z, buf, ref pos, _sizes[1], len);
            _hasCls = Layer(_cls, buf, ref pos, _sizes[2], len);
            _hasFlags = Layer(_flags, buf, ref pos, _sizes[3], len);
            _hasInt = Layer(_int, buf, ref pos, _sizes[4], len);
            _hasSa = Layer(_sa, buf, ref pos, _sizes[5], len);
            _hasUd = Layer(_ud, buf, ref pos, _sizes[6], len);
            _hasPs = Layer(_ps, buf, ref pos, _sizes[7], len);
            Layer(_gps, buf, ref pos, _sizes[8], len, requested: false); // GPS time is not needed by TerraSurvey
        }

        public void Read(Span<byte> o, ref int context)
        {
            var c = _ctx[_cur];
            var last = c.Last;
            int lpr = (last.Ret == 1 ? 1 : 0) + (last.Ret >= last.Num ? 2 : 0) + (last.GpsChange ? 4 : 0);
            uint changed = _xy.DecodeSymbol(c.Changed[lpr]);
            if ((changed & (1 << 6)) != 0)
            {
                uint diff = _xy.DecodeSymbol(c.Scanner);
                int ch = (int)((_cur + diff + 1) % 4);
                if (_ctx[ch].Unused) _ctx[ch].Create(_xy, _z, _int, _sa, _ps, c.Last);
                _cur = ch;
                context = _cur;
                c = _ctx[_cur];
                last = c.Last;
                last.Channel = ch;
            }
            bool psChange = (changed & (1 << 5)) != 0, gpsChange = (changed & (1 << 4)) != 0, saChange = (changed & (1 << 3)) != 0;
            int lastN = last.Num, lastR = last.Ret;
            int n = (changed & (1 << 2)) != 0 ? (int)_xy.DecodeSymbol(c.NumRet[lastN] ??= new SymModel(16)) : lastN;
            last.Num = n;
            int r;
            switch (changed & 3)
            {
                case 0: r = lastR; break;
                case 1: r = (lastR + 1) % 16; break;
                case 2: r = (lastR + 15) % 16; break;
                default:
                    if (gpsChange) r = (int)_xy.DecodeSymbol(c.RetNum[lastR] ??= new SymModel(16));
                    else r = (lastR + (int)_xy.DecodeSymbol(c.RetGpsSame) + 2) % 16;
                    break;
            }
            last.Ret = r;
            int m = NumberReturnMap6[n, r], l = Level8(n, r);
            int cpr = (r == 1 ? 2 : 0) + (r >= n ? 1 : 0);
            int gc = gpsChange ? 1 : 0;

            int idx = (m << 1) | gc;
            int diffX = c.Dx.Decompress(c.Mx[idx].Get(), n == 1 ? 1u : 0u);
            last.X += diffX; c.Mx[idx].Add(diffX);
            uint kb = c.Dx.K;
            int diffY = c.Dy.Decompress(c.My[idx].Get(), (n == 1 ? 1u : 0u) + (kb < 20 ? ZeroBit0(kb) : 20u));
            last.Y += diffY; c.My[idx].Add(diffY);

            if (_hasZ)
            {
                kb = (c.Dx.K + c.Dy.K) / 2;
                last.Z = c.Iz.Decompress(c.LastZ[l], (n == 1 ? 1u : 0u) + (kb < 18 ? ZeroBit0(kb) : 18u));
                c.LastZ[l] = last.Z;
            }
            if (_hasCls)
            {
                int ccc = ((last.Cls & 0x1F) << 1) + (cpr == 3 ? 1 : 0);
                last.Cls = (byte)_cls.DecodeSymbol(c.Cls[ccc] ??= new SymModel(256));
            }
            if (_hasFlags)
            {
                int lf = (last.Edge ? 32 : 0) | (last.ScanDir ? 16 : 0) | last.ClassFlags;
                uint f = _flags.DecodeSymbol(c.Flags[lf] ??= new SymModel(64));
                last.Edge = (f & 32) != 0; last.ScanDir = (f & 16) != 0; last.ClassFlags = (int)(f & 15);
            }
            if (_hasInt)
            {
                int ii = (cpr << 1) | gc;
                last.Intensity = (ushort)c.Ii.Decompress(c.LastIntensity[ii], (uint)cpr);
                c.LastIntensity[ii] = last.Intensity;
            }
            if (_hasSa && saChange) last.ScanAngle = (short)c.Isa.Decompress(last.ScanAngle, (uint)gc);
            if (_hasUd) last.UserData = (byte)_ud.DecodeSymbol(c.Ud[last.UserData / 4] ??= new SymModel(256));
            if (_hasPs && psChange) last.Psid = (ushort)c.Ips.Decompress(last.Psid, 0);
            last.GpsChange = gpsChange;
            last.Write(o);
        }
    }

    private sealed class Rgb14V3 : IItemV3
    {
        private readonly ArithDecoder _d = new();
        private readonly RgbModels?[] _m = new RgbModels?[4];
        private readonly ushort[][] _last = [new ushort[3], new ushort[3], new ushort[3], new ushort[3]];
        private readonly ushort[] _cur = new ushort[3];
        private int _lastCtx; private uint _size; private bool _has;

        public void Init(ReadOnlySpan<byte> p, ref int context)
        {
            Array.Clear(_m);
            for (int i = 0; i < 3; i++) _last[context][i] = BinaryPrimitives.ReadUInt16LittleEndian(p[(2 * i)..]);
            _m[context] = new RgbModels();
            _lastCtx = context;
        }
        public void ReadLayerSizes(byte[] buf, ref int pos) => _size = U32(buf, ref pos);
        public void ReadLayers(byte[] buf, ref int pos, int len) => _has = Layer(_d, buf, ref pos, _size, len);

        public void Read(Span<byte> o, ref int context)
        {
            int li = _lastCtx;
            if (_lastCtx != context)
            {
                _lastCtx = context;
                if (_m[context] == null)
                {
                    Array.Copy(_last[li], _last[context], 3);
                    _m[context] = new RgbModels();
                    li = context;
                }
            }
            var last = _last[li];
            if (_has)
            {
                DecodeRgb(_d, _m[_lastCtx]!, last, _cur);
                Array.Copy(_cur, last, 3);
            }
            for (int i = 0; i < 3; i++) BinaryPrimitives.WriteUInt16LittleEndian(o[(2 * i)..], last[i]);
        }
    }

    private sealed class RgbNir14V3 : IItemV3
    {
        private readonly Rgb14V3 _rgb = new();
        private readonly ArithDecoder _d = new();
        private readonly (SymModel used, SymModel lo, SymModel hi)?[] _m = new (SymModel, SymModel, SymModel)?[4];
        private readonly ushort[] _last = new ushort[4];
        private int _lastCtx; private uint _size; private bool _has;

        public void Init(ReadOnlySpan<byte> p, ref int context)
        {
            _rgb.Init(p[..6], ref context);
            Array.Clear(_m);
            _last[context] = BinaryPrimitives.ReadUInt16LittleEndian(p[6..]);
            _m[context] = (new SymModel(4), new SymModel(256), new SymModel(256));
            _lastCtx = context;
        }
        public void ReadLayerSizes(byte[] buf, ref int pos) { _rgb.ReadLayerSizes(buf, ref pos); _size = U32(buf, ref pos); }
        public void ReadLayers(byte[] buf, ref int pos, int len) { _rgb.ReadLayers(buf, ref pos, len); _has = Layer(_d, buf, ref pos, _size, len); }

        public void Read(Span<byte> o, ref int context)
        {
            _rgb.Read(o[..6], ref context);
            int li = _lastCtx;
            if (_lastCtx != context)
            {
                _lastCtx = context;
                if (_m[context] == null)
                {
                    _last[context] = _last[li];
                    _m[context] = (new SymModel(4), new SymModel(256), new SymModel(256));
                    li = context;
                }
            }
            if (_has)
            {
                var (used, lo, hi) = _m[_lastCtx]!.Value;
                uint sym = _d.DecodeSymbol(used);
                int v = (sym & 1) != 0 ? Fold((int)_d.DecodeSymbol(lo) + (_last[li] & 0xFF)) : _last[li] & 0xFF;
                v |= (sym & 2) != 0 ? Fold((int)_d.DecodeSymbol(hi) + (_last[li] >> 8)) << 8 : _last[li] & 0xFF00;
                _last[li] = (ushort)v;
            }
            BinaryPrimitives.WriteUInt16LittleEndian(o[6..], _last[li]);
        }
    }

    private sealed class Bytes14V3 : IItemV3
    {
        private readonly int _n;
        private readonly ArithDecoder[] _d;
        private readonly SymModel[]?[] _m = new SymModel[]?[4];
        private readonly byte[][] _last;
        private readonly uint[] _sizes;
        private readonly bool[] _has;
        private int _lastCtx;

        public Bytes14V3(int n)
        {
            _n = n;
            _d = Enumerable.Range(0, n).Select(_ => new ArithDecoder()).ToArray();
            _last = [new byte[n], new byte[n], new byte[n], new byte[n]];
            _sizes = new uint[n]; _has = new bool[n];
        }

        private SymModel[] NewModels() => Enumerable.Range(0, _n).Select(_ => new SymModel(256)).ToArray();

        public void Init(ReadOnlySpan<byte> p, ref int context)
        {
            Array.Clear(_m);
            p.CopyTo(_last[context]);
            _m[context] = NewModels();
            _lastCtx = context;
        }
        public void ReadLayerSizes(byte[] buf, ref int pos) { for (int i = 0; i < _n; i++) _sizes[i] = U32(buf, ref pos); }
        public void ReadLayers(byte[] buf, ref int pos, int len) { for (int i = 0; i < _n; i++) _has[i] = Layer(_d[i], buf, ref pos, _sizes[i], len); }

        public void Read(Span<byte> o, ref int context)
        {
            int li = _lastCtx;
            if (_lastCtx != context)
            {
                _lastCtx = context;
                if (_m[context] == null)
                {
                    _m[context] = NewModels();
                    Array.Copy(_last[li], _last[context], _n);
                    li = context;
                }
            }
            var last = _last[li];
            var models = _m[context]!;
            for (int i = 0; i < _n; i++)
                if (_has[i]) last[i] = (byte)(last[i] + _d[i].DecodeSymbol(models[i]));
            last.CopyTo(o);
        }
    }
}

// ---------------------------------------------------------------- entropy coding primitives

internal sealed class StreamingMedian5
{
    private readonly int[] _v = new int[5];
    private bool _high = true;

    public int Get() => _v[2];

    public void Add(int v)
    {
        var a = _v;
        if (_high)
        {
            if (v < a[2])
            {
                a[4] = a[3]; a[3] = a[2];
                if (v < a[0]) { a[2] = a[1]; a[1] = a[0]; a[0] = v; }
                else if (v < a[1]) { a[2] = a[1]; a[1] = v; }
                else a[2] = v;
            }
            else
            {
                if (v < a[3]) { a[4] = a[3]; a[3] = v; }
                else a[4] = v;
                _high = false;
            }
        }
        else
        {
            if (a[2] < v)
            {
                a[0] = a[1]; a[1] = a[2];
                if (a[4] < v) { a[2] = a[3]; a[3] = a[4]; a[4] = v; }
                else if (a[3] < v) { a[2] = a[3]; a[3] = v; }
                else a[2] = v;
            }
            else
            {
                if (a[1] < v) { a[0] = a[1]; a[1] = v; }
                else a[0] = v;
                _high = true;
            }
        }
    }
}

internal sealed class SymModel
{
    private const int DmLengthShift = 15;
    private const uint DmMaxCount = 1u << DmLengthShift;
    public readonly uint Symbols;
    public readonly uint LastSymbol;
    public readonly uint[] Distribution;
    public readonly uint[] SymbolCount;
    public readonly uint[]? DecoderTable;
    public readonly int TableShift;
    private readonly uint _tableSize;
    private uint _totalCount, _updateCycle;
    public uint SymbolsUntilUpdate;

    public SymModel(uint symbols)
    {
        if (symbols < 2 || symbols > 2048) throw new ArgumentOutOfRangeException(nameof(symbols));
        Symbols = symbols;
        LastSymbol = symbols - 1;
        if (symbols > 16)
        {
            int tableBits = 3;
            while (symbols > (1u << (tableBits + 2))) tableBits++;
            _tableSize = 1u << tableBits;
            TableShift = DmLengthShift - tableBits;
            DecoderTable = new uint[_tableSize + 2];
        }
        Distribution = new uint[symbols];
        SymbolCount = new uint[symbols];
        _totalCount = 0;
        _updateCycle = symbols;
        Array.Fill(SymbolCount, 1u);
        Update();
        SymbolsUntilUpdate = _updateCycle = (symbols + 6) >> 1;
    }

    public void Update()
    {
        if ((_totalCount += _updateCycle) > DmMaxCount)
        {
            _totalCount = 0;
            for (int n = 0; n < Symbols; n++) _totalCount += SymbolCount[n] = (SymbolCount[n] + 1) >> 1;
        }
        uint sum = 0, s = 0;
        uint scale = 0x80000000u / _totalCount;
        if (DecoderTable == null)
        {
            for (int k = 0; k < Symbols; k++) { Distribution[k] = (scale * sum) >> (31 - DmLengthShift); sum += SymbolCount[k]; }
        }
        else
        {
            for (int k = 0; k < Symbols; k++)
            {
                Distribution[k] = (scale * sum) >> (31 - DmLengthShift);
                sum += SymbolCount[k];
                uint w = Distribution[k] >> TableShift;
                while (s < w) DecoderTable[++s] = (uint)(k - 1);
            }
            DecoderTable[0] = 0;
            while (s <= _tableSize) DecoderTable[++s] = Symbols - 1;
        }
        _updateCycle = (5 * _updateCycle) >> 2;
        uint maxCycle = (Symbols + 6) << 3;
        if (_updateCycle > maxCycle) _updateCycle = maxCycle;
        SymbolsUntilUpdate = _updateCycle;
    }
}

internal sealed class BitModel
{
    private const int BmLengthShift = 13;
    private const uint BmMaxCount = 1u << BmLengthShift;
    public uint Bit0Prob = 1u << (BmLengthShift - 1);
    public uint Bit0Count = 1, BitCount = 2, UpdateCycle = 4, BitsUntilUpdate = 4;

    public void Update()
    {
        if ((BitCount += UpdateCycle) > BmMaxCount)
        {
            BitCount = (BitCount + 1) >> 1;
            Bit0Count = (Bit0Count + 1) >> 1;
            if (Bit0Count == BitCount) ++BitCount;
        }
        uint scale = 0x80000000u / BitCount;
        Bit0Prob = (Bit0Count * scale) >> (31 - BmLengthShift);
        UpdateCycle = (5 * UpdateCycle) >> 2;
        if (UpdateCycle > 64) UpdateCycle = 64;
        BitsUntilUpdate = UpdateCycle;
    }
}

internal sealed class ArithDecoder
{
    private const uint MinLength = 0x01000000u;
    private const int BmLengthShift = 13, DmLengthShift = 15;
    private byte[] _buf = [];
    private int _pos, _end;
    private uint _value, _length;

    public void Init(byte[] buf, int start, int end)
    {
        _buf = buf; _pos = start; _end = end;
        _value = ((uint)B() << 24) | ((uint)B() << 16) | ((uint)B() << 8) | B();
        _length = uint.MaxValue;
    }

    private byte B() => _pos < _end ? _buf[_pos++] : (byte)0;

    private void Renorm()
    {
        do { _value = (_value << 8) | B(); } while ((_length <<= 8) < MinLength);
    }

    public uint DecodeBit(BitModel m)
    {
        uint x = m.Bit0Prob * (_length >> BmLengthShift);
        uint sym = _value >= x ? 1u : 0u;
        if (sym == 0) { _length = x; ++m.Bit0Count; }
        else { _value -= x; _length -= x; }
        if (_length < MinLength) Renorm();
        if (--m.BitsUntilUpdate == 0) m.Update();
        return sym;
    }

    public uint DecodeSymbol(SymModel m)
    {
        uint n, sym, x, y = _length;
        if (m.DecoderTable != null)
        {
            _length >>= DmLengthShift;
            uint dv = _value / _length;
            uint t = dv >> m.TableShift;
            sym = m.DecoderTable[t];
            n = m.DecoderTable[t + 1] + 1;
            while (n > sym + 1)
            {
                uint k = (sym + n) >> 1;
                if (m.Distribution[k] > dv) n = k; else sym = k;
            }
            x = m.Distribution[sym] * _length;
            if (sym != m.LastSymbol) y = m.Distribution[sym + 1] * _length;
        }
        else
        {
            x = sym = 0;
            _length >>= DmLengthShift;
            n = m.Symbols;
            uint k = n >> 1;
            do
            {
                uint z = _length * m.Distribution[k];
                if (z > _value) { n = k; y = z; }
                else { sym = k; x = z; }
            } while ((k = (sym + n) >> 1) != sym);
        }
        _value -= x;
        _length = y - x;
        if (_length < MinLength) Renorm();
        ++m.SymbolCount[sym];
        if (--m.SymbolsUntilUpdate == 0) m.Update();
        return sym;
    }

    public uint ReadBits(int bits)
    {
        if (bits > 19)
        {
            uint tmp = ReadShort();
            bits -= 16;
            uint tmp1 = ReadBits(bits) << 16;
            return tmp1 | tmp;
        }
        uint sym = _value / (_length >>= bits);
        _value -= _length * sym;
        if (_length < MinLength) Renorm();
        return sym;
    }

    public uint ReadShort()
    {
        uint sym = _value / (_length >>= 16);
        _value -= _length * sym;
        if (_length < MinLength) Renorm();
        return sym & 0xFFFF;
    }

    public uint ReadInt()
    {
        uint lo = ReadShort();
        uint hi = ReadShort();
        return (hi << 16) | lo;
    }
}

internal sealed class IntDecompressor
{
    private readonly ArithDecoder _d;
    private readonly int _corrBits, _bitsHigh = 8;
    private readonly uint _corrRange;
    private readonly int _corrMin;
    private readonly SymModel[] _mBits;
    private readonly BitModel _mCorr0 = new();
    private readonly SymModel?[] _mCorr;
    public uint K;

    public IntDecompressor(ArithDecoder d, int bits, int contexts)
    {
        _d = d;
        if (bits > 0 && bits < 32)
        {
            _corrBits = bits; _corrRange = 1u << bits; _corrMin = -(int)(_corrRange / 2);
        }
        else
        {
            _corrBits = 32; _corrRange = 0; _corrMin = int.MinValue;
        }
        _mBits = new SymModel[contexts];
        for (int i = 0; i < contexts; i++) _mBits[i] = new SymModel((uint)_corrBits + 1);
        _mCorr = new SymModel?[_corrBits + 1];
        for (int i = 1; i <= _corrBits; i++) _mCorr[i] = new SymModel(i <= _bitsHigh ? 1u << i : 1u << _bitsHigh);
    }

    public int Decompress(int pred, uint context)
    {
        int real = unchecked(pred + ReadCorrector(_mBits[context]));
        if (_corrRange != 0)
        {
            if (real < 0) real += (int)_corrRange;
            else if ((uint)real >= _corrRange) real -= (int)_corrRange;
        }
        return real;
    }

    private int ReadCorrector(SymModel mBits)
    {
        K = _d.DecodeSymbol(mBits);
        if (K == 0) return (int)_d.DecodeBit(_mCorr0);
        if (K >= 32) return _corrMin;
        int k = (int)K;
        int c;
        if (k <= _bitsHigh) c = (int)_d.DecodeSymbol(_mCorr[k]!);
        else
        {
            int k1 = k - _bitsHigh;
            c = (int)_d.DecodeSymbol(_mCorr[k]!);
            int c1 = (int)_d.ReadBits(k1);
            c = (c << k1) | c1;
        }
        unchecked
        {
            if (c >= (1 << (k - 1))) c += 1;
            else c -= (1 << k) - 1;
        }
        return c;
    }
}
