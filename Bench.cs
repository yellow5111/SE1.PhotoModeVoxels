using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Sandbox.Game.World;
using VRage.FileSystem;
using VRage.Input;
using VRage.Render.Scene;
using VRage.Render11.Culling;
using VRage.Render11.GeometryStage.Geometry;
using VRage.Render11.GeometryStage.Voxel;
using VRage.Voxels.Clipmap;
using VRageMath;
using VRageRender;

namespace SE1.PhotoModeVoxels
{
    // Ctrl+Alt+B measures the current view with the plugin on, off and on again.
    // Ctrl+Alt+F records a flight with the plugin on, Ctrl+Alt+G one with it off.
    internal static class Bench
    {
        private const double ViewSeconds = 10, FlightSeconds = 60, CountingSeconds = 1, QuietSeconds = 5, MaxSettleSeconds = 600, LongFrame = 100;

        private enum Step { Idle, Settle, Time, Count }

        // What each part of the voxel work cost in the current frame. With the plugin on, ring_search and restitch run on a worker and do not add to the frame.
        private static readonly string[] Parts = { "clipmaps", "ring_search", "restitch", "mesh_uploads", "show_cells", "fade_and_free" };
        private static readonly long[] PartTicks = new long[6];

        private static readonly List<double> FrameTimes = new List<double>();
        private static readonly List<string> LongFrames = new List<string>();

        // Draws and triangles of voxel cells, two numbers per view type: camera, shadows, environment probe.
        private static readonly long[] Counts = new long[6];

        private static volatile Step s_step;
        private static volatile bool s_timed;
        private static bool[] s_runs;
        private static bool s_flight;
        private static int s_run, s_view, s_countedFrames, s_meshed, s_asteroids, s_planets, s_seenAsteroids, s_seenPlanets, s_emptyAsteroids, s_seenEmptyAsteroids, s_collections;
        private static long s_stepStart, s_timeStart, s_lastFrame, s_lastBusy;
        private static double s_settleSeconds;
        private static string s_folder;

        internal static void Apply(Harmony harmony)
        {
            harmony.Patch(VoxelPatches.Target(typeof(MyRender11), nameof(MyRender11.Present)), postfix: new HarmonyMethod(typeof(Bench), nameof(Presented)));
            harmony.Patch(VoxelPatches.Target(typeof(MyVoxelClipmap), nameof(MyVoxelClipmap.Update)), postfix: new HarmonyMethod(typeof(Bench), nameof(ClipmapUpdated)));
            harmony.Patch(VoxelPatches.Target(typeof(MyVoxelClipmap), nameof(MyVoxelClipmap.RequestCell)), prefix: new HarmonyMethod(typeof(Bench), nameof(CellRequested)));
            harmony.Patch(VoxelPatches.Target(typeof(MyGeometryRendererOld), nameof(MyGeometryRendererOld.ProcessCullProxies)), postfix: new HarmonyMethod(typeof(Bench), nameof(Culled)));

            foreach (MethodInfo part in Methods)
                harmony.Patch(part, prefix: new HarmonyMethod(typeof(Bench), nameof(PartStarts)), postfix: new HarmonyMethod(typeof(Bench), nameof(PartEnds)));
        }

        private static readonly MethodInfo[] Methods =
        {
            VoxelPatches.Target(typeof(MyRenderVoxelActor), nameof(MyRenderVoxelActor.UpdateQueued)),
            VoxelPatches.Target(typeof(MyVoxelClipmapRing), nameof(MyVoxelClipmapRing.Update)),
            VoxelPatches.Target(typeof(MyVoxelClipmapRing), nameof(MyVoxelClipmapRing.DispatchStitchingRefreshes)),
            VoxelPatches.Target(typeof(MyVoxelClipmap), nameof(MyVoxelClipmap.ProcessUpdates)),
            VoxelPatches.Target(typeof(MyRenderVoxelActor), nameof(MyRenderVoxelActor.EndBatch)),
            VoxelPatches.Target(typeof(MyAlphaTransition), nameof(MyAlphaTransition.Update)),
        };

