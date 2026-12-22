using System;
using HarmonyLib;
using VRage.Plugins;
using VRage.Utils;

namespace SE1.PhotoModeVoxels
{
    public class Plugin : IPlugin
    {
        public void Init(object gameInstance)
        {
            var harmony = new Harmony("SE1.PhotoModeVoxels");
            try
            {
                VoxelPatches.Apply(harmony);
#if BENCH
                Bench.Apply(harmony);
#endif
                Log("Active when Voxel Quality is Photo Mode");
            }
            catch (Exception e)
            {
                harmony.UnpatchAll(harmony.Id);
                Log("Not active, the game is unchanged (game update?): " + e.GetType().Name + ": " + e.Message);
            }
        }

        public void Update()
        {
#if BENCH
            Bench.Update();
#endif
        }

        public void Dispose()
        {
        }

        internal static void Log(string message)
        {
            MyLog.Default.WriteLine("[SE1.PhotoModeVoxels] " + message);
        }
    }
}
