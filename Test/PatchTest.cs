using System;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using VRage.FileSystem;

namespace SE1.PhotoModeVoxels
{
    // Loads the built plugin and patches the real game assemblies, without starting the game.
    internal static class PatchTest
    {
        internal static bool Run(string pluginPath, string contentPath)
        {
            MyFileSystem.Init(contentPath, Path.Combine(AppContext.BaseDirectory, "UserData"));
            Assembly plugin = Assembly.LoadFrom(pluginPath);
            var harmony = new Harmony("PatchTest");
            foreach (string type in new[] { "VoxelPatches", "Bench" })
                plugin.GetType("SE1.PhotoModeVoxels." + type)?.GetMethod("Apply", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, new object[] { harmony });

            var patched = harmony.GetPatchedMethods().ToList();
            Console.WriteLine($"Plugin {plugin.GetName().Version} on .NET {Environment.Version}, Harmony {typeof(Harmony).Assembly.GetName().Version}");
            foreach (MethodBase method in patched)
            {
                Patches info = Harmony.GetPatchInfo(method);
                Console.WriteLine($"  {method.FullDescription()}: {string.Join(", ", info.Prefixes.Concat(info.Postfixes).Select(p => p.PatchMethod.Name))}");
            }
            bool ok = BehaviorTest.Run(plugin.GetType("SE1.PhotoModeVoxels.VoxelPatches").GetMethod("DropCellsBehindPlanet", BindingFlags.Static | BindingFlags.NonPublic));
            harmony.UnpatchAll(harmony.Id);
            return ok && patched.Count >= 2;
        }
    }
}