        internal static void Update()
        {
            if (MySession.Static == null)
            {
                s_step = Step.Idle;
                VoxelPatches.Enabled = true;
                return;
            }

            double elapsed = Seconds(s_stepStart);
            switch (s_step)
            {
                case Step.Idle:
                    if (!MyInput.Static.IsAnyCtrlKeyPressed() || !MyInput.Static.IsAnyAltKeyPressed())
                        break;
                    if (MyInput.Static.IsNewKeyPressed(MyKeys.B))
                        Start(false, true, false, true);
                    else if (MyInput.Static.IsNewKeyPressed(MyKeys.F))
                        Start(true, true);
                    else if (MyInput.Static.IsNewKeyPressed(MyKeys.G))
                        Start(true, false);
                    break;
                case Step.Settle:
                    // While a frame hangs, no clipmap reports work, so a recent frame is needed too.
                    bool quiet = elapsed > QuietSeconds && Seconds(Interlocked.Read(ref s_lastBusy)) > QuietSeconds && Seconds(Interlocked.Read(ref s_lastFrame)) < 0.1;
                    if (quiet || elapsed > MaxSettleSeconds)
                    {
                        s_settleSeconds = elapsed;
                        if (s_flight)
                            Notify($"Fly now, {FlightSeconds} seconds.");
                        lock (FrameTimes)
                        {
                            FrameTimes.Clear();
                            LongFrames.Clear();
                            s_timeStart = 0;
                            s_timed = false;
                        }
                        Begin(Step.Time);
                    }
                    break;
                case Step.Time:
                    if (s_timed)
                    {
                        Array.Clear(Counts, 0, Counts.Length);
                        s_countedFrames = 0;
                        Begin(Step.Count);
                    }
                    break;
                case Step.Count:
                    if (elapsed > CountingSeconds)
                    {
                        s_step = Step.Idle;
                        Write();
                        if (++s_run < s_runs.Length)
                            StartRun();
                        else
                            VoxelPatches.Enabled = true;
                    }
                    break;
            }
        }

        private static void Start(bool flight, params bool[] runs)
        {
            s_view++;
            s_run = 0;
            s_flight = flight;
            s_runs = runs;
            StartRun();
        }

        private static void StartRun()
        {
            VoxelPatches.Enabled = s_runs[s_run];
            Notify($"{Name()}, plugin {(s_runs[s_run] ? "on" : "off")}. Waiting until all terrain is loaded. Do not move.");
            Begin(Step.Settle);
        }

        private static string Name() => $"{(s_flight ? "Flight" : "View")} {s_view}, run {s_run + 1} of {s_runs.Length}";

        private static void Begin(Step step)
        {
            s_stepStart = Stopwatch.GetTimestamp();
            s_step = step;
        }

        private static double Seconds(long since)
        {
            return (Stopwatch.GetTimestamp() - since) / (double)Stopwatch.Frequency;
        }

