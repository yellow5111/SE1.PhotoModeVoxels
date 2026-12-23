using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Sandbox.Engine.Voxels.Planet;
using Sandbox.Game.Entities;
using VRage;
using VRage.Entities.Components;
using VRage.Game.Components;
using VRage.Render.Scene;
using VRage.Render11.Culling;
using VRage.Render11.GeometryStage.Voxel;
using VRage.Voxels.Clipmap;
using VRageMath;
using VRageRender;

namespace SE1.PhotoModeVoxels
{
    // Runs the patches on real game objects.
    internal static class BehaviorTest
    {
        // Stands in for the window and system layer, which the game's static constructors ask for.
        public class Stub : DispatchProxy
        {
            protected override object Invoke(MethodInfo method, object[] args)
            {
                Type type = method.ReturnType;
                return type.IsInterface ? Create(type, typeof(Stub)) : type.IsValueType && type != typeof(void) ? Activator.CreateInstance(type) : null;
            }
        }

        internal static void PrepareRenderer()
        {
            typeof(MyVRage).GetProperty("Platform").SetValue(null, DispatchProxy.Create<IVRagePlatform, Stub>());
            MyRender11.ViewportResolution = new Vector2I(3840, 2160);
        }

        internal static bool Run(MethodInfo dropCells)
        {
            PrepareRenderer();
            bool ranges = Check("only Photo Mode ranges change", RangesChange());
            bool rings = Check("every spot stays covered by one cell while ranges and camera change", RingsStayComplete());
            bool cells = Check("only planet cells behind the horizon are dropped, only in Photo Mode, only for the camera", CellsAreDropped(dropCells));
            bool sizes = Check("no asteroid is too far away for its cell size", AsteroidsStayVisible());
            return ranges && rings && cells && sizes;
        }

        private static bool Check(string name, bool ok)
        {
            Console.WriteLine($"  {(ok ? "ok   " : "WRONG")} {name}");
            return ok;
        }

        private static T Empty<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

        private static MyVoxelClipmap Clipmap(int size, string group, int quality, MyVoxelMesherComponent mesher = null)
        {
            MyVoxelClipmapSettings.SetSettingsForGroup(group, (group == "Planet" ? MyVoxelClipmapSettingsPresets.PlanetSettings : MyVoxelClipmapSettingsPresets.NormalSettings)[quality]);
            return new MyVoxelClipmap(new Vector3I(size), MatrixD.Identity, mesher ?? new MyVoxelMesherComponent(), null, Vector3D.Zero, group);
        }

        private static void Update(MyVoxelClipmap clipmap, double fov)
        {
            MatrixD view = MatrixD.Identity;
            clipmap.Update(ref view, new BoundingFrustumD(MatrixD.CreatePerspectiveFieldOfView(MathHelper.ToRadians(fov), 16.0 / 9, 0.05, 20000)), 20000, true);
        }

        private static bool RangesChange()
        {
            bool ok = true;
            foreach (string group in new[] { "Default", "Planet" })
                for (int quality = 0; quality < 4; quality++)
                {
                    MyVoxelClipmap clipmap = Clipmap(4096, group, quality);
                    int[] before = (int[])clipmap.Ranges.Clone();
                    Update(clipmap, 70);
                    ok &= clipmap.Ranges.SequenceEqual(before) != (group == "Default" && quality == 3);
                    for (int i = 1; i < clipmap.Ranges.Length; i++)
                        ok &= clipmap.Ranges[i] >= clipmap.Ranges[i - 1];
                }
            return ok;
        }

        private static bool RingsStayComplete()
        {
            const int size = 2048;
            var random = new Random(5);
            MyVoxelClipmap clipmap = Clipmap(size, "Default", 3);
            for (int step = 0; step < 60; step++)
            {
                Update(clipmap, 1 + random.NextDouble() * 110);
                var camera = new Vector3L(random.Next(-6000, 8000), random.Next(-6000, 8000), random.Next(-6000, 8000));
                foreach (MyVoxelClipmapRing ring in clipmap.Rings)
                    ring.Update(camera);
                foreach (MyVoxelClipmapRing ring in clipmap.Rings)
                    ring.ProcessChanges();
                for (int i = 0; i < 300; i++)
                {
                    var spot = new Vector3I(random.Next(size), random.Next(size), random.Next(size));
                    if (clipmap.Rings.Count(ring => ring.Cells.ContainsKey(spot >> 5 + ring.Lod)) != 1)
                        return false;
                }
            }
            return true;
        }

