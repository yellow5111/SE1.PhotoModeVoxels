# Photo Mode Voxels

Space Engineers 1 plugin for the SE1 Plugin Loader. It makes the graphics option Voxel Quality: Photo Mode cheaper to draw.

It does two things, and only while Voxel Quality is Photo Mode:

- Photo Mode draws every asteroid at full detail, up to 128 km away. The plugin keeps full detail until a voxel of the next detail level is smaller than one pixel. The distance follows your resolution, field of view and zoom.
- Photo Mode draws planet terrain that is behind the horizon. The plugin leaves out terrain cells that the planet itself hides from the camera. Shadows still use them.

Only drawing changes. Voxel data, physics, saves and multiplayer are not touched. If a game update changes the code that the plugin patches, the plugin writes one line to the game log and leaves the game unchanged.

## Build

    dotnet build -c Release -p:Bin64="<game folder>/Bin64"

## Test without the game

    dotnet run -c Release --project Test -p:Bin64="<game folder>/Bin64" -- "<game folder>" <libVRageNative.so, or - on Windows> bin/Release/SE1.PhotoModeVoxels.dll

## Measure in the game

1. Build with `-p:Bench=true`. The DLL is in `bin/Bench`. Load it instead of the normal one.
2. Turn off vertical sync and set Voxel Quality to Photo Mode.
3. Load a world, go to the view you want to measure and stop moving. Do not pause the game, because paused terrain does not change detail.
4. Press Ctrl+Alt+B and wait for the "done" message. The plugin measures the view with its changes on, off and on again, and takes a screenshot each time.
5. Repeat step 4 for each view.

The results are in `PhotoModeVoxels/<date>/results.csv` in the game's user data folder, next to the screenshots.
