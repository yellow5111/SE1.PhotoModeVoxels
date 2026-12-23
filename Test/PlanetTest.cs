using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Sandbox.Engine.Voxels.Planet;
using VRageMath;

namespace SE1.PhotoModeVoxels
{
    // Counts the clipmap cells of a 120 km EarthLike planet from its real height maps.
    internal static class PlanetTest
    {
        private const double Radius = 60000, MinRadius = Radius * 0.99, MaxRadius = Radius * 1.12;
        internal const int StorageSize = 262144, Lods = 14;

        private static ushort[][] s_faces;
        private static int s_resolution;

        internal static ushort[][] Faces => s_faces;

        internal static void Load(string folder)
        {
            s_faces = Enumerable.Range(0, 6).Select(face => ReadPng(Path.Combine(folder, MyCubemapHelpers.GetNameForFace(face) + ".png"))).ToArray();
        }

        internal static bool Run(string folder)
        {
            Load(folder);

            Console.WriteLine($"\nEarthLike planet, 120 km. In view: 4K at 70 degrees, looking along the ground. Hidden cells are checked in every direction.");
            Console.WriteLine($"{"camera",-34}{"above valley",13}{"High",8}{"Photo Mode",12}{"plugin",8}{"hidden, all round",19}{"visible but hidden",20}");

            var spots = new List<(string Name, Vector3D Up)>
            {
                ("plain", Vector3D.Normalize(new Vector3D(0.3, 0.8, 0.5))),
                ("north pole", new Vector3D(0.001, 1, 0.001)), ("south pole", new Vector3D(0.001, -1, 0.001)),
                ("equator", new Vector3D(1, 0.001, 0.001)), ("map corner", Vector3D.Normalize(new Vector3D(1, 1, 1.001))),
            };
            var random = new Random(3);
            var candidates = Enumerable.Range(0, 20000).Select(_ => AsteroidTest.Direction(random)).ToList();
            spots.Add(("lowest valley", candidates.MinBy(Height)));
            spots.Add(("highest mountain", candidates.MaxBy(Height)));
            spots.Add(("deepest canyon", candidates.MinBy(c => Height(c) - Around(c, 1500).Average(Height))));
            spots.Add(("foot of the steepest mountain", candidates.MaxBy(c => Around(c, 6000).Max(Height) - Height(c))));

            bool ok = true;
            foreach (var spot in spots)
                ok &= View(spot.Name, spot.Up, 2);
            foreach (double altitude in new[] { 3000.0, 10000, 40000, 200000 })
                ok &= View($"plain, {altitude / 1000} km up", spots[0].Up, altitude);
            ok &= View("canyon, 500 m up", spots[7].Up, 500);
            ok &= View("north pole, 40 km up", spots[1].Up, 40000);

            Console.WriteLine("Control with a ball 3 km above the lowest valley, which must be caught:");
            ok &= !View("plain, 40 km up", spots[0].Up, 40000, MinRadius + 3000);
            return ok;

            static bool View(string name, Vector3D up, double altitude, double ball = MinRadius * 0.997)
            {
                up.Normalize();
                Vector3D camera = up * (Height(up) + altitude), forward = Vector3D.CalculatePerpendicularVector(up);
                if (altitude > 5000)
                    forward -= up;
                var frustum = new BoundingFrustumD(MatrixD.CreateLookAt(camera, camera + forward, up) * MatrixD.CreatePerspectiveFieldOfView(MathHelper.ToRadians(70), 16.0 / 9, 0.05, 1e6));
                var horizon = new Horizon(camera, Vector3D.Zero, ball);
                bool InView(BoundingBoxD c) => frustum.Contains(c) != ContainmentType.Disjoint;

                int high = Cells(camera, AsteroidTest.Ranges(96, 2)).Count(InView);
                var photo = Cells(camera, AsteroidTest.Ranges(96, 3)).ToList();
                var hidden = photo.Where(c => horizon.Hides(c)).ToList();
                int wrong = hidden.AsParallel().WithDegreeOfParallelism(4).Count(c => Points(c).Any(p => CanSee(camera, p)));
                int inView = photo.Count(InView);
                Console.WriteLine($"{name,-34}{camera.Length() - MinRadius,11:F0} m{high,8}{inView,12}{inView - hidden.Count(InView),8}{hidden.Count,10} of {photo.Count,5}{wrong,20}");
                return wrong == 0 && hidden.Count > 0;
            }
        }

