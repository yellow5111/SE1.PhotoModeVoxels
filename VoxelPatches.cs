using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using HarmonyLib;
using Sandbox.Game.Entities;
using VRage;
using VRage.Collections;
using VRage.Render;
using VRage.Render.Scene;
using VRage.Render11.Common;
using VRage.Render11.Culling;
using VRage.Render11.GeometryStage.Geometry;
using VRage.Render11.GeometryStage.Voxel;
using VRage.Render11.Resources;
using VRage.Render11.Scene;
using VRage.Render11.Scene.Components;
using VRage.Voxels.Clipmap;
using VRageMath;
using VRageRender;
using VRageRender.Voxels;

namespace SE1.PhotoModeVoxels
{
    internal static class VoxelPatches
    {
        private const int PhotoMode = 3;

        private const double UploadMilliseconds = 3, FreeMilliseconds = 3;

        // MAX_FOLIAGE_PER_TRIANGLE in the game's Foliage.hlsli.
        internal const int PlantsPerTriangle = 24;

        // The share of the game's video memory that grass may use in Photo Mode, and its size when that is unknown.
        private const double GrassShare = 0.1;
        private const ulong UnknownVideoMemory = 8UL << 30;

        internal static volatile bool Enabled = true;

        private static readonly ConditionalWeakTable<MyVoxelClipmap, Task<List<IMyVoxelActorCell>>> Moves =
            new ConditionalWeakTable<MyVoxelClipmap, Task<List<IMyVoxelActorCell>>>();
        private static readonly FieldInfo LodMeshComparer = ComparerField<MyLodMesh, LodMeshId>();
        private static readonly FieldInfo VoxelPartComparer = ComparerField<MyMeshPart, VoxelPartId>();
        private static long s_uploadFrame, s_uploadStart, s_freeFrame, s_freeStart, s_grassCheck;
        private static float s_grassDistance;
        private static long s_grassLeft = long.MaxValue, s_grassRefused;
        private static readonly HashSet<MyFoliageComponent> WaitingForGrass = new HashSet<MyFoliageComponent>();
        private static bool s_meshesIndexed;

        [ThreadStatic] private static List<IMyVoxelActorCell> s_removed;

