using System;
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
using VRage.Render.Scene;
using VRage.Render11.Culling;
using VRage.Render11.GeometryStage.Voxel;
using VRage.Voxels.Clipmap;
using VRageMath;
using VRageRender;
using VRageRender.Voxels;

namespace SE1.PhotoModeVoxels
{
    internal static class VoxelPatches
    {
        private const int PhotoMode = 3;

        private const double UploadMilliseconds = 3;

        internal static volatile bool Enabled = true;

        private static readonly ConditionalWeakTable<MyVoxelClipmap, Task<List<IMyVoxelActorCell>>> Moves =
            new ConditionalWeakTable<MyVoxelClipmap, Task<List<IMyVoxelActorCell>>>();
        private static readonly FieldInfo LodMeshComparer = ComparerField<MyLodMesh, LodMeshId>();
        private static readonly FieldInfo VoxelPartComparer = ComparerField<MyMeshPart, VoxelPartId>();
        private static long s_uploadFrame, s_uploadStart;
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
            if (Enabled && !clipmap.IsUnloaded && IsPhotoMode(clipmap))
            {
                if (s_uploadFrame != MyCommon.FrameCounter)
                {
                    s_uploadFrame = MyCommon.FrameCounter;
                    s_uploadStart = Stopwatch.GetTimestamp();
                }
                else if ((Stopwatch.GetTimestamp() - s_uploadStart) * 1000.0 / Stopwatch.Frequency > UploadMilliseconds)
                {
                    update = default;
                    return false;
                }
            }
            return queue.TryDequeue(out update);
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
