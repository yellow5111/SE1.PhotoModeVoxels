using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Collections.Concurrent;
using System.Collections.Generic;
using HarmonyLib;
using VRage.Collections;
using VRage.Render;
using VRage.Render.Scene;
using VRage.Render.Scene.Components;
using VRage.Render11.Common;
using VRage.Render11.GeometryStage.Geometry;
using VRage.Render11.GeometryStage.Voxel;
using VRage.Render11.Resources;
using VRage.Render11.Scene.Components;
using VRageMath;
using VRageRender;
using VRageRender.Voxels;

namespace SE1.PhotoModeVoxels
{
    // Checks the size of grass buffers and the time limit for freeing cells, in the game's own objects.
    internal static class MemoryTest
    {
        internal static bool Run(Type patches, string content)
        {
            Console.WriteLine("\nGrass buffers and freed cells.");
            string shader = File.ReadAllText(Path.Combine(content, "Shaders", "Foliage", "Foliage.hlsli"));
            object limit = patches.GetField("PlantsPerTriangle", BindingFlags.Static | BindingFlags.NonPublic).GetRawConstantValue();
            return Check($"the game's shader puts at most {limit} plants on a triangle", shader.Contains($"#define MAX_FOLIAGE_PER_TRIANGLE {limit}\n") || shader.Contains($"#define MAX_FOLIAGE_PER_TRIANGLE {limit}\r"))
                & Check("a grass buffer holds the triangles of its own material, and is never larger than the game's or than the budget", GrassFits(patches))
                & Check("too much grass loses its farthest cells and gives the memory back, only in Photo Mode", FarGrassGoes(patches))
                & Check("old cells are freed over several frames, all of them, and new cells never wait", FreesAreSpread(patches));
        }

        private static bool Check(string name, bool ok)
        {
            Console.WriteLine($"  {(ok ? "ok   " : "WRONG")} {name}");
            return ok;
        }

        private static bool GrassFits(Type patches)
        {
            MeshId mesh = MyMeshes.CreateVoxelCell(Vector3I.Zero, 4);
            MyMeshes.ResizeVoxelParts(mesh, MyMeshes.GetLodMesh(mesh, 0), 2);
            SetPart(mesh, 0, new MyVoxelMaterialTriple(7, -1, -1), 3000);
            SetPart(mesh, 1, new MyVoxelMaterialTriple(7, 9, -1), 300);

            var actor = (MyActor)RuntimeHelpers.GetUninitializedObject(typeof(MyActor));
            var cell = (MyVoxelCellComponent)RuntimeHelpers.GetUninitializedObject(typeof(MyVoxelCellComponent));
            cell.m_mesh = mesh;
            AccessTools.Field(typeof(MyActor), "m_components").SetValue(actor, Activator.CreateInstance(AccessTools.Field(typeof(MyActor), "m_components").FieldType));
            actor.m_components.Add(typeof(MyRenderableComponent), cell);
            var foliage = (MyFoliageComponent)RuntimeHelpers.GetUninitializedObject(typeof(MyFoliageComponent));
            foliage.Owner = actor;
            foliage.m_streams = new Dictionary<int, MyFoliageStream>();

            MyManagers.FoliageManager = new MyFoliageManager();
            bool Allocates(int material, int asked, int expected)
            {
                // The pool hands out this stand-in only for the expected size. Any other size needs a graphics card.
                var buffer = DispatchProxy.Create<IVertexBuffer, BehaviorTest.Stub>();
                var pool = (ConcurrentDictionary<int, ConcurrentStack<IVertexBuffer>>)AccessTools.Field(typeof(MyConcurrentBucketPool<IVertexBuffer>), "m_instances").GetValue(MyManagers.FoliageManager.FoliagePool);
                pool[expected] = new ConcurrentStack<IVertexBuffer>(new[] { buffer });
                var stream = foliage.m_streams[material] = new MyFoliageStream();
                stream.Reserve(asked);
                AccessTools.Method(patches, "AllocateGrass").Invoke(null, new object[] { stream, foliage });
                return stream.Stream == buffer;
            }
            // 1,100 and 100 triangles of 24 plants.
            bool ok = Allocates(7, 4000000, 32768) & Allocates(9, 4000000, 4096) & Allocates(7, 1000, 1024);
            FieldInfo left = AccessTools.Field(patches, "s_grassLeft");
            left.SetValue(null, 40000L);
            ok &= !Allocates(7, 4000000, 32768) && Allocates(7, 1000, 1024) && (long)left.GetValue(null) == 40000 - 1024 * 16;
            left.SetValue(null, long.MaxValue);
            MyManagers.FoliageManager = null;
            MyMeshes.RemoveVoxelCell(mesh);
            return ok;
        }

        private static void SetPart(MeshId mesh, int part, MyVoxelMaterialTriple materials, int indices) =>
            MyMeshes.VoxelParts.Data[MyMeshes.GetVoxelPart(mesh, part).Index] = new MyVoxelPartInfo1 { MaterialTriple = materials, IndexCount = indices };

