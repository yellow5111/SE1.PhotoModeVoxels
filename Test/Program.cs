using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

namespace SE1.PhotoModeVoxels
{
    // Usage: LodTest <game folder> <path to libVRageNative.so on Linux, or - on Windows> <plugin dll> [part of a flight name, to fly only]
    internal static class Program
    {
        private static int Main(string[] args)
        {
            string bin64 = Path.Combine(args[0], "Bin64");
            AssemblyLoadContext.Default.Resolving += (context, name) =>
            {
                string path = Path.Combine(bin64, name.Name + ".dll");
                return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
            };
            AssemblyLoadContext.Default.ResolvingUnmanagedDll += (_, name) =>
                name == "VRage.Native.dll" ? NativeLibrary.Load(args[1] == "-" ? Path.Combine(bin64, name) : args[1]) : IntPtr.Zero;
            if (args[1] != "-")
            {
                var init = Marshal.GetDelegateForFunctionPointer<NativeInit>(NativeLibrary.GetExport(NativeLibrary.Load(args[1]), "Init"));
                init(Path.Combine(bin64, "VRage.Native.dll"), Path.Combine(AppContext.BaseDirectory, "VRage.Native.sidecar.so"));
            }

            if (args.Length > 3)
                return FlightTest.Run(Path.GetFullPath(args[2]), Path.Combine(args[0], "Content"), args[3]) ? 0 : 1;

            bool passed = PatchTest.Run(Path.GetFullPath(args[2]), Path.Combine(args[0], "Content"));
            passed &= MeshIndexTest.Run(System.Reflection.Assembly.LoadFrom(Path.GetFullPath(args[2])).GetType("SE1.PhotoModeVoxels.VoxelPatches"));
            passed &= MemoryTest.Run(System.Reflection.Assembly.LoadFrom(Path.GetFullPath(args[2])).GetType("SE1.PhotoModeVoxels.VoxelPatches"), Path.Combine(args[0], "Content"));
            passed &= RangeTest.Run();
            passed &= AsteroidTest.Run(Path.Combine(args[0], "Content", "VoxelMaps"));
            passed &= PlanetTest.Run(Path.Combine(args[0], "Content", "Data", "PlanetDataFiles", "EarthLike"));
            Console.WriteLine(passed ? "\nPASS" : "\nFAIL");
            return passed ? 0 : 1;
        }

        private delegate void NativeInit(string dllPath, string sidecarPath);
    }
}
