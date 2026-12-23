using System;
using VRageMath;

namespace SE1.PhotoModeVoxels
{
    internal static class RangeTest
    {
        internal const int Vanilla = 128000;

        internal static double PixelsPerRadian(double fovDegrees, int height)
        {
            var projection = MatrixD.CreatePerspectiveFieldOfView(MathHelper.ToRadians(fovDegrees), 16.0 / 9, 0.05, 20000);
            var view = MatrixD.CreateLookAt(new Vector3D(1e5, 2e5, -3e4), new Vector3D(1e5 + 3, 2e5 + 1, -3e4 + 7), Vector3D.Up);
            return LodMath.PixelsPerRadian(view * projection, height);
        }

        internal static bool Run()
        {
            double normal = PixelsPerRadian(70, 2160), zoomed = PixelsPerRadian(40, 2160);
            bool ok = Math.Abs(normal - 1080 / Math.Tan(Math.PI * 35 / 180)) < 0.01;

            int start = LodMath.Lod1Distance(Vanilla, normal, Vanilla);
            ok &= start >= 2 * normal && start <= 2.5 * normal;
            int zoom = LodMath.Lod1Distance(start, zoomed, Vanilla);
            ok &= zoom >= 2 * zoomed;
            ok &= LodMath.Lod1Distance(zoom, normal, Vanilla) == zoom;
            ok &= LodMath.Lod1Distance(zoom, zoomed, Vanilla) == zoom;
            ok &= LodMath.Lod1Distance(zoom, 1e6, Vanilla) == Vanilla;
            ok &= LodMath.Lod1Distance(Vanilla, 1e6, Vanilla) == Vanilla;
            Console.WriteLine($"Ranges: LOD 1 starts at {start} m (4K, 70 deg), {zoom} m after zooming to 40 deg: {(ok ? "ok" : "WRONG")}");
            return ok & GrassStaysInBudget();
        }

        // Grass memory grows with the square of the distance at most, and with its logarithm at least.
        private static bool GrassStaysInBudget()
        {
            bool ok = true;
            foreach (Func<double, double> memory in new Func<double, double>[] { d => d * d, d => 5e6 * Math.Log(1 + d / 50) })
                foreach (double budget in new[] { 1e6, 1e7, 1e9 })
                {
                    float distance = 1536;
                    for (int second = 0; second < 60; second++)
                        distance = LodMath.GrassDistance(distance, 5000, (long)memory(distance), (long)budget);
                    float next = LodMath.GrassDistance(distance, 5000, (long)memory(distance), (long)budget);
                    ok &= memory(distance) <= budget && next == distance;
                }
            ok &= LodMath.GrassDistance(1536, 5000, 0, 1) == 1536 && LodMath.GrassDistance(1536, 160, 0, 1) == 160;
            Console.WriteLine($"Grass distance settles within the memory budget: {(ok ? "ok" : "WRONG")}");
            return ok;
        }
    }
}
