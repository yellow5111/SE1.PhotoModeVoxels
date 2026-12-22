using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using HarmonyLib;
using Sandbox.Game.World;
using VRage.FileSystem;
using VRage.Input;
using VRage.Render.Scene;
using VRage.Render11.Culling;
using VRage.Voxels.Clipmap;
using VRageMath;
using VRageRender;

namespace SE1.PhotoModeVoxels
{
    // Ctrl+Alt+B measures the current view with the plugin on, off and on again.
    internal static class Bench
    {
        private const double TimingSeconds = 10, CountingSeconds = 1, QuietSeconds = 3, MaxSettleSeconds = 300;

        private enum Step { Idle, Settle, Time, Count }

        private static readonly bool[] Runs = { true, false, true };
        private static readonly List<double> FrameTimes = new List<double>();
        // Draws and triangles of voxel cells, two numbers per view type: camera, shadows, environment probe.
        private static readonly long[] Counts = new long[6];

        private static volatile Step s_step;
        private static int s_run, s_view, s_countedFrames;
        private static long s_stepStart, s_lastFrame, s_lastMeshing;
        private static double s_settleSeconds;
        private static string s_folder;

        internal static void Apply(Harmony harmony)
        {
            harmony.Patch(VoxelPatches.Target(typeof(MyRender11), nameof(MyRender11.Present)), postfix: new HarmonyMethod(typeof(Bench), nameof(Presented)));
            harmony.Patch(VoxelPatches.Target(typeof(MyVoxelClipmap), nameof(MyVoxelClipmap.Update)), postfix: new HarmonyMethod(typeof(Bench), nameof(ClipmapUpdated)));
            harmony.Patch(VoxelPatches.Target(typeof(MyGeometryRendererOld), nameof(MyGeometryRendererOld.ProcessCullProxies)), postfix: new HarmonyMethod(typeof(Bench), nameof(Culled)));
        }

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
                    if (MyInput.Static.IsAnyCtrlKeyPressed() && MyInput.Static.IsAnyAltKeyPressed() && MyInput.Static.IsNewKeyPressed(MyKeys.B))
                    {
                        s_view++;
                        s_run = 0;
                        StartRun();
                    }
                    break;
                case Step.Settle:
                    if (elapsed > QuietSeconds && Seconds(Interlocked.Read(ref s_lastMeshing)) > QuietSeconds || elapsed > MaxSettleSeconds)
                    {
                        s_settleSeconds = elapsed;
                        lock (FrameTimes)
                            FrameTimes.Clear();
                        Begin(Step.Time);
                    }
                    break;
                case Step.Time:
                    if (elapsed > TimingSeconds)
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
                        if (++s_run < Runs.Length)
                            StartRun();
                    }
                    break;
            }
        }

        private static void StartRun()
        {
            VoxelPatches.Enabled = Runs[s_run];
            Notify($"View {s_view}, run {s_run + 1} of {Runs.Length}: plugin {(Runs[s_run] ? "on" : "off")}. Do not move.");
            Begin(Step.Settle);
        }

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
            string file = Path.Combine(s_folder, "results.csv");
            if (!File.Exists(file))
                File.WriteAllText(file, "view,run,plugin,voxel_quality,width,height,settle_s,settled,frames,avg_ms,median_ms,p99_ms,camera_draws,camera_tris,shadow_draws,shadow_tris,probe_draws,probe_tris,ram_mb\n");

            double[] times;
            lock (FrameTimes)
                times = FrameTimes.OrderBy(t => t).ToArray();
            if (times.Length == 0)
                times = new[] { double.NaN };
            Vector2I size = MyRender11.ViewportResolution;
            var row = new List<object>
            {
                s_view, s_run + 1, Runs[s_run] ? "on" : "off", MyRender11.Settings.User.VoxelQuality, size.X, size.Y,
                s_settleSeconds.ToString("F1"), s_settleSeconds <= MaxSettleSeconds, times.Length,
                times.Average().ToString("F3"), times[times.Length / 2].ToString("F3"), times[times.Length * 99 / 100].ToString("F3")
            };
            row.AddRange(Counts.Select(c => (object)(c / Math.Max(s_countedFrames, 1))));
            row.Add(Process.GetCurrentProcess().PrivateMemorySize64 >> 20);
            File.AppendAllText(file, string.Join(",", row) + "\n");

            MyRenderProxy.TakeScreenshot(Vector2.One, Path.Combine(s_folder, $"view{s_view}-run{s_run + 1}-{(Runs[s_run] ? "on" : "off")}.png"), false, true, false);
            if (s_run + 1 == Runs.Length)
                Notify($"View {s_view} done: {file}");
        }

        private static void Notify(string text)
        {
            Plugin.Log(text);
            Sandbox.Game.Gui.MyHud.Notifications?.Add(new Sandbox.Game.Gui.MyHudNotificationDebug(text, 5000, level: Sandbox.Game.Gui.MyNotificationLevel.Normal));
        }

        private static void Presented()
        {
            long now = Stopwatch.GetTimestamp();
            if (s_step == Step.Time)
                lock (FrameTimes)
                    FrameTimes.Add((now - s_lastFrame) * 1000.0 / Stopwatch.Frequency);
            else if (s_step == Step.Count)
                s_countedFrames++;
            s_lastFrame = now;
        }

        private static void ClipmapUpdated(MyVoxelClipmap __instance)
        {
            if (__instance.WorkPending || __instance.m_updateState == MyVoxelClipmap.UpdateState.Calculate)
                Interlocked.Exchange(ref s_lastMeshing, Stopwatch.GetTimestamp());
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
