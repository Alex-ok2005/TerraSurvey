using TerraSurvey.Core.Geometry;
using TerraSurvey.Core.PointClouds;
using TerraSurvey.Core.Surfaces;

namespace TerraSurvey.Core.Project;

/// <summary>
/// Synthetic survey site for demonstrations: terrain with a road, building, trees, a stockpile and noise (epoch 1),
/// and the same site after earthworks (epoch 2): stockpile reduced, a pit excavated and a new mound.
/// </summary>
public static class DemoData
{
    public static readonly Vec3 WorldOrigin = new(412300, 6123400, 150);
    public const double SizeX = 240, SizeY = 200;

    public static double Ground(double x, double y) =>
        2.0 + 0.02 * x + 0.015 * y + 1.5 * Math.Sin(x / 35.0) * Math.Cos(y / 40.0)
        + 0.8 * Math.Exp(-((x - 60) * (x - 60) + (y - 150) * (y - 150)) / 800.0);

    public static double StockpileHeight(double x, double y, int epoch)
    {
        double cx = epoch == 1 ? 170 : 172, cy = epoch == 1 ? 60 : 58, r0 = epoch == 1 ? 22 : 18, h = epoch == 1 ? 7 : 4;
        double r = Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy));
        if (r >= r0) return 0;
        return Math.Min(h, h * 1.35 * (1 - r / r0));
    }

    /// <summary>Pit: 30×20 m bottom at −3 m with 1:1 side slopes (epoch 2 only).</summary>
    public static double PitDepth(double x, double y)
    {
        double dx = Math.Max(0, Math.Abs(x - 120) - 15), dy = Math.Max(0, Math.Abs(y - 140) - 10);
        double d = Math.Sqrt(dx * dx + dy * dy);
        return Math.Max(0, 3 - d);
    }

    public static double MoundHeight(double x, double y)
    {
        double r = Math.Sqrt((x - 205) * (x - 205) + (y - 160) * (y - 160));
        return r >= 12 ? 0 : 3 * (1 - (r / 12) * (r / 12));
    }

    public static double TerrainEpoch(double x, double y, int epoch)
    {
        double z = Ground(x, y) + StockpileHeight(x, y, epoch);
        if (epoch == 2) z += MoundHeight(x, y) - PitDepth(x, y);
        return z;
    }

    private static bool InBuilding(double x, double y) => x >= 58 && x <= 82 && y >= 52 && y <= 68;

    public static PointCloud Generate(CoordinateFrame frame, int epoch, double spacing = 0.33, int seed = 7)
    {
        frame.Set(WorldOrigin);
        var rnd = new Random(seed + epoch);
        var b = new PointCloudBuilder(frame, 700_000) { HasColor = true, HasIntensity = true, HasClassification = true };
        var o = WorldOrigin;
        void Add(double x, double y, double z, (int r, int g, int b) c, int intensity, byte cls, byte ret = 1)
        {
            int j = rnd.Next(-12, 13);
            b.Add(x + o.X, y + o.Y, z + o.Z, Clamp(c.r + j), Clamp(c.g + j), Clamp(c.b + j),
                (ushort)Math.Clamp(intensity + rnd.Next(-120, 121), 0, 65535), cls, ret);
        }
        static byte Clamp(int v) => (byte)Math.Clamp(v, 0, 255);

        // trees (fixed positions, independent of epoch)
        var trng = new Random(1234);
        var trees = new List<(double x, double y, double r, double h)>();
        while (trees.Count < 28)
        {
            double tx = 10 + trng.NextDouble() * 220, ty = 95 + trng.NextDouble() * 100;
            if (Math.Abs(tx - 120) < 25 && Math.Abs(ty - 140) < 20) continue; // keep pit area clear
            if (Math.Sqrt((tx - 205) * (tx - 205) + (ty - 160) * (ty - 160)) < 16) continue;
            trees.Add((tx, ty, 2.2 + trng.NextDouble() * 1.8, 5 + trng.NextDouble() * 4));
        }

        // terrain
        double noiseZ = 0.015;
        for (double y = 0; y < SizeY; y += spacing)
            for (double x = 0; x < SizeX; x += spacing)
            {
                double px = x + (rnd.NextDouble() - 0.5) * spacing * 0.8, py = y + (rnd.NextDouble() - 0.5) * spacing * 0.8;
                if (InBuilding(px, py)) continue;
                double z = TerrainEpoch(px, py, epoch) + (rnd.NextDouble() - 0.5) * 2 * noiseZ;
                bool road = py > 14 && py < 24;
                bool soil = StockpileHeight(px, py, epoch) > 0.05 || (epoch == 2 && (PitDepth(px, py) > 0.02 || MoundHeight(px, py) > 0.02));
                (int, int, int) col;
                int it;
                if (road) { col = (95, 95, 98); it = 450; }
                else if (soil) { col = (176, 140, 92); it = 1700; }
                else
                {
                    double v = Math.Sin(px * 0.13) * Math.Cos(py * 0.11);
                    col = ((int)(88 + 20 * v), (int)(128 + 18 * v), (int)(62 + 8 * v)); it = 1100;
                }
                // ground under trees gets fewer points (canopy occlusion)
                bool underTree = trees.Any(t => (px - t.x) * (px - t.x) + (py - t.y) * (py - t.y) < t.r * t.r);
                if (underTree && rnd.NextDouble() < 0.6) continue;
                Add(px, py, z, col, it, 2, (byte)(underTree ? 2 : 1));
            }

        // building: roof + walls
        double baseZ = Ground(70, 60);
        double roof = baseZ + 8;
        for (double y = 52; y <= 68; y += spacing)
            for (double x = 58; x <= 82; x += spacing)
                Add(x + (rnd.NextDouble() - 0.5) * 0.1, y + (rnd.NextDouble() - 0.5) * 0.1, roof + 0.4 * (1 - Math.Abs(y - 60) / 8) + (rnd.NextDouble() - 0.5) * 0.02, (150, 62, 50), 2100, 6);
        for (double z = baseZ; z < roof; z += spacing * 1.5)
        {
            for (double x = 58; x <= 82; x += spacing * 1.5) { Add(x, 52, z, (190, 185, 175), 1800, 6); Add(x, 68, z, (190, 185, 175), 1800, 6); }
            for (double y = 52; y <= 68; y += spacing * 1.5) { Add(58, y, z, (190, 185, 175), 1800, 6); Add(82, y, z, (190, 185, 175), 1800, 6); }
        }

        // tree crowns and trunks
        foreach (var t in trees)
        {
            double gz = TerrainEpoch(t.x, t.y, epoch);
            int n = (int)(t.r * t.r * 70);
            for (int i = 0; i < n; i++)
            {
                double u = rnd.NextDouble() * 2 - 1, th = rnd.NextDouble() * Math.PI * 2, rr = t.r * Math.Pow(rnd.NextDouble(), 0.25);
                double s = Math.Sqrt(1 - u * u);
                double x = t.x + rr * s * Math.Cos(th), y = t.y + rr * s * Math.Sin(th), z = gz + t.h + rr * u * 0.8;
                Add(x, y, z, (46 + rnd.Next(25), 98 + rnd.Next(40), 38), 700, 5, 1);
            }
            for (double z = 0; z < t.h - t.r * 0.6; z += 0.25)
                Add(t.x + (rnd.NextDouble() - 0.5) * 0.3, t.y + (rnd.NextDouble() - 0.5) * 0.3, gz + z, (92, 70, 50), 900, 5, 2);
        }

        // noise: birds / multipath (high and low outliers)
        int noise = (int)(b.Count * 0.002);
        for (int i = 0; i < noise; i++)
        {
            double x = rnd.NextDouble() * SizeX, y = rnd.NextDouble() * SizeY;
            double z = TerrainEpoch(x, y, epoch) + (rnd.NextDouble() < 0.7 ? 15 + rnd.NextDouble() * 30 : -(2 + rnd.NextDouble() * 6));
            Add(x, y, z, (255, 40, 200), 200, 7);
        }
        return b.Build();
    }

    /// <summary>Useful polygons in local coordinates.</summary>
    public static List<Polyline3D> Polygons(int epoch = 1)
    {
        Polyline3D Rect(string name, double x0, double y0, double x1, double y1) => new()
        {
            Name = name, Closed = true,
            Points = [new(x0, y0, Ground(x0, y0)), new(x1, y0, Ground(x1, y0)), new(x1, y1, Ground(x1, y1)), new(x0, y1, Ground(x0, y1))]
        };
        var circle = new Polyline3D { Name = "Граница склада", Closed = true };
        for (int i = 0; i < 36; i++)
        {
            double a = i * Math.PI * 2 / 36, x = 170 + 27 * Math.Cos(a), y = 60 + 27 * Math.Sin(a);
            circle.Points.Add(new Vec3(x, y, Ground(x, y)));
        }
        return
        [
            circle,
            Rect("Контур здания", 56.5, 50.5, 83.5, 69.5),
            Rect("Участок работ", 5, 30, 235, 195)
        ];
    }
}
