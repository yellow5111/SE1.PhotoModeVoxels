using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using VRageMath;

namespace SE1.PhotoModeVoxels
{
    // Adds up the graphics memory of voxel cells the way the renderer allocates it: three buffers per mesh,
    // and grass buffers in powers of two.
    internal static class Memory
    {
        // Grass density 5 of the material "Grass" times the largest density in the game's options, 10.
        // Two grass materials on every triangle, and the camera has looked in every direction.
        private const double Density = 50;
        private const int Materials = 2;
        private const float Setting = 5000, HighReach = 1536;

        private sealed class Grass
        {
            internal string Name;
            internal int PlantsPerTriangle;
            internal long Budget = long.MaxValue;
            internal float Distance = Setting;
            internal float Reached;
            internal long Used, Peak, Refused;
            internal int Cells;
            private readonly Dictionary<int, int> _pool = new Dictionary<int, int>();

            internal void Count(List<(int Lod, double Distance, Vector3 Extents, List<float> Areas)> cells)
            {
                var active = new Dictionary<int, int>();
                float reach = Distance;
                Used = Cells = 0;
                long refused = 0;
                foreach (var cell in cells.Where(c => c.Distance <= Distance))
                {
                    // MyFoliageComponent.FillStreams
                    double size = Math.Max(Math.Max(cell.Extents.X, cell.Extents.Y), cell.Extents.Z) * 1.5, density = Density / (1 << cell.Lod);
                    int points = Math.Min(4194304, (int)(size * size * 1.3 * density));
                    int game = MathHelper.GetNearestBiggerPowerOfTwo(points);
                    if (PlantsPerTriangle > 0)
                        points = Math.Min(points, cell.Areas.Count * PlantsPerTriangle);
                    points = MathHelper.GetNearestBiggerPowerOfTwo(points);
                    long bytes = points * 16L * Materials;
                    if (Used + bytes > Budget)
                    {
                        refused += bytes;
                        continue;
                    }
                    Cells++;
                    active[points] = active.GetValueOrDefault(points) + Materials;
                    Used += bytes;
                    // FoliageStreaming.hlsl
                    double plants = cell.Areas.Sum(area => Math.Min(area * (1 << 2 * cell.Lod) * density, 24));
                    if (Math.Min(plants, game) > points)
                        s_truncated++;
                }
                foreach (var (points, count) in active)
                    _pool[points] = Math.Max(_pool.GetValueOrDefault(points), count);
                long pooled = _pool.Sum(p => p.Key * 16L * p.Value);
                Peak = Math.Max(Peak, Math.Min(pooled, Budget));
                Reached = reach;
                Refused = refused;
                if (Budget < long.MaxValue)
                    Distance = LodMath.GrassDistance(Distance, Setting, Used + refused, Budget);
            }

            public override string ToString() => $"    grass, {Name,-22}{Used >> 20,7} MB, peak {Peak >> 20,6} MB, {Cells,5} cells within {Reached:F0} m, {Refused >> 20} MB waiting";
        }

        private static readonly Queue<(long Time, long Bytes)> Fading = new Queue<(long, long)>();
        private static long s_mesh, s_meshPeak;
        private static int s_truncated;
        private static Grass[] s_grass;

        // No cell loses plants because the plugin's buffer is smaller than the game's.
        internal static bool Ok => s_truncated == 0;

        internal static void Start(bool plugin, int plantsPerTriangle)
        {
            Fading.Clear();
            s_mesh = s_meshPeak = s_truncated = 0;
            s_grass = !plugin
                ? new[] { new Grass { Name = "game" } }
                : new[]
                {
                    new Grass { Name = "no budget", PlantsPerTriangle = plantsPerTriangle },
                    new Grass { Name = "18.6 GB for the game", PlantsPerTriangle = plantsPerTriangle, Budget = 18600L * 1048576 / 10, Distance = HighReach },
                    new Grass { Name = "7 GB for the game", PlantsPerTriangle = plantsPerTriangle, Budget = 7000L * 1048576 / 10, Distance = HighReach },
                };
        }

        internal static void Add(long bytes) => s_meshPeak = Math.Max(s_meshPeak, s_mesh += bytes);

        // Old cells keep their buffers for the one second in which they fade out.
        internal static void FreeLater(long bytes) => Fading.Enqueue((Stopwatch.GetTimestamp() + Stopwatch.Frequency, bytes));

        internal static void FreeFaded()
        {
            while (Fading.Count > 0 && Fading.Peek().Time < Stopwatch.GetTimestamp())
                s_mesh -= Fading.Dequeue().Bytes;
        }

        internal static void CountGrass(IEnumerable<(int Lod, double Distance, Vector3 Extents, List<float> Areas)> cells)
        {
            var near = cells.Where(c => c.Areas.Count > 0 && c.Distance <= Setting).ToList();
            foreach (Grass grass in s_grass)
                grass.Count(near);
        }

        internal static void Report(bool grass)
        {
            Console.WriteLine($"    terrain {s_mesh >> 20} MB, peak {s_meshPeak >> 20} MB");
            if (grass)
                foreach (Grass g in s_grass)
                    Console.WriteLine(g);
        }
    }
}
