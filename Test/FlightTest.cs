using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using ParallelTasks;
using Sandbox.Definitions;
using Sandbox.Engine.Voxels;
using Sandbox.Engine.Voxels.Planet;
using Sandbox.Game.Entities;
using VRage;
using VRage.Entities.Components;
using VRage.FileSystem;
using VRage.Game.Components;
using VRage.Library.Collections;
using VRage.Render.Scene;
using VRage.Voxels;
using VRage.Voxels.Clipmap;
using VRageMath;
using VRageRender;
using VRageRender.Voxels;

namespace SE1.PhotoModeVoxels
{
    // Flies a camera past game asteroids and an EarthLike planet with the game's own clipmap, job queue and mesher.
    // The render actor is a stand-in, so buffer uploads and drawing are not part of the times.
    internal static class FlightTest
    {
        private const int Workers = 8;
        private static MatrixD Projection => MatrixD.CreatePerspectiveFieldOfView(MathHelper.ToRadians(105.10773), 16.0 / 9, 0.05, 20000);
        private static int s_requests, s_uploads, s_deletes;
        private static long s_triangles;
        private static int s_renderThread;
        private static Func<MyVoxelClipmap, bool> s_moving;
        private static string s_worstSteps;
        private static readonly Dictionary<string, double> s_steps = new Dictionary<string, double>();

        private sealed class Body
        {
            internal Vector3D Position;
            internal MyVoxelClipmap Clipmap;
        }