        // The game's PNG reader does not work on .NET 10. Height maps are 16-bit grayscale without interlacing.
        private static ushort[] ReadPng(string path)
        {
            byte[] file = File.ReadAllBytes(path);
            var packed = new MemoryStream();
            for (int at = 8; at < file.Length;)
            {
                int length = BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(at));
                if (file.AsSpan(at + 4, 4).SequenceEqual("IHDR"u8))
                    s_resolution = BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(at + 8));
                if (file.AsSpan(at + 4, 4).SequenceEqual("IDAT"u8))
                    packed.Write(file, at + 8, length);
                at += length + 12;
            }
            packed.Position = 0;
            using var data = new ZLibStream(packed, CompressionMode.Decompress);
            int stride = s_resolution * 2;
            byte[] row = new byte[stride + 2], above = new byte[stride + 2];
            var heights = new ushort[s_resolution * s_resolution];
            for (int y = 0; y < s_resolution; y++)
            {
                int filter = data.ReadByte();
                data.ReadExactly(row, 2, stride);
                for (int i = 2; i < row.Length; i++)
                {
                    int a = row[i - 2], b = above[i], c = above[i - 2], p = a + b - c;
                    int paeth = Math.Abs(p - a) <= Math.Abs(p - b) && Math.Abs(p - a) <= Math.Abs(p - c) ? a : Math.Abs(p - b) <= Math.Abs(p - c) ? b : c;
                    row[i] += (byte)(filter switch { 0 => 0, 1 => a, 2 => b, 3 => (a + b) / 2, 4 => paeth, _ => throw new InvalidDataException(path) });
                }
                for (int x = 0; x < s_resolution; x++)
                    heights[y * s_resolution + x] = BinaryPrimitives.ReadUInt16BigEndian(row.AsSpan(2 + x * 2));
                (row, above) = (above, row);
            }
            return heights;
        }

        private static IEnumerable<Vector3D> Around(Vector3D up, double meters)
        {
            Vector3D side = Vector3D.CalculatePerpendicularVector(up), other = Vector3D.Cross(up, side);
            for (int i = 0; i < 12; i++)
                yield return Vector3D.Normalize(up + (side * Math.Cos(i * Math.PI / 6) + other * Math.Sin(i * Math.PI / 6)) * (meters / Radius));
        }

        internal static double Height(Vector3D position)
        {
            Vector3 local = position;
            MyCubemapHelpers.CalculateSampleTexcoord(ref local, out int face, out Vector2 uv);
            double x = Math.Clamp(uv.X, 0, 1) * (s_resolution - 1), y = Math.Clamp(uv.Y, 0, 1) * (s_resolution - 1);
            int x0 = Math.Min((int)x, s_resolution - 2), y0 = Math.Min((int)y, s_resolution - 2);
            double fx = x - x0, fy = y - y0;
            ushort[] map = s_faces[face];
            int i = y0 * s_resolution + x0;
            double value = (map[i] * (1 - fx) + map[i + 1] * fx) * (1 - fy) + (map[i + s_resolution] * (1 - fx) + map[i + s_resolution + 1] * fx) * fy;
            return MinRadius + value / 65535 * (MaxRadius - MinRadius);
        }

        private static IEnumerable<BoundingBoxD> Cells(Vector3D camera, int[] ranges)
        {
            BoundingBoxI inner = default;
            int size = StorageSize / 32;
            for (int lod = 0; lod < Lods; lod++, size = size + 1 >> 1)
            {
                BoundingBoxI ring = AsteroidTest.Ring(camera + StorageSize / 2, lod == Lods - 1 ? 1 << 30 : ranges[lod], lod, size);
                double width = 32 << lod;
                foreach (Vector3I cell in Vector3I.EnumerateRange(ring.Min, ring.Max))
                {
                    if (lod > 0 && AsteroidTest.Inside(cell, inner))
                        continue;
                    Vector3D min = (Vector3D)cell * width - StorageSize / 2;
                    double distance = (min + width / 2).Length();
                    if (distance + width > MinRadius && distance - width < MaxRadius && HasSurface(min, width))
                        yield return new BoundingBoxD(min, min + width);
                }
                inner = new BoundingBoxI(ring.Min >> 1, ring.Max >> 1);
            }
        }

        private static bool HasSurface(Vector3D min, double width)
        {
            bool inside = false, outside = false;
            foreach (Vector3I step in Vector3I.EnumerateRange(Vector3I.Zero, new Vector3I(5)))
            {
                Vector3D p = min + (Vector3D)step * (width / 4);
                if (p.Length() < Height(p)) inside = true; else outside = true;
                if (inside && outside)
                    return true;
            }
            return false;
        }

        private static IEnumerable<Vector3D> Points(BoundingBoxD cell)
        {
            foreach (Vector3I corner in Vector3I.EnumerateRange(Vector3I.Zero, new Vector3I(2)))
                yield return cell.Min + (Vector3D)corner * cell.Size;
            foreach (Vector3I step in Vector3I.EnumerateRange(Vector3I.Zero, new Vector3I(9)))
            {
                Vector3D p = cell.Min + (Vector3D)step * (cell.Size.X / 8);
                Vector3D surface = Vector3D.Normalize(p) * Height(p);
                if (cell.Contains(surface) != ContainmentType.Disjoint)
                    yield return surface;
            }
        }

        private static bool CanSee(Vector3D camera, Vector3D point)
        {
            Vector3D line = point - camera;
            int steps = (int)(line.Length() / 50);
            // The last 200 m are the point's own slope.
            for (int i = 1; i < steps - 4; i++)
            {
                Vector3D p = camera + line * i / steps;
                if (p.Length() < Height(p))
                    return false;
            }
            return true;
        }
    }
}