        internal static void Apply(Harmony harmony)
        {
            // Compiling the patches now makes a member removed by a game update fail here instead of in a frame.
            foreach (MethodInfo method in typeof(VoxelPatches).GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                if (!method.IsGenericMethod)
                    RuntimeHelpers.PrepareMethod(method.MethodHandle);

            harmony.Patch(Target(typeof(MyVoxelClipmap), nameof(MyVoxelClipmap.Update)),
                prefix: new HarmonyMethod(typeof(VoxelPatches), nameof(BeforeUpdate)));
            harmony.Patch(Target(typeof(MyVoxelClipmap), nameof(MyVoxelClipmap.Unload)),
                prefix: new HarmonyMethod(typeof(VoxelPatches), nameof(BeforeUnload)));
            harmony.Patch(Target(typeof(MyRenderVoxelActor), nameof(MyRenderVoxelActor.DeleteCell)),
                prefix: new HarmonyMethod(typeof(VoxelPatches), nameof(DeferDelete)));
            harmony.Patch(Target(typeof(MyVoxelClipmap), nameof(MyVoxelClipmap.CollectChildStitch)),
                transpiler: new HarmonyMethod(typeof(VoxelPatches), nameof(SkipCounting)));
            harmony.Patch(Target(typeof(MyVoxelClipmap), nameof(MyVoxelClipmap.ProcessUpdates)),
                transpiler: new HarmonyMethod(typeof(VoxelPatches), nameof(LimitUploads)));
            harmony.Patch(Target(typeof(MyRenderVoxelActor), nameof(MyRenderVoxelActor.UpdateQueued)),
                prefix: new HarmonyMethod(typeof(VoxelPatches), nameof(IndexMeshes)));
            harmony.Patch(Target(typeof(MyAlphaTransition), nameof(MyAlphaTransition.Update)),
                transpiler: new HarmonyMethod(typeof(VoxelPatches), nameof(LimitFrees)));
            harmony.Patch(Target(typeof(MyFoliageComponent), nameof(MyFoliageComponent.FillStreams)),
                transpiler: new HarmonyMethod(typeof(VoxelPatches), nameof(LimitGrassBuffers)));
            harmony.Patch(Target(typeof(MyFoliageManager), nameof(MyFoliageManager.OnUpdate)),
                postfix: new HarmonyMethod(typeof(VoxelPatches), nameof(LimitGrassDistance)));
            harmony.Patch(Target(typeof(MyGeometryRendererOld), nameof(MyGeometryRendererOld.ProcessCullProxies)),
                prefix: new HarmonyMethod(typeof(VoxelPatches), nameof(DropCellsBehindPlanet)));
        }

        internal static MethodInfo Target(Type type, string name)
        {
            return AccessTools.DeclaredMethod(type, name) ?? throw new MissingMethodException(type.FullName, name);
        }

        // The game gives all voxel meshes the same hash code, so each lookup walks through all loaded meshes.
        // Its dictionaries are changed in place, because compiled code can keep the old object of a readonly field.
        // No render job uses them at this point of the frame.
        private static void IndexMeshes()
        {
            if (s_meshesIndexed == Enabled)
                return;

            s_meshesIndexed = Enabled;
            var byIndex = new MeshComparer();
            SetComparer(MyMeshes.LodMeshIndex, LodMeshComparer, Enabled ? byIndex : (object)MyLodMesh.Comparer);
            SetComparer(MyMeshes.VoxelPartIndex, VoxelPartComparer, Enabled ? byIndex : (object)MyMeshPart.Comparer);
            if (MyManagers.FoliageManager?.m_activeComponents != null)
                MyManagers.FoliageManager.Reset();
        }

        private static FieldInfo ComparerField<TKey, TValue>()
        {
            return typeof(Dictionary<TKey, TValue>).GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
                .Single(f => f.FieldType == typeof(IEqualityComparer<TKey>));
        }

        private static void SetComparer<TKey, TValue>(Dictionary<TKey, TValue> index, FieldInfo field, object comparer)
        {
            KeyValuePair<TKey, TValue>[] entries = index.ToArray();
            index.Clear();
            field.SetValue(index, comparer);
            foreach (KeyValuePair<TKey, TValue> entry in entries)
                index.Add(entry.Key, entry.Value);
        }

        private sealed class MeshComparer : IEqualityComparer<MyLodMesh>, IEqualityComparer<MyMeshPart>
        {
            public bool Equals(MyLodMesh x, MyLodMesh y) => x.Mesh.Index == y.Mesh.Index && x.Lod == y.Lod;
            public int GetHashCode(MyLodMesh mesh) => mesh.Mesh.Index * 31 + mesh.Lod;
            public bool Equals(MyMeshPart x, MyMeshPart y) => x.Mesh.Index == y.Mesh.Index && x.Lod == y.Lod && x.Part == y.Part;
            public int GetHashCode(MyMeshPart part) => (part.Mesh.Index * 31 + part.Lod) * 31 + part.Part;
        }

        // When the camera moves, the game searches up to hundreds of thousands of cells for the ones to load,
        // starts their jobs and frees the old ones, and the frame waits. Here a worker does that
        // while the terrain that is already loaded stays on screen.
        private static bool BeforeUpdate(MyVoxelClipmap __instance, ref MatrixD view, BoundingFrustumD viewFrustum, bool smoothMotion)
        {
            if (Moves.TryGetValue(__instance, out Task<List<IMyVoxelActorCell>> move))
            {
                if (move.IsCompleted)
                {
                    Moves.Remove(__instance);
                    foreach (IMyVoxelActorCell cell in move.GetAwaiter().GetResult())
                        __instance.Actor.DeleteCell(cell);
                    __instance.m_updateState = MyVoxelClipmap.UpdateState.Calculate;
                }
                return false;
            }

            SetAsteroidRanges(__instance, viewFrustum);
            return !StartMove(__instance, ref view, smoothMotion);
        }

        internal static bool IsMoving(MyVoxelClipmap clipmap) => Moves.TryGetValue(clipmap, out _);

        // The conditions are those of MyVoxelClipmap.Update and MoveUpdate. An idle clipmap has no jobs that use its rings.
        private static bool StartMove(MyVoxelClipmap clipmap, ref MatrixD view, bool smooth)
        {
            if (!Enabled || !IsPhotoMode(clipmap) || clipmap.m_settingsChanged || clipmap.m_updateState != MyVoxelClipmap.UpdateState.Idle || clipmap.WorkPending
                || !MyVoxelClipmap.UpdateVisibility || !clipmap.DoVisibilityUpdates || MyRenderProxy.Settings.FreezeTerrainQueries || clipmap.Mesher.Storage == null)
                return false;

            Vector3D position = Vector3D.Transform(view.Translation, clipmap.m_worldToLocal);
            if (clipmap.m_lastPosition.HasValue && Vector3D.DistanceSquared(position, clipmap.m_lastPosition.Value) < clipmap.m_updateDistance)
                return false;

            var camera = new Vector3L(position);
            clipmap.m_lastPosition = camera;
            clipmap.InstanceStitchMode = MyVoxelClipmap.ActiveStitchMode;
            if (!clipmap.Actor.IsBatching)
                clipmap.Actor.BeginBatch(smooth ? MyVoxelActorTransitionMode.Fade : MyVoxelActorTransitionMode.Immediate);
            Moves.Add(clipmap, Task.Run(() => Move(clipmap, camera)));
            return true;
        }

        // The rest of MyVoxelClipmap.MoveUpdate. The lock keeps finished jobs waiting until all rings are done.
        private static List<IMyVoxelActorCell> Move(MyVoxelClipmap clipmap, Vector3L camera)
        {
            var removed = new List<IMyVoxelActorCell>();
            s_removed = removed;
            try
            {
                using (clipmap.m_lock.AcquireExclusiveRecursiveUsing(clipmap.m_lockOwner))
                {
                    foreach (MyVoxelClipmapRing ring in clipmap.Rings)
                        ring.Update(camera);
                    foreach (MyVoxelClipmapRing ring in clipmap.Rings)
                        ring.ProcessChanges();
                    foreach (MyVoxelClipmapRing ring in clipmap.Rings)
                        ring.DispatchStitchingRefreshes();
                    clipmap.ProcessCacheHits();
                }
            }
            finally
            {
                s_removed = null;
            }
            return removed;
        }

        // The scene belongs to the render thread, so a worker only lists the cells to remove.
        private static bool DeferDelete(IMyVoxelActorCell cell)
        {
            s_removed?.Add(cell);
            return s_removed == null;
        }

        private static void BeforeUnload(MyVoxelClipmap __instance)
        {
            if (!Moves.TryGetValue(__instance, out Task<List<IMyVoxelActorCell>> move))
                return;
            Moves.Remove(__instance);
            move.GetAwaiter().GetResult();
        }

        private static bool IsPhotoMode(MyVoxelClipmap clipmap)
        {
            int[] ranges = clipmap.m_settings.LodRanges;
            return ranges == MyVoxelClipmapSettingsPresets.NormalSettings[PhotoMode].LodRanges || ranges == MyVoxelClipmapSettingsPresets.PlanetSettings[PhotoMode].LodRanges;
        }

        // To see whether a ring has cells, the game counts them all, for every cell it stitches at a LOD border. Photo
        // Mode has hundreds of thousands, so a frame that moves a planet LOD took hundreds of milliseconds.
        private static IEnumerable<CodeInstruction> SkipCounting(IEnumerable<CodeInstruction> code)
        {
            List<CodeInstruction> result = code.ToList();
            CodeInstruction count = result.Single(i => i.operand is MethodInfo method && method.DeclaringType == typeof(Enumerable) && method.Name == nameof(Enumerable.Count));
            count.operand = AccessTools.Method(typeof(VoxelPatches), nameof(OneIfAny));
            return result;
        }

        private static int OneIfAny(IEnumerable<KeyValuePair<Vector3I, MyVoxelClipmapRing.CellData>> cells)
        {
            return !Enabled ? cells.Count() : cells.Any() ? 1 : 0;
        }

        private static IEnumerable<CodeInstruction> LimitUploads(IEnumerable<CodeInstruction> code)
        {
            List<CodeInstruction> result = code.ToList();
            CodeInstruction dequeue = result.Single(i => (i.operand as MethodInfo)?.Name == nameof(MyConcurrentQueue<int>.TryDequeue));
            result.Insert(result.IndexOf(dequeue), new CodeInstruction(OpCodes.Ldarg_0));
            dequeue.opcode = OpCodes.Call;
            dequeue.operand = AccessTools.Method(typeof(VoxelPatches), nameof(NextUpload));
            return result;
        }

        // The game uploads every finished mesh in the frame that finds it. The rest stays queued for the next frame,
        // and the old terrain stays until the whole queue is done.
        private static bool NextUpload(MyConcurrentQueue<MyVoxelClipmap.CellRenderUpdate> queue, out MyVoxelClipmap.CellRenderUpdate update, MyVoxelClipmap clipmap)
        {
            if (Enabled && !clipmap.IsUnloaded && IsPhotoMode(clipmap)
                && !HasTime(ref s_uploadFrame, ref s_uploadStart, UploadMilliseconds))
            {
                update = default;
                return false;
            }
            return queue.TryDequeue(out update);
        }

        private static bool HasTime(ref long frame, ref long start, double milliseconds)
        {
            if (frame != MyCommon.FrameCounter)
            {
                frame = MyCommon.FrameCounter;
                start = Stopwatch.GetTimestamp();
            }
            return (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency <= milliseconds;
        }

        private static IEnumerable<CodeInstruction> LimitFrees(IEnumerable<CodeInstruction> code)
        {
            MethodInfo complete = Target(typeof(MyAlphaTransition), nameof(MyAlphaTransition.CompleteAndRemove));
            List<CodeInstruction> result = code.ToList();
            foreach (CodeInstruction call in result.Where(i => i.Calls(complete)))
                call.operand = AccessTools.Method(typeof(VoxelPatches), nameof(CompleteInTime));
            return result;
        }

        // Thousands of old cells finish fading in the same frame. The game frees them all at once.
        private static void CompleteInTime(ref MyAlphaTransition.ProxyInfo info, int index)
        {
            if (Enabled && info.TransitionTime < 0 && info.Proxy is MyVoxelCellComponent
                && !HasTime(ref s_freeFrame, ref s_freeStart, FreeMilliseconds))
            {
                info.Proxy.SetAlpha(MyAlphaMode.DitherOut, 0);
                info.Current = (short)~info.TransitionTime;
                return;
            }
            MyAlphaTransition.CompleteAndRemove(ref info, index);
        }

        private static IEnumerable<CodeInstruction> LimitGrassBuffers(IEnumerable<CodeInstruction> code)
        {
            MethodInfo allocate = Target(typeof(MyFoliageStream), nameof(MyFoliageStream.AllocateStreamOutBuffer));
            List<CodeInstruction> result = code.ToList();
            CodeInstruction call = result.Single(i => i.Calls(allocate));
            result.Insert(result.IndexOf(call), new CodeInstruction(OpCodes.Ldarg_0));
            call.opcode = OpCodes.Call;
            call.operand = AccessTools.Method(typeof(VoxelPatches), nameof(AllocateGrass));
            return result;
        }

        // The game sizes grass buffers by the area of the cell, but its shader puts at most 24 plants on a triangle.
        // Photo Mode has grass on large distant cells, and their buffers of up to 64 MB stay almost empty.
        private static void AllocateGrass(MyFoliageStream stream, MyFoliageComponent component)
        {
            if (Enabled)
            {
                int material = component.m_streams.First(s => s.Value == stream).Key;
                stream.m_allocationSize = Math.Min(stream.m_allocationSize,
                    MostPlants(component.Owner.GetRenderable().GetModel(), material));
                long bytes = MathHelper.GetNearestBiggerPowerOfTwo(stream.m_allocationSize) * 16L;
                if (bytes > s_grassLeft)
                {
                    // Tried again within a second, when farther grass has made room.
                    s_grassRefused += bytes;
                    WaitingForGrass.Add(component);
                    stream.m_allocationSize = 0;
                }
                else
                    s_grassLeft -= bytes;
            }
            stream.AllocateStreamOutBuffer();
        }

        // Photo Mode has cells with grass up to 7.8 km away, High only up to 1.5 km. The farthest grass goes first.
        private static void LimitGrassDistance(MyFoliageManager __instance)
        {
            float setting = MyRender11.Settings.User.GrassDrawDistance;
            if (!Enabled || (int)MyRender11.Settings.User.VoxelQuality != PhotoMode || s_grassDistance == 0)
            {
                // Photo Mode starts with the distance that High reaches and grows from there.
                s_grassDistance = MyVoxelClipmapSettingsPresets.PlanetSettings[PhotoMode - 1].LodRanges[4];
                s_grassLeft = long.MaxValue;
                return;
            }

            if (Stopwatch.GetTimestamp() - s_grassCheck > Stopwatch.Frequency)
            {
                s_grassCheck = Stopwatch.GetTimestamp();
                ulong budgetOfGame = VideoMemory()[1] is ulong known && known > 0 ? known : UnknownVideoMemory;
                long budget = (long)(budgetOfGame * GrassShare);
                long wanted = GrassBytes(__instance) + s_grassRefused;
                float distance = LodMath.GrassDistance(s_grassDistance, setting, wanted, budget);
                if (wanted > budget)
                    foreach (MyFoliageComponent grass in __instance.m_activeComponents.ToList())
                        if (grass.Owner.WorldAabb.Distance(MyRender11.Environment.Matrices.CameraPosition) > distance)
                            grass.Dispose();
                foreach (MyFoliageComponent grass in WaitingForGrass)
                    grass.RefreshStreams();
                WaitingForGrass.Clear();
                s_grassRefused = 0;
                s_grassDistance = distance;
                s_grassLeft = budget - GrassBytes(__instance);
                FreeIdleGrass(__instance.FoliagePool, s_grassLeft);
            }

            if (s_grassDistance < setting)
            {
                __instance.GrassDistanceSqr = s_grassDistance * s_grassDistance;
                __instance.GrassDistanceCachedSqr = __instance.GrassDistanceSqr * 1.2f * 1.2f;
            }
        }

        // The counters of the pool are 32 bits wide and overflow at 2 GB.
        internal static long GrassBytes(MyFoliageManager manager) =>
            manager.m_activeComponents.Sum(c => c.m_streams.Values.Sum(s => (long)(s.Stream?.ByteSize ?? 0)));

        // The game keeps every grass buffer it no longer uses.
        private static void FreeIdleGrass(MyConcurrentBucketPool<IVertexBuffer> pool, long allowed)
        {
            long idle = pool.m_instances.Values.Sum(stack => stack.Sum(b => (long)b.ByteSize));
            foreach (ConcurrentStack<IVertexBuffer> stack in pool.m_instances.Values)
                while (idle > allowed && stack.TryPop(out IVertexBuffer buffer))
                {
                    idle -= buffer.ByteSize;
                    pool.m_allocator.Dispose(buffer);
                }
        }

        // Used and budget on the card, then used and budget outside it. Empty or 0 if the system does not tell.
        internal static object[] VideoMemory()
        {
            var memory = new object[4];
            object render = MyVRage.Platform.Render;
            AccessTools.Method(render.GetType(), "TryGetVideoMemoryUsage")?.Invoke(render, memory);
            return memory;
        }

        internal static int MostPlants(MeshId mesh, int material)
        {
            int triangles = 0;
            for (int i = 0; i < MyMeshes.GetLodMesh(mesh, 0).Info.PartsNum; i++)
            {
                MyVoxelPartInfo1 part = MyMeshes.GetVoxelPart(mesh, i).Info;
                if (part.MaterialTriple.I0 == material || part.MaterialTriple.I1 == material || part.MaterialTriple.I2 == material)
                    triangles += part.IndexCount / 3;
            }
            return triangles * PlantsPerTriangle;
        }

        // Photo Mode gives asteroids a LOD 0 range of 128 km. The clipmap handles changed ranges like camera
        // movement, so only cells that change LOD are meshed again.
        private static void SetAsteroidRanges(MyVoxelClipmap __instance, BoundingFrustumD viewFrustum)
        {
            int[] photo = MyVoxelClipmapSettingsPresets.NormalSettings[PhotoMode].LodRanges;
            if (__instance.m_settings.LodRanges != photo || __instance.m_settingsChanged)
                return;

            int[] ranges = __instance.Ranges;
            int lod1 = Enabled
                ? LodMath.Lod1Distance(ranges[0], LodMath.PixelsPerRadian(viewFrustum.Matrix, MyRender11.ViewportResolution.Y), photo[0])
                : photo[0];
            if (lod1 == ranges[0])
                return;

            LodMath.SetRanges(ranges, lod1, photo);
            __instance.m_lastPosition = null;
        }

        // Runs before the renderer touches the cells, and only for the camera: shadow views keep every cell.
        private static void DropCellsBehindPlanet(MyCullQuery cullQuery)
        {
            if (!Enabled || cullQuery.ViewType != MyViewType.Main)
                return;

            var proxies = cullQuery.Results.CullProxies;
            var contained = cullQuery.Results.CullProxiesContained;
            MyRenderVoxelActor voxel = null;
            Horizon horizon = default;
            for (int i = proxies.Count - 1; i >= 0; i--)
            {
                if (!(proxies[i].Parent is MyVoxelCellComponent cell))
                    continue;
                if (cell.m_voxel != voxel)
                {
                    voxel = cell.m_voxel;
                    horizon = PlanetHorizon(voxel, cullQuery.ViewOrigin);
                }
                if (horizon.Hides(cell.Owner.WorldAabb))
                {
                    proxies.RemoveAtFast(i);
                    contained.RemoveAtFast(i);
                }
            }
        }

        private static Horizon PlanetHorizon(MyRenderVoxelActor voxel, Vector3D camera)
        {
            if (voxel?.Clipmap is MyVoxelClipmap clipmap
                && clipmap.m_settings.LodRanges == MyVoxelClipmapSettingsPresets.PlanetSettings[PhotoMode].LodRanges
                && clipmap.Mesher.Entity is MyPlanet planet)
            {
                // The same margin the game uses for its planet shadow sphere; it keeps shallow pits below the lowest valley safe.
                return new Horizon(camera, clipmap.SpherizePosition, planet.MinimumRadius * 0.997);
            }
            return default;
        }
    }
}