        internal static bool Run(string pluginPath, string content, string filter)
        {
            MyFileSystem.Init(content, Path.Combine(AppContext.BaseDirectory, "UserData"));
            Assembly plugin = Assembly.LoadFrom(pluginPath);
            Type patches = plugin.GetType("SE1.PhotoModeVoxels.VoxelPatches");
            FieldInfo enabled = patches.GetField("Enabled", BindingFlags.Static | BindingFlags.NonPublic);
            int plantsPerTriangle = (int)patches.GetField("PlantsPerTriangle", BindingFlags.Static | BindingFlags.NonPublic).GetRawConstantValue();
            s_moving = patches.GetMethod("IsMoving", BindingFlags.Static | BindingFlags.NonPublic).CreateDelegate<Func<MyVoxelClipmap, bool>>();
            var harmony = new Harmony("FlightTest");
            MethodInfo apply = patches.GetMethod("Apply", BindingFlags.Static | BindingFlags.NonPublic);
            harmony.Patch(AccessTools.Method(typeof(MyVoxelClipmap), "RequestCell"), prefix: new HarmonyMethod(typeof(FlightTest), nameof(CountRequest)));
            foreach (var (type, method) in new[] { (typeof(MyVoxelClipmapRing), "Update"), (typeof(MyVoxelClipmapRing), "ProcessChanges"), (typeof(MyVoxelClipmap), "ProcessUpdates"), (typeof(MyVoxelClipmapRing), "DispatchStitchingRefreshes") })
                harmony.Patch(AccessTools.Method(type, method), prefix: new HarmonyMethod(typeof(FlightTest), nameof(StepStart)), postfix: new HarmonyMethod(typeof(FlightTest), nameof(StepEnd)));
            BehaviorTest.PrepareRenderer();
            // Patching once before the first flight is what the game does. Methods that already run can miss a call when they are patched.
            apply.Invoke(null, new object[] { harmony });

            Parallel.Scheduler = new PrioritizedScheduler(Workers, false, null);
            var precalc = new MyPrecalcComponent();
            precalc.LoadData();
            precalc.Loaded = true;

            PlanetTest.Load(Path.Combine(content, "Data", "PlanetDataFiles", "EarthLike"));
            AsteroidTest.SkipMaterialNames();
            var storages = AsteroidTest.Names.Select(n => (VRage.Game.Voxels.IMyStorage)MyStorageBase.Load(File.ReadAllBytes(Path.Combine(content, "VoxelMaps", n + ".vx2")), out _)).ToArray();
            VRage.Game.Voxels.IMyStorage planet = CreatePlanet();

            Console.WriteLine($"Flights, {Workers} mesh workers. Update times are for MyVoxelClipmap.Update, all voxel maps together, without D3D work.");
            Console.WriteLine($"{"flight",-44}{"mode",-12}{"meshed/s",9}{"largest burst",14}{"Mtris built",12}{"freed/s",8}{"worst update",13}{"over 5 ms",10}{"slowest catch-up",17}");
            bool ok = true;
            Dictionary<(int, int, Vector3I), int> expected = null;
            var random = new Random(7);
            var field = Enumerable.Range(0, 70).Select(i => (Storage: storages[i % storages.Length], Position: AsteroidTest.Direction(random) * 15000 * Math.Cbrt(random.NextDouble()) + new Vector3D(i >= 40 ? 15000 : 0, 0, 0))).ToArray();
            var modes = new (string Name, int Quality, bool Plugin)[] { ("High", 2, false), ("Photo Mode", 3, false), ("plugin", 3, true) };
            Vector3D up = Vector3D.Normalize(new Vector3D(0.3, 0.8, 0.5)), side = Vector3D.CalculatePerpendicularVector(up);
            Vector3D Skim(double meters, double height)
            {
                Vector3D direction = Vector3D.Normalize(up + side * (meters / 60000));
                return direction * (PlanetTest.Height(direction) + height);
            }

            foreach (var (name, asteroids, seconds, path) in new (string, bool, double, Func<double, Vector3D>)[]
            {
                ("asteroid field, 100 m/s", true, 20, t => new Vector3D(100 * t, 0, 0)),
                ("asteroid field, 300 m/s", true, 20, t => new Vector3D(300 * t, 0, 0)),
                ("planet, 50 to 44 km up, 300 m/s", false, 20, t => Skim(0, 50000 - 300 * t)),
                ("planet, last 6 km to the ground, 300 m/s", false, 20, t => Skim(0, 6002 - 300 * t)),
                ("planet, 50 m above ground, 100 m/s", false, 20, t => Skim(100 * t, 50)),
                ("planet, 50 m above ground, 300 m/s", false, 20, t => Skim(300 * t, 50)),
            })
                foreach (var mode in modes.Where(_ => name.Contains(filter)))
                {
                    enabled.SetValue(null, mode.Plugin);
                    Memory.Start(mode.Plugin, plantsPerTriangle);
                    MyVoxelClipmapSettings.SetSettingsForGroup("Default", MyVoxelClipmapSettingsPresets.NormalSettings[mode.Quality]);
                    MyVoxelClipmapSettings.SetSettingsForGroup("Planet", MyVoxelClipmapSettingsPresets.PlanetSettings[mode.Quality]);
                    var waiting = asteroids ? field.ToList() : new List<(VRage.Game.Voxels.IMyStorage, Vector3D)>();
                    var bodies = new List<Body>();
                    if (!asteroids)
                        bodies.Add(Create(planet, new Vector3D(-PlanetTest.StorageSize / 2), "Planet"));
                    void Arrive(Vector3D camera)
                    {
                        for (int i = waiting.Count - 1; i >= 0; i--)
                            if ((waiting[i].Item2 - camera).Length() < 15000)
                            {
                                bodies.Add(Create(waiting[i].Item1, waiting[i].Item2, "Default"));
                                waiting.RemoveAt(i);
                            }
                    }
                    Arrive(path(0));
                    var settle = Stopwatch.StartNew();
                    var first = Fly(precalc, bodies, 300, _ => path(0), Arrive, true);
                    double settled = settle.Elapsed.TotalSeconds;
                    string firstSteps = s_worstSteps;
                    Report(name, mode.Name, seconds, Fly(precalc, bodies, seconds, path, Arrive, false), $"  first load {first.Item1} cells, worst update {first.Item5:F1} ms ({firstSteps}), {settled:F1} s");
                    foreach (Body body in bodies)
                        body.Clipmap.m_lastPosition = null;
                    Fly(precalc, bodies, 300, _ => path(seconds), Arrive, true);
                    Memory.Report(!asteroids);
                    ok &= Memory.Ok;
                    var loaded = bodies.SelectMany((b, i) => b.Clipmap.Rings.SelectMany(r => r.Cells.Where(c => c.Value.Cell?.Visible == true).Select(c => (Key: (i, r.Lod, c.Key), ((Cell)c.Value.Cell).Indices)))).ToDictionary(c => c.Key, c => c.Indices);
                    int missing = bodies.Count - loaded.Keys.Select(k => k.Item1).Distinct().Count();
                    if (missing > 0)
                        Console.WriteLine($"  {missing} of {bodies.Count} voxel maps have no cell on screen");
                    if (mode.Quality == 3 && !mode.Plugin)
                        expected = loaded;
                    if (mode.Plugin && !asteroids)
                    {
                        // Two flights in plain Photo Mode also differ by a few triangles, where cells of different detail are joined.
                        int worst = expected.Max(c => c.Value - loaded.GetValueOrDefault(c.Key)) / 3;
                        ok &= worst <= 100;
                        Console.WriteLine($"  planet cells on screen after the flight: {loaded.Count}, plain Photo Mode {expected.Count}, no cell misses more than {worst} triangles");
                    }
                    if (name.Contains("300 m/s") && asteroids && mode.Plugin)
                        foreach (bool on in new[] { false, true })
                        {
                            enabled.SetValue(null, on);
                            Report(name, on ? "switch on" : "switch off", 1, Fly(precalc, bodies, 300, _ => path(seconds), Arrive, true), $"  {bodies.Count(b => !b.Clipmap.Rings.Any(r => r.Cells.Values.Any(c => c.Cell?.Visible == true)))} asteroids without a cell on screen");
                        }
                    foreach (Body body in bodies)
                        body.Clipmap.Unload();
                    Fly(precalc, new List<Body>(), 0.5, path, _ => { }, false);
                }
            harmony.UnpatchAll(harmony.Id);
            return ok;
        }

