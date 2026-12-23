using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using Sandbox.Engine.Voxels;
using VRage.Voxels;
using VRage.Voxels.DualContouring;
using VRageMath;

namespace SE1.PhotoModeVoxels
{
    // Meshes the game's own asteroid files with the game's own mesher.
    internal static class AsteroidTest
    {
        private const int CellSize = 32, Lods = 6, LastUsedLod = 4;

        private sealed class Mesh
        {
            internal readonly List<Vector3> Vertices = new List<Vector3>();
            internal readonly List<Vector3> Normals = new List<Vector3>();
            internal readonly List<Vector3I> Triangles = new List<Vector3I>();
            internal readonly Dictionary<Vector3I, int> Cells = new Dictionary<Vector3I, int>();
        }

        private static bool SkipMaterials(Stream stream, ref object __result)
        {
            int count = new BinaryReader(stream).ReadInt32();
            var reader = new BinaryReader(stream);
            for (int i = 0; i < count; i++)
            {
                reader.Read7BitEncodedInt();
                reader.ReadString();
            }
            __result = null;
            return false;
        }

        internal static readonly string[] Names = { "Asteroid512-001", "Asteroid512-004", "Asteroid512-009", "Asteroid256-010" };

        // Material names need the game's definitions, and the shape does not depend on them.
        internal static void SkipMaterialNames()
        {
            new Harmony("LodTest").Patch(AccessTools.Method(typeof(MyOctreeStorage), "ReadMaterialTable"), prefix: new HarmonyMethod(typeof(AsteroidTest), nameof(SkipMaterials)));
        }

        internal static bool Run(string folder)
        {
            SkipMaterialNames();
            string[] names = Names;
            const int fourK = 2160;
            double lod1 = 2 * RangeTest.PixelsPerRadian(70, fourK);
            var asteroids = new List<(Vector3I Size, Mesh[] Meshes)>();
            double worst = 0;

            Console.WriteLine("\nAsteroid meshes. Error is the distance to the LOD 0 surface, in pixels, at the nearest distance where the plugin uses the LOD.");
            Console.WriteLine("asteroid          lod   triangles  cells   mean px   p99 px   max px");
            foreach (string name in names)
            {
                var storage = MyStorageBase.Load(File.ReadAllBytes(Path.Combine(folder, name + ".vx2")), out _);
                var meshes = Enumerable.Range(0, Lods).Select(lod => Build(storage, lod)).ToArray();
                asteroids.Add((storage.Size, meshes));
                for (int lod = 0; lod < Lods; lod++)
                {
                    double pixels = lod == 0 ? 0 : lod1 / 2 / (lod1 * (1 << (lod - 1)));
                    double[] errors = lod == 0 ? new double[] { 0 } : Distances(meshes[lod], meshes[0]).Concat(Distances(meshes[0], meshes[lod])).OrderBy(e => e).ToArray();
                    double p99 = errors[errors.Length * 99 / 100] * pixels;
                    if (lod <= LastUsedLod)
                        worst = Math.Max(worst, p99);
                    Console.WriteLine($"{name,-16} {lod,4} {meshes[lod].Triangles.Count,11} {meshes[lod].Cells.Count,6} {errors.Average() * pixels,9:F3} {p99,8:F3} {errors[^1] * pixels,8:F3}");
                }
            }

            bool ok = worst < 1;
            Console.WriteLine("\nMean brightness change (0 to 255) when a LOD replaces LOD 0, next to LOD 0 itself after the camera moves half a pixel");
            Console.WriteLine("asteroid          lod   1 sample per pixel: LOD   half pixel   64 samples per pixel: LOD   half pixel");
            for (int i = 0; i < names.Length; i++)
                for (int lod = 1; lod <= LastUsedLod; lod++)
                {
                    Vector3D center = (Vector3D)asteroids[i].Size / 2;
                    double distance = lod1 * (1 << (lod - 1)) + asteroids[i].Size.X / 2;
                    var line = $"{names[i],-16} {lod,4}";
                    foreach (int samples in new[] { 1, 8 })
                    {
                        List<float> changed = new List<float>(), moved = new List<float>();
                        foreach (Vector3D direction in new[] { Vector3D.Right, Vector3D.Left, Vector3D.Up, Vector3D.Down, Vector3D.Forward, Vector3D.Backward })
                        {
                            float[] Image(Mesh mesh, double shift = 0) => ImageTest.Draw(mesh.Vertices, mesh.Normals, mesh.Triangles, center, direction, distance, lod1 / 2, 320 >> (lod - 1), samples, shift);
                            float[] full = Image(asteroids[i].Meshes[0]);
                            changed.AddRange(Changes(full, Image(asteroids[i].Meshes[lod])));
                            moved.AddRange(Changes(full, Image(asteroids[i].Meshes[0], 0.5)));
                        }
                        ok &= changed.Average() < moved.Average();
                        line += $"{changed.Average(),25:F1}{moved.Average(),13:F1}";
                    }
                    Console.WriteLine(line);
                }

            var random = new Random(1);
            var field = Enumerable.Range(0, 40).Select(i => (Index: i % asteroids.Count, Offset: Direction(random) * 15000 * Math.Cbrt(random.NextDouble()))).ToArray();
            int[] photo = Ranges(RangeTest.Vanilla, 9), high = Ranges(96, 3), plugin = null;
            foreach (var (label, pixels) in new[] { ("4K, 70 degrees", lod1 / 2), ("2743x1543, 105 degrees", RangeTest.PixelsPerRadian(105.10773, 1543)) })
            {
                plugin = (int[])photo.Clone();
                LodMath.SetRanges(plugin, LodMath.Lod1Distance(RangeTest.Vanilla, pixels, RangeTest.Vanilla), photo);
                Console.WriteLine($"\nLoaded cells / triangles, {label}, full detail to {plugin[0]} m");
                Console.WriteLine($"{"",-40}{"Photo Mode",19}{"with plugin",22}{"High",22}");
                ok &= Compare("one asteroid, camera 100 m from it", new[] { (0, new Vector3D(asteroids[0].Size.X / 2 + 100, 0, 0)) });
                ok &= Compare("same asteroid from 5 km", new[] { (0, new Vector3D(5000, 0, 0)) });
                ok &= Compare("40 asteroids within 15 km", field);
            }
            return ok;

            bool Compare(string view, (int Index, Vector3D Offset)[] scene)
            {
                var results = new[] { photo, plugin, high }.Select(ranges => scene.Select(a => Count(asteroids[a.Index], a.Offset, ranges))
                    .Aggregate((Cells: 0, Triangles: 0L), (x, y) => (x.Cells + y.Cells, x.Triangles + y.Triangles))).ToArray();
                Console.WriteLine($"{view,-40}" + string.Concat(results.Select(r => $"{r.Cells,8} /{r.Triangles,11}  ")));
                return results[1].Triangles <= results[0].Triangles;
            }
        }