        private static void Write()
        {
            s_folder ??= Path.Combine(MyFileSystem.UserDataPath, "PhotoModeVoxels", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            Directory.CreateDirectory(s_folder);
            string file = Path.Combine(s_folder, "results.csv"), longFile = Path.Combine(s_folder, "long-frames.csv");
            if (!File.Exists(file))
            {
                File.WriteAllText(file, "view,run,kind,plugin,voxel_quality,width,height,settle_s,settled,asteroids,asteroids_not_shown,planets,frames,avg_ms,median_ms,p99_ms,longest_ms,frames_over_100ms,seconds_in_those,camera_draws,camera_tris,shadow_draws,shadow_tris,probe_draws,probe_tris,ram_mb\n");
                File.WriteAllText(longFile, $"view,run,plugin,at_s,frame_ms,{string.Join(",", Parts.Select(p => p + "_ms"))},cells_requested,garbage_collections\n");
            }

            double[] times;
            string[] longFrames;
            lock (FrameTimes)
            {
                times = FrameTimes.OrderBy(t => t).ToArray();
                longFrames = LongFrames.ToArray();
            }
            if (times.Length == 0)
                times = new[] { double.NaN };
            string plugin = s_runs[s_run] ? "on" : "off";
            Vector2I size = MyRender11.ViewportResolution;
            var row = new List<object>
            {
                s_view, s_run + 1, s_flight ? "flight" : "view", plugin, MyRender11.Settings.User.VoxelQuality, size.X, size.Y,
                s_settleSeconds.ToString("F1"), s_settleSeconds <= MaxSettleSeconds, s_seenAsteroids, s_seenEmptyAsteroids, s_seenPlanets, times.Length,
                times.Average().ToString("F3"), times[times.Length / 2].ToString("F3"), times[times.Length * 99 / 100].ToString("F3"),
                times[times.Length - 1].ToString("F1"), times.Count(t => t > LongFrame), (times.Where(t => t > LongFrame).Sum() / 1000).ToString("F2")
            };
            row.AddRange(Counts.Select(c => (object)(c / Math.Max(s_countedFrames, 1))));
            row.Add(Process.GetCurrentProcess().PrivateMemorySize64 >> 20);
            File.AppendAllText(file, string.Join(",", row) + "\n");
            File.AppendAllLines(longFile, longFrames.Select(l => $"{s_view},{s_run + 1},{plugin},{l}"));

            if (!s_flight)
                MyRenderProxy.TakeScreenshot(Vector2.One, Path.Combine(s_folder, $"view{s_view}-run{s_run + 1}-{plugin}.png"), false, true, false);
            if (s_run + 1 == s_runs.Length)
                Notify($"{Name()} done: {file}");
        }

        private static void Notify(string text)
        {
            Plugin.Log(text);
            Sandbox.Game.Gui.MyHud.Notifications?.Add(new Sandbox.Game.Gui.MyHudNotificationDebug(text, 5000, level: Sandbox.Game.Gui.MyNotificationLevel.Normal));
        }

        private static void Presented()
        {
            long now = Stopwatch.GetTimestamp();
            double ms = (now - s_lastFrame) * 1000.0 / Stopwatch.Frequency;
            if (ms > LongFrame)
                Interlocked.Exchange(ref s_lastBusy, now);
            int collections = GC.CollectionCount(0);
            if (s_step == Step.Time)
                lock (FrameTimes)
                {
                    // The first frame only starts the clock, because it began before the timing did.
                    if (s_timeStart == 0)
                        s_timeStart = now;
                    else if (!s_timed)
                    {
                        FrameTimes.Add(ms);
                        if (ms > LongFrame)
                            LongFrames.Add($"{Seconds(s_timeStart):F2},{ms:F1},{string.Join(",", PartTicks.Select(t => (t * 1000.0 / Stopwatch.Frequency).ToString("F1")))},{s_meshed},{collections - s_collections}");
                        s_timed = Seconds(s_timeStart) > (s_flight ? FlightSeconds : ViewSeconds);
                    }
                }
            else if (s_step == Step.Count)
                s_countedFrames++;

            Array.Clear(PartTicks, 0, PartTicks.Length);
            s_meshed = 0;
            s_collections = collections;
            s_seenAsteroids = s_asteroids;
            s_seenPlanets = s_planets;
            s_seenEmptyAsteroids = s_emptyAsteroids;
            s_asteroids = s_planets = s_emptyAsteroids = 0;
            Interlocked.Exchange(ref s_lastFrame, now);
        }

        private static void PartStarts(out long __state) => __state = Stopwatch.GetTimestamp();

        private static void PartEnds(MethodBase __originalMethod, long __state)
        {
            Interlocked.Add(ref PartTicks[Array.IndexOf(Methods, __originalMethod)], Stopwatch.GetTimestamp() - __state);
        }

        private static void CellRequested() => Interlocked.Increment(ref s_meshed);

        private static void ClipmapUpdated(MyVoxelClipmap __instance)
        {
            if (__instance.SettingsGroup == "Planet")
                s_planets++;
            else
            {
                s_asteroids++;
                // The renderer also hides cells that are smaller than about 4 pixels.
                if (s_step == Step.Count && !VoxelPatches.IsMoving(__instance)
                    && !__instance.Rings.Any(r => r.Cells.Any(c => c.Value.Cell is MyVoxelCellComponent cell && cell.Visible && !cell.IsCulled)))
                    s_emptyAsteroids++;
            }
            if (VoxelPatches.IsMoving(__instance) || __instance.WorkPending || __instance.m_updateState == MyVoxelClipmap.UpdateState.Calculate)
                Interlocked.Exchange(ref s_lastBusy, Stopwatch.GetTimestamp());
        }

        // Counted in its own second, because counting costs more when there are more cells.
        private static void Culled(MyCullQuery cullQuery)
        {
            if (s_step != Step.Count)
                return;

            int slot;
            MyDrawSubmesh.MySubmeshFlags flag;
            switch (cullQuery.ViewType)
            {
                case MyViewType.Main: slot = 0; flag = MyDrawSubmesh.MySubmeshFlags.Gbuffer; break;
                case MyViewType.EnvironmentProbe: slot = 4; flag = MyDrawSubmesh.MySubmeshFlags.Forward; break;
                default: slot = 2; flag = MyDrawSubmesh.MySubmeshFlags.Depth; break;
            }

            foreach (var proxy in cullQuery.Results.CullProxies)
            {
                if (!(proxy.Parent is MyVoxelCellComponent) || proxy.RenderableProxies == null)
                    continue;
                foreach (var part in proxy.RenderableProxies)
                {
                    if ((part.DrawSubmesh.Flags & flag) == 0)
                        continue;
                    Interlocked.Increment(ref Counts[slot]);
                    Interlocked.Add(ref Counts[slot + 1], part.DrawSubmesh.IndexCount / 3);
                }
            }
        }
    }
}
