using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Sandbox.Game.Entities;
using VRage.Render.Scene;
using VRage.Render11.Culling;
using VRage.Render11.GeometryStage.Voxel;
using VRage.Voxels.Clipmap;
using VRageMath;
using VRageRender;

namespace SE1.PhotoModeVoxels
{
    internal static class VoxelPatches
    {
        private const int PhotoMode = 3;

        internal static volatile bool Enabled = true;

        internal static void Apply(Harmony harmony)
        {
            // Compiling the patches now makes a member removed by a game update fail here instead of in a frame.
            foreach (MethodInfo method in typeof(VoxelPatches).GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                RuntimeHelpers.PrepareMethod(method.MethodHandle);

            harmony.Patch(Target(typeof(MyVoxelClipmap), nameof(MyVoxelClipmap.Update)),
                prefix: new HarmonyMethod(typeof(VoxelPatches), nameof(SetAsteroidRanges)));
            harmony.Patch(Target(typeof(MyGeometryRendererOld), nameof(MyGeometryRendererOld.ProcessCullProxies)),
                prefix: new HarmonyMethod(typeof(VoxelPatches), nameof(DropCellsBehindPlanet)));
        }

        internal static MethodInfo Target(Type type, string name)
        {
            return AccessTools.DeclaredMethod(type, name) ?? throw new MissingMethodException(type.FullName, name);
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
