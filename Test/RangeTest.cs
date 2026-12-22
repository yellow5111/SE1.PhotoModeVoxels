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
            return ok;
        }
    }
}