        private static IEnumerable<float> Changes(float[] before, float[] after)
        {
            return before.Zip(after, (x, y) => x + y > 0 ? Math.Abs(x - y) : -1).Where(d => d >= 0);
        }

        internal static Vector3D Direction(Random random)
        {
            double z = random.NextDouble() * 2 - 1, angle = random.NextDouble() * Math.PI * 2, r = Math.Sqrt(1 - z * z);
            return new Vector3D(r * Math.Cos(angle), r * Math.Sin(angle), z);
        }

        internal static int[] Ranges(int first, int factor)
        {
            var ranges = new int[16];
            for (int i = 0; i < 16; i++)
                ranges[i] = (int)Math.Min(first * Math.Pow(factor, i), int.MaxValue);
            return ranges;
        }

        // The ring rule of the game's MyVoxelClipmapRing.Update.
        internal static BoundingBoxI Ring(Vector3D camera, int range, int lod, int sizeInCells)
        {
            long unit = (long)CellSize << lod;
            var box = new BoundingBoxI(
                new Vector3I(Clamp(camera.X - range), Clamp(camera.Y - range), Clamp(camera.Z - range)),
                new Vector3I(Clamp(camera.X + range), Clamp(camera.Y + range), Clamp(camera.Z + range)));
            box.Min = box.Min >> 1 << 1;
            box.Max = box.Max + 1 >> 1 << 1;
            return box;

            int Clamp(double value) => (int)Math.Clamp((long)Math.Floor(value / unit), 0, sizeInCells + 1 >> 1 << 1);
        }

        private static (int Cells, long Triangles) Count((Vector3I Size, Mesh[] Meshes) asteroid, Vector3D offset, int[] ranges)
        {
            Vector3D camera = (Vector3D)asteroid.Size / 2 + offset;
            int cells = 0, size = (asteroid.Size.X + CellSize - 1) / CellSize;
            long triangles = 0;
            BoundingBoxI inner = default;
            for (int lod = 0; lod < Lods; lod++)
            {
                BoundingBoxI ring = Ring(camera, lod == Lods - 1 ? 1 << 30 : ranges[lod], lod, size);
                foreach (var cell in asteroid.Meshes[lod].Cells)
                {
                    if (!Inside(cell.Key, ring) || lod > 0 && Inside(cell.Key, inner))
                        continue;
                    cells++;
                    triangles += cell.Value;
                }
                inner = new BoundingBoxI(ring.Min >> 1, ring.Max >> 1);
                size = size + 1 >> 1;
            }
            return (cells, triangles);
        }