        // The renderer hides a cell that covers less than about 4 x 4 pixels, even if its neighbors are visible too.
        private static bool AsteroidsStayVisible()
        {
            const double fov = 105.10773;
            MatrixD projection = MatrixD.CreatePerspectiveFieldOfView(MathHelper.ToRadians(fov), 16.0 / 9, 0.05, 20000);
            MyRender11.Environment.Matrices.Projection = projection;
            MyVoxelClipmap clipmap = Clipmap(4096, "Default", 3);
            Update(clipmap, fov);
            bool ok = true;
            for (int lod = 0; lod < 5; lod++)
            {
                var actor = Empty<MyActor>();
                actor.VolumeExtent = 32 << lod;
                var cell = Empty<MyVoxelCellComponent>();
                cell.Owner = actor;
                double hidden = 100;
                while (!cell.CheckDistanceCulling((float)(hidden * hidden)))
                    hidden += 100;
                double needed = lod < 4 ? clipmap.Ranges[lod] : 30000;
                ok &= needed < hidden;
                Console.WriteLine($"      LOD {lod} cells are hidden from {hidden} m, the plugin uses them up to {needed} m");
            }
            return ok;
        }

        private static bool CellsAreDropped(MethodInfo dropCells)
        {
            var shape = Empty<MyPlanetShapeProvider>();
            shape.InnerRadius = 59400;
            var provider = Empty<MyPlanetStorageProvider>();
            provider.Shape = shape;
            var planet = Empty<MyPlanet>();
            planet.Provider = provider;
            var mesher = new MyVoxelMesherComponent();
            mesher.m_container = new MyEntityComponentContainer(planet);

            var camera = new Vector3D(0, 60000, 0);
            BoundingBoxD near = Box(new Vector3D(3000, 59900, 0)), behind = Box(new Vector3D(0, -59900, 0)), mountain = Box(new Vector3D(20000, 59200, 0));
            bool Dropped(string group, int quality, MyViewType view, params BoundingBoxD[] expected)
            {
                var actor = Empty<MyRenderVoxelActor>();
                actor.m_clipmap = Clipmap(262144, group, quality, mesher);
                var query = new MyCullQuery { ViewType = view, ViewOrigin = camera };
                foreach (BoundingBoxD box in new[] { near, behind, mountain, behind })
                {
                    var owner = Empty<MyActor>();
                    owner.m_aabb = box;
                    var cell = Empty<MyVoxelCellComponent>();
                    cell.m_voxel = actor;
                    cell.Owner = owner;
                    query.Results.CullProxies.Add(new MyCullProxy { Parent = cell });
                    query.Results.CullProxiesContained.Add(false);
                }
                dropCells.Invoke(null, new object[] { query });
                Console.WriteLine($"       {group}, quality {quality}, {view}: kept {query.Results.CullProxies.Count} of 4");
                return query.Results.CullProxiesContained.Count == expected.Length
                    && query.Results.CullProxies.Select(p => p.Parent.Owner.WorldAabb.Center.X).OrderBy(x => x).SequenceEqual(expected.Select(b => b.Center.X).OrderBy(x => x));
            }

            return Dropped("Planet", 3, MyViewType.Main, near, mountain)
                & Dropped("Planet", 2, MyViewType.Main, near, behind, mountain, behind)
                & Dropped("Default", 3, MyViewType.Main, near, behind, mountain, behind)
                & Dropped("Planet", 3, MyViewType.ShadowCascade, near, behind, mountain, behind);

            static BoundingBoxD Box(Vector3D center) => new BoundingBoxD(center - 500, center + 500);
        }
    }
}
