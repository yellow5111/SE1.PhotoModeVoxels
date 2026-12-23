using System;
using VRageMath;

namespace SE1.PhotoModeVoxels
{
    internal static class LodMath
    {
        // LOD 1 voxels are 2 m wide, so at this distance one of them covers one pixel.
        // Each further LOD doubles both the voxel size and the distance, which keeps that true for all of them.
        internal static int Lod1Distance(int current, double pixelsPerRadian, int vanilla)
        {
            double needed = 2 * pixelsPerRadian;
            // The slack stops zooming in and out from rebuilding meshes every time.
            if (current >= Math.Min(needed, vanilla) && current <= needed * 2.5)
                return current;
            return (int)Math.Min(needed * 1.25, vanilla);
        }

        // LOD 4 is the coarsest one used: from LOD 5 on, meshes of game asteroids are off by more than a pixel.
        internal static void SetRanges(int[] ranges, int lod1, int[] vanilla)
        {
            for (int lod = 0; lod < 4; lod++)
                ranges[lod] = Math.Min(lod1 << lod, vanilla[lod]);
        }

        // How far away grass is drawn, once per second. The memory grows at most with the square of the distance,
        // so a step back lands at 90 % of the budget or above the point where the distance grows again.
        internal static float GrassDistance(float current, float setting, long used, long budget)
        {
            if (used > budget)
                current *= (float)Math.Max(0.5, 0.95 * Math.Sqrt((double)budget / used));
            else if (used > 0 && used < budget * 0.55)
                current *= 1.1f;
            return Math.Min(current, setting);
        }

        internal static double PixelsPerRadian(in MatrixD viewProjection, int screenHeight)
        {
            return new Vector3D(viewProjection.M12, viewProjection.M22, viewProjection.M32).Length() * screenHeight / 2;
        }
    }

    // The part of space that a solid ball hides from the camera.
    internal readonly struct Horizon
    {
        private readonly Vector3D _camera, _toCenter;
        private readonly double _tangentSquared;

        internal Horizon(Vector3D camera, Vector3D center, double radius)
        {
            _camera = camera;
            _toCenter = center - camera;
            _tangentSquared = radius > 0 ? _toCenter.LengthSquared() - radius * radius : 0;
        }

        // The hidden space is convex, so a box is hidden when all its corners are.
        internal bool Hides(in BoundingBoxD box)
        {
            if (_tangentSquared <= 0)
                return false;
            for (int i = 0; i < 8; i++)
            {
                var corner = new Vector3D(
                    (i & 1) == 0 ? box.Min.X : box.Max.X,
                    (i & 2) == 0 ? box.Min.Y : box.Max.Y,
                    (i & 4) == 0 ? box.Min.Z : box.Max.Z) - _camera;
                double along = corner.Dot(_toCenter);
                if (along <= _tangentSquared || along * along <= _tangentSquared * corner.LengthSquared())
                    return false;
            }
            return true;
        }
    }
}
