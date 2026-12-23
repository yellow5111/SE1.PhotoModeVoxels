using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using ParallelTasks;
using VRageMath;
using VRageRender;
using VRageRender.Voxels;

namespace SE1.PhotoModeVoxels
{
    // Creates and removes voxel cells in the renderer's own mesh lists. Nothing is sent to a graphics card.
    internal static class MeshIndexTest
    {
        private const int Loaded = 30000, Replaced = 5000;

        internal static bool Run(Type patches)
        {
            Parallel.Scheduler = new PrioritizedScheduler(1, false, null);
            var index = patches.GetMethod("IndexMeshes", BindingFlags.Static | BindingFlags.NonPublic).CreateDelegate<Action>();
            FieldInfo enabled = patches.GetField("Enabled", BindingFlags.Static | BindingFlags.NonPublic);
            Console.WriteLine($"\nMesh lists: {Loaded} voxel cells loaded, then the {Replaced} oldest are replaced in one frame.");
            bool ok = true;
            foreach (bool on in new[] { false, true })
            {
                enabled.SetValue(null, on);
                index();
                var cells = new List<MeshId>();
                var clock = Stopwatch.StartNew();
                Create(cells, Loaded);
                double load = clock.Elapsed.TotalMilliseconds;

                // The switch happens with meshes loaded, so the old entries must still be found.
                enabled.SetValue(null, !on);
                index();
                ok &= AllFound(cells);
                enabled.SetValue(null, on);
                index();

                clock.Restart();
                Create(cells, Replaced);
                double create = clock.Elapsed.TotalMilliseconds;
                clock.Restart();
                foreach (MeshId cell in cells.Take(Replaced))
                    MyMeshes.RemoveVoxelCell(cell);
                double remove = clock.Elapsed.TotalMilliseconds;
                ok &= AllFound(cells.Skip(Replaced)) && cells.Take(Replaced).All(c => !MyMeshes.TryGetLodMesh(c, 0, out _));
                Console.WriteLine($"  plugin {(on ? "on" : "off"),-4} load {load,8:F0} ms, add {create,7:F1} ms, remove {remove,7:F1} ms");

                foreach (MeshId cell in cells.Skip(Replaced))
                    MyMeshes.RemoveVoxelCell(cell);
                ok &= MyMeshes.LodMeshIndex.Count == 0 && MyMeshes.VoxelPartIndex.Count == 0;
            }
            enabled.SetValue(null, true);
            Console.WriteLine($"  {(ok ? "ok   " : "WRONG")} every mesh is found before and after the switch");
            return ok;
        }

        private static void Create(List<MeshId> cells, int count)
        {
            for (int i = 0; i < count; i++)
            {
                MeshId cell = MyMeshes.CreateVoxelCell(new Vector3I(i, 0, 0), 0);
                MyMeshes.ResizeVoxelParts(cell, MyMeshes.GetLodMesh(cell, 0), 2);
                cells.Add(cell);
            }
        }

        private static bool AllFound(IEnumerable<MeshId> cells) => cells.All(c =>
            MyMeshes.TryGetLodMesh(c, 0, out LodMeshId lod) && lod.Info.Name == c.Info.Name
            && MyMeshes.GetVoxelPart(c, 0) != MyMeshes.GetVoxelPart(c, 1));
    }
}