        private static void Report(string name, string mode, double seconds, (int Requests, int Burst, long Triangles, int Deletes, double Worst, int Slow, double CatchUp) r, string note)
        {
            Console.WriteLine($"{name,-44}{mode,-12}{r.Requests / seconds,9:F0}{r.Burst,14}{r.Triangles / 1e6,12:F1}{r.Deletes / seconds,8:F0}{r.Worst,10:F1} ms{r.Slow,10}{r.CatchUp,15:F1} s  ({s_worstSteps}){note}");
        }

        private static (int, int, long, int, double, int, double) Fly(MyPrecalcComponent precalc, List<Body> bodies, double seconds, Func<double, Vector3D> path, Action<Vector3D> arrive, bool untilQuiet)
        {
            s_requests = s_uploads = s_deletes = 0;
            s_triangles = 0;
            s_renderThread = Environment.CurrentManagedThreadId;
            int burst = 0, slow = 0, quiet = 0;
            double worst = 0, catchUp = 0, busySince = 0;
            var clock = Stopwatch.StartNew();
            double nextGrass = 0;
            for (double now = 0; now < seconds; now = clock.Elapsed.TotalSeconds)
            {
                Vector3D camera = path(now);
                Memory.FreeFaded();
                if (now >= nextGrass)
                {
                    Memory.CountGrass(bodies.SelectMany(b => b.Clipmap.Rings.SelectMany(ring => ring.Cells.Values).Select(c => c.Cell as Cell)
                        .Where(c => c?.Visible == true && c.Lod <= 4)
                        .Select(c => (c.Lod, GrassDistance(c, camera - b.Position), c.Data.Box.HalfExtents * (1 << c.Lod), c.Data.Areas))));
                    nextGrass = now + 1;
                }
                arrive(camera);
                Parallel.RunCallbacks();
                precalc.UpdateAfterSimulation();
                int before = s_requests;
                s_steps.Clear();
                MyScene.FrameCounter++;
                long start = Stopwatch.GetTimestamp();
                TimeSpan paused = GC.GetTotalPauseDuration();
                foreach (Body body in bodies)
                {
                    MatrixD view = MatrixD.CreateTranslation(camera - body.Position);
                    body.Clipmap.Update(ref view, new BoundingFrustumD(Projection), 20000, true);
                }
                double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (ms > worst)
                {
                    worst = ms;
                    s_worstSteps = string.Join(", ", s_steps.Append(new("garbage collection", (GC.GetTotalPauseDuration() - paused).TotalMilliseconds)).Select(p => $"{p.Key} {p.Value:F0}"));
                }
                if (ms > 5)
                    slow++;
                burst = Math.Max(burst, s_requests - before);
                bool busy = bodies.Any(b => s_moving(b.Clipmap) || b.Clipmap.WorkPending || b.Clipmap.m_updateState == MyVoxelClipmap.UpdateState.Calculate);
                if (!busy)
                    busySince = clock.Elapsed.TotalSeconds;
                catchUp = Math.Max(catchUp, clock.Elapsed.TotalSeconds - busySince);
                quiet = busy ? 0 : quiet + 1;
                if (untilQuiet && quiet > 5)
                    break;
                Thread.Sleep(Math.Max(0, 16 - (int)Stopwatch.GetElapsedTime(start).TotalMilliseconds));
            }
            return (s_requests, burst, s_triangles, s_deletes, worst, slow, catchUp);
        }