        internal static bool Inside(Vector3I cell, BoundingBoxI box)
        {
            return cell.X >= box.Min.X && cell.Y >= box.Min.Y && cell.Z >= box.Min.Z && cell.X < box.Max.X && cell.Y < box.Max.Y && cell.Z < box.Max.Z;
        }

        private static unsafe Mesh Build(MyStorageBase storage, int lod)
        {
            var result = new Mesh();
            Vector3I count = (storage.Size + (CellSize << lod) - 1) / (CellSize << lod);
            foreach (Vector3I cell in Vector3I.EnumerateRange(Vector3I.Zero, count))
            {
                Vector3I start = cell * CellSize;
                using var mesh = MyDualContouringMesher.Static.Calculate(storage, lod, start, start + CellSize + 1, MyStorageDataTypeFlags.Content).Mesh;
                if (mesh == null || mesh.TriangleCount == 0)
                    continue;
                int first = result.Vertices.Count;
                for (int i = 0; i < mesh.VertexCount; i++)
                {
                    result.Vertices.Add((mesh.Vertices[i].Position + start) * (1 << lod));
                    result.Normals.Add(mesh.Vertices[i].Normal);
                }
                for (int i = 0; i < mesh.TriangleCount; i++)
                {
                    var t = mesh.Triangles[i];
                    result.Triangles.Add(new Vector3I(first + t.V0, first + t.V1, first + t.V2));
                }
                result.Cells[cell] = mesh.TriangleCount;
            }
            return result;
        }

        private static IEnumerable<double> Distances(Mesh from, Mesh to)
        {
            const float bucket = 8;
            var grid = new Dictionary<Vector3I, List<int>>();
            for (int i = 0; i < to.Triangles.Count; i++)
            {
                Vector3I t = to.Triangles[i];
                Vector3 a = to.Vertices[t.X], b = to.Vertices[t.Y], c = to.Vertices[t.Z];
                Vector3I min = Vector3I.Floor(Vector3.Min(a, Vector3.Min(b, c)) / bucket), max = Vector3I.Floor(Vector3.Max(a, Vector3.Max(b, c)) / bucket);
                foreach (Vector3I key in Vector3I.EnumerateRange(min, max + 1))
                {
                    if (!grid.TryGetValue(key, out var list))
                        grid[key] = list = new List<int>();
                    list.Add(i);
                }
            }

            for (int i = 0; i < from.Vertices.Count; i += Math.Max(1, from.Vertices.Count / 20000))
            {
                Vector3 p = from.Vertices[i];
                Vector3I center = Vector3I.Floor(p / bucket);
                float best = float.MaxValue;
                // A hit closer than the searched shell cannot be beaten by a farther bucket.
                for (int shell = 0; shell < 16 && best > (shell - 1) * bucket * (shell - 1) * bucket; shell++)
                    foreach (Vector3I d in Vector3I.EnumerateRange(new Vector3I(-shell), new Vector3I(shell + 1)))
                        if (d.AbsMax() == shell && grid.TryGetValue(center + d, out var list))
                            foreach (int t in list)
                                best = Math.Min(best, DistanceSquared(p, to.Vertices[to.Triangles[t].X], to.Vertices[to.Triangles[t].Y], to.Vertices[to.Triangles[t].Z]));
                yield return best == float.MaxValue ? 16 * bucket : Math.Sqrt(best);
            }
        }

        private static float DistanceSquared(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
        {
            Vector3 normal = Vector3.Cross(b - a, c - a);
            float area = normal.LengthSquared();
            if (area > 0)
            {
                float u = Vector3.Dot(Vector3.Cross(c - b, p - b), normal), v = Vector3.Dot(Vector3.Cross(a - c, p - c), normal), w = Vector3.Dot(Vector3.Cross(b - a, p - a), normal);
                if (u >= 0 && v >= 0 && w >= 0)
                {
                    float plane = Vector3.Dot(p - a, normal);
                    return plane * plane / area;
                }
            }
            return Math.Min(Edge(a, b), Math.Min(Edge(b, c), Edge(c, a)));

            float Edge(Vector3 s, Vector3 e)
            {
                Vector3 d = e - s;
                float length = d.LengthSquared();
                float t = length > 0 ? MathHelper.Clamp(Vector3.Dot(p - s, d) / length, 0, 1) : 0;
                return (p - s - d * t).LengthSquared();
            }
        }
    }
}