        // Takes 16 MB.
        public class LargeBuffer : DispatchProxy
        {
            protected override object Invoke(MethodInfo method, object[] args) =>
                method.Name == "get_ByteSize" ? 16 << 20 : method.Name == "get_ElementCount" ? 1 << 20 : null;
        }

        private static bool FarGrassGoes(Type patches)
        {
            // 100 cells of 16 MB between 0 and 5 km. The budget is a tenth of 8 GB, because no system tells the size.
            var manager = MyManagers.FoliageManager = new MyFoliageManager();
            MyManagers.Buffers = (MyBufferManager)RuntimeHelpers.GetUninitializedObject(typeof(MyBufferManager));
            manager.m_activeComponents = new HashSet<MyFoliageComponent>();
            for (int i = 0; i < 100; i++)
            {
                var actor = (MyActor)RuntimeHelpers.GetUninitializedObject(typeof(MyActor));
                actor.m_aabb = new BoundingBoxD(new Vector3D(i * 50, 0, 0), new Vector3D(i * 50 + 1, 1, 1));
                var grass = (MyFoliageComponent)RuntimeHelpers.GetUninitializedObject(typeof(MyFoliageComponent));
                grass.Owner = actor;
                grass.m_streams = new Dictionary<int, MyFoliageStream> { [0] = new MyFoliageStream { Stream = DispatchProxy.Create<IVertexBuffer, LargeBuffer>() } };
                manager.m_activeComponents.Add(grass);
            }

            MethodInfo limit = AccessTools.Method(patches, "LimitGrassDistance");
            FieldInfo lastCheck = AccessTools.Field(patches, "s_grassCheck");
            void Second(MyRenderQualityEnum quality)
            {
                MyRender11.Settings.User.VoxelQuality = quality;
                MyRender11.Settings.User.GrassDrawDistance = 5000;
                manager.GrassDistanceSqr = 5000f * 5000;
                lastCheck.SetValue(null, 0L);
                limit.Invoke(null, new object[] { manager });
            }

            Second(MyRenderQualityEnum.HIGH);
            bool ok = manager.m_activeComponents.Count == 100 && manager.GrassDistanceSqr == 5000f * 5000;
            for (int i = 0; i < 10; i++)
                Second(MyRenderQualityEnum.EXTREME);
            int left = manager.m_activeComponents.Count;
            int idle = ((ConcurrentDictionary<int, ConcurrentStack<IVertexBuffer>>)AccessTools.Field(typeof(MyConcurrentBucketPool<IVertexBuffer>), "m_instances").GetValue(manager.FoliagePool)).Values.Sum(i => i.Count);
            double distance = Math.Sqrt(manager.GrassDistanceSqr);
            Console.WriteLine($"       1600 MB of grass, {left * 16} MB left within {distance:F0} m, {idle * 16} MB idle");
            ok &= left > 0 && (left + idle) * 16 <= 819 && manager.m_activeComponents.All(g => g.Owner.WorldAabb.Min.X <= distance);
            MyManagers.FoliageManager = null;
            MyManagers.Buffers = null;
            return ok;
        }

        private static bool FreesAreSpread(Type patches)
        {
            const int count = 50000;
            var harmony = new Harmony("MemoryTest");
            harmony.Patch(AccessTools.Method(typeof(MyAlphaTransition), "Update"), transpiler: new HarmonyMethod(AccessTools.Method(patches, "LimitFrees")));
            var voxel = new MyRenderVoxelActor();
            MyCommon.m_lastFrameTimeDelta = 2;
            void Add(int cells, MyAlphaTransitionDirection direction)
            {
                for (int i = 0; i < cells; i++)
                {
                    var cell = (MyVoxelCellComponent)RuntimeHelpers.GetUninitializedObject(typeof(MyVoxelCellComponent));
                    cell.m_voxel = voxel;
                    cell.Owner = (MyActor)RuntimeHelpers.GetUninitializedObject(typeof(MyActor));
                    voxel.m_parts.Add(cell);
                    MyAlphaTransition.Add(cell, 1000, direction);
                }
            }
            Add(count, MyAlphaTransitionDirection.FadeOut);
            Add(100, MyAlphaTransitionDirection.FadeIn);
            int frames = 0, left = count;
            bool ok = true;
            for (; left > 0 && frames < 10000; frames++)
            {
                MyScene.FrameCounter++;
                MyAlphaTransition.Update();
                int now = MyAlphaTransition.m_proxyIndex.Count;
                ok &= now < left || now == 0;
                ok &= MyAlphaTransition.m_transitionInfo.GetInternalArray().Take(MyAlphaTransition.m_transitionInfo.UsedLength).All(i => i.TransitionTime <= 0);
                left = now;
            }
            harmony.UnpatchAll(harmony.Id);
            Console.WriteLine($"       {count} cells freed in {frames} frames");
            return ok && left == 0 && frames > 1;
        }
    }
}