        private static double GrassDistance(Cell cell, Vector3D camera) =>
            new BoundingBoxD(cell.Offset + (Vector3D)cell.Data.Box.Min * (1 << cell.Lod), cell.Offset + (Vector3D)cell.Data.Box.Max * (1 << cell.Lod)).Distance(camera);

        private static void StepStart(out long __state) => __state = Stopwatch.GetTimestamp();

        private static void StepEnd(MethodBase __originalMethod, long __state)
        {
            if (Environment.CurrentManagedThreadId == s_renderThread)
                s_steps[__originalMethod.Name] = s_steps.GetValueOrDefault(__originalMethod.Name) + Stopwatch.GetElapsedTime(__state).TotalMilliseconds;
        }

        private static void CountRequest() => Interlocked.Increment(ref s_requests);

        private static Body Create(VRage.Game.Voxels.IMyStorage storage, Vector3D position, string group)
        {
            var map = (MyVoxelMap)RuntimeHelpers.GetUninitializedObject(typeof(MyVoxelMap));
            map.m_storageInternal = storage;
            var mesher = new MyVoxelMesherComponent();
            mesher.m_container = new MyEntityComponentContainer(map);
            var clipmap = new MyVoxelClipmap(storage.Size, MatrixD.Identity, mesher, null, Vector3D.Zero, group) { VoxelRenderDataProcessorProvider = new Processors(), DoVisibilityUpdates = true };
            clipmap.BindToActor(new Actor());
            return new Body { Position = position, Clipmap = clipmap };
        }

        private sealed class Actor : IMyVoxelActor
        {
            public uint Id => 1;
            public Vector3I Size { get; set; }
            public MyVoxelActorTransitionMode TransitionMode { get; set; }
            public bool IsBatching { get; private set; }
            public event VisibilityChange CellChange { add { } remove { } }
            public event ActionRef<MatrixD> Move { add { } remove { } }
            public IMyVoxelActorCell CreateCell(Vector3D offset, int lod, bool notify) => new Cell { Offset = offset, Lod = lod };
            public void DeleteCell(IMyVoxelActorCell cell, bool notify)
            {
                Interlocked.Increment(ref s_deletes);
                Memory.FreeLater(((Cell)cell).Data.MeshBytes);
            }
            public void BeginBatch(MyVoxelActorTransitionMode? mode) => IsBatching = true;
            public void EndBatch(bool justLoaded) => IsBatching = false;
        }

        private sealed class Cell : IMyVoxelActorCell
        {
            public Vector3D Offset { get; set; }
            public int Lod { get; set; }
            public bool Visible { get; private set; }
            internal int Indices => Data.Indices;
            internal CellData Data = new CellData();
            public void UpdateMesh(ref MyVoxelRenderCellData data, ref IMyVoxelUpdateBatch batch)
            {
                s_uploads++;
                Memory.FreeLater(Data.MeshBytes);
                Data = CellData.Take(ref data);
                Memory.Add(Data.MeshBytes);
                s_triangles += data.IndexCount / 3;
            }
            public void SetVisible(bool visible, bool notify) => Visible = visible;
        }

