using System;
using System.Collections.Generic;
using System.Linq;
using VRageMath;

namespace SE1.PhotoModeVoxels
{
    // Draws an asteroid with plain sunlight, so two LODs can be compared as the camera would see them.
    internal static class ImageTest
    {
        internal static float[] Draw(List<Vector3> vertices, List<Vector3> normals, List<Vector3I> triangles, Vector3D center, Vector3D direction, double distance, double pixelsPerRadian, int width, int samples, double shift = 0)
        {
            int size = width * samples;
            Vector3D right = Vector3D.CalculatePerpendicularVector(direction), up = Vector3D.Cross(right, direction), eye = center - direction * distance;
            Vector3 sun = Vector3D.Normalize(right + up * 0.7 - direction * 0.6);
            var screen = vertices.Select(v =>
            {
                Vector3D p = v - eye;
                double depth = p.Dot(direction), scale = pixelsPerRadian * samples / depth;
                return new Vector3D(p.Dot(right) * scale + size / 2 + shift * samples, p.Dot(up) * scale + size / 2 + shift * samples, depth);
            }).ToArray();
            var depths = new double[size * size];
            Array.Fill(depths, double.MaxValue);
            var light = new float[size * size];
            foreach (Vector3I t in triangles)
            {
                Vector3D a = screen[t.X], b = screen[t.Y], c = screen[t.Z];
                double area = (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
                if (Math.Abs(area) < 1e-12)
                    continue;
                int x1 = Math.Min(size - 1, (int)Math.Max(a.X, Math.Max(b.X, c.X))), y1 = Math.Min(size - 1, (int)Math.Max(a.Y, Math.Max(b.Y, c.Y)));
                for (int y = Math.Max(0, (int)Math.Min(a.Y, Math.Min(b.Y, c.Y))); y <= y1; y++)
                    for (int x = Math.Max(0, (int)Math.Min(a.X, Math.Min(b.X, c.X))); x <= x1; x++)
                    {
                        double px = x + 0.5, py = y + 0.5;
                        double v = ((px - a.X) * (c.Y - a.Y) - (py - a.Y) * (c.X - a.X)) / area, w = ((b.X - a.X) * (py - a.Y) - (b.Y - a.Y) * (px - a.X)) / area;
                        if (v < 0 || w < 0 || v + w > 1)
                            continue;
                        double depth = a.Z + (b.Z - a.Z) * v + (c.Z - a.Z) * w;
                        if (depth >= depths[y * size + x])
                            continue;
                        depths[y * size + x] = depth;
                        Vector3 normal = Vector3.Normalize(normals[t.X] * (float)(1 - v - w) + normals[t.Y] * (float)v + normals[t.Z] * (float)w);
                        light[y * size + x] = 25 + 230 * Math.Max(0, Vector3.Dot(normal, sun));
                    }
            }

            var image = new float[width * width];
            for (int i = 0; i < light.Length; i++)
                image[i / size / samples * width + i % size / samples] += light[i] / (samples * samples);
            return image;
        }
    }
}