        private sealed class CellData
        {
            internal int Indices, Vertices;
            internal readonly List<float> Areas = new List<float>();
            internal BoundingBox Box = BoundingBox.CreateInvalid();
            internal long MeshBytes => Vertices * 24L + Indices * 2L;

            // The cell gets its data through a number, because the game copies the struct in between.
            private static readonly ConcurrentDictionary<int, CellData> Waiting = new ConcurrentDictionary<int, CellData>();
            private static int s_id;

            internal int Store()
            {
                int id = Interlocked.Increment(ref s_id);
                Waiting[id] = this;
                return id;
            }

            internal static CellData Take(ref MyVoxelRenderCellData data) =>
                data.Parts != null && Waiting.TryRemove(data.Parts[0].StartIndex, out CellData cell) ? cell : new CellData();
        }

        private sealed class Processors : IMyVoxelRenderDataProcessorProvider, IMyVoxelRenderDataProcessor
        {
            private readonly CellData _cell = new CellData();
            public IMyVoxelRenderDataProcessor GetRenderDataProcessor(int vertexCount, int indexCount, int partsCount) => new Processors();
            public unsafe void AddPart(MyList<MyVertexFormatVoxelSingleData> vertices, ushort* indices, int indicesCount, MyVoxelMaterialTriple material)
            {
                _cell.Vertices += vertices.Count;
                _cell.Indices += indicesCount;
                foreach (MyVertexFormatVoxelSingleData vertex in vertices)
                    _cell.Box.Include(vertex.Position);
                for (int i = 0; i < indicesCount; i += 3)
                {
                    Vector3 a = vertices[indices[i]].Position, b = vertices[indices[i + 1]].Position, c = vertices[indices[i + 2]].Position;
                    _cell.Areas.Add(Vector3.Cross(b - a, c - a).Length() / 2);
                }
            }
            public void GetDataAndDispose(ref MyVoxelRenderCellData data)
            {
                data.Parts = new[] { new MyVoxelMeshPartIndex { StartIndex = _cell.Store() } };
                data.IndexCount = _cell.Indices;
            }
        }

        // The game's planet shape and storage. Surface materials need the game's definitions, so they are left out.
        private static unsafe VRage.Game.Voxels.IMyStorage CreatePlanet()
        {
            var harmony = new Harmony("PlanetWithoutMaterials");
            harmony.Patch(AccessTools.Method(typeof(MyPlanetStorageProvider), "ReadRange", new[] { typeof(MyVoxelDataRequest).MakeByRefType(), typeof(bool) }), prefix: new HarmonyMethod(typeof(FlightTest), nameof(OnlyContent)));
            harmony.Patch(AccessTools.Method(typeof(MyPlanetStorageProvider), "PostProcess"), prefix: new HarmonyMethod(typeof(FlightTest), nameof(Skip)));

            var faces = PlanetTest.Faces.Select((heights, i) =>
            {
                int size = (int)Math.Sqrt(heights.Length);
                var face = new MyHeightmapFace(size);
                for (int y = -1; y <= size; y++)
                    for (int x = -1; x <= size; x++)
                        face.SetValue(x, y, heights[Math.Clamp(y, 0, size - 1) * size + Math.Clamp(x, 0, size - 1)]);
                face.CreatePruningTree("face" + i);
                return face;
            }).ToArray();
            var definition = (MyPlanetGeneratorDefinition)RuntimeHelpers.GetUninitializedObject(typeof(MyPlanetGeneratorDefinition));
            definition.HillParams = new SerializableRange(-0.01f, 0.12f);
            var provider = new MyPlanetStorageProvider { StorageSize = new Vector3I(PlanetTest.StorageSize) };
            provider.Shape = new MyPlanetShapeProvider(new Vector3(PlanetTest.StorageSize / 2), 60000, definition, new MyHeightCubemap("test", faces, faces[0].Resolution), null);
            return new MyOctreeStorage(provider, provider.StorageSize);
        }

        private static bool OnlyContent(ref MyVoxelDataRequest req) => (req.RequestedData & MyStorageDataTypeFlags.Content) != 0;

        private static bool Skip() => false;
    }
}
