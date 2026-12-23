# Photo Mode Voxels

Space Engineers 1 plugin for the SE1 Plugin Loader. It makes the graphics option Voxel Quality: Photo Mode cheaper to draw.

It does this only while Voxel Quality is Photo Mode:

- Photo Mode draws every asteroid at full detail, up to 128 km away. The plugin keeps full detail until a voxel of the next detail level is smaller than one pixel. The distance follows your resolution, field of view and zoom.
- Photo Mode draws planet terrain that is behind the horizon. The plugin leaves out terrain cells that the planet itself hides from the camera. Shadows still use them.
- When the camera moves, the game searches for new terrain cells, starts their jobs, frees the old cells and joins detail levels in one long frame. The plugin does this on another thread and removes a slow count of all cells from the joining step.
- The game uploads all finished terrain in one frame. The plugin starts no more uploads in a frame after 3 ms, and the old terrain stays visible until the new terrain is complete.
- Photo Mode has grass much farther away than High. When grass needs more than a tenth of the video memory that the game may use, the plugin leaves out the farthest grass.
- When old terrain has faded out, the game frees thousands of cells in one frame. The plugin starts no more in a frame after 3 ms.

Two fixes work in every Voxel Quality:

- The game reserves memory for grass by the area of a terrain cell, but draws at most 24 plants on a triangle. Photo Mode has grass on large distant cells, so with high grass settings almost empty buffers filled over 20 GB of video memory. The plugin reserves only what the triangles can use. No plant is lost.
- The game gives all loaded voxel meshes the same hash code, so it walks through all of them each time it adds, draws or removes one. With tens of thousands of meshes, removing a few thousand of them stopped the game for seconds. The plugin gives each mesh its own hash code.

Only drawing changes. Voxel data, physics, saves and multiplayer are not touched. If a game update changes the code that the plugin patches, the plugin writes one line to the game log and leaves the game unchanged.

## Build

    dotnet build -c Release -p:Bin64="<game folder>/Bin64"

## Test without the game

    dotnet run -c Release --project Test -p:Bin64="<game folder>/Bin64" -- "<game folder>" <libVRageNative.so, or - on Windows> bin/Release/SE1.PhotoModeVoxels.dll

Add part of a flight name, such as `"planet, last 6 km"` or `"asteroid field"`, to simulate that flight and compare High, plain Photo Mode and the plugin.

## Measure in the game

1. Build with `-p:Bench=true`. The DLL is in `bin/Bench`. Load it instead of the normal one.
2. Turn off vertical sync and set Voxel Quality to Photo Mode.
3. Load a world. Do not pause the game, because paused terrain does not change detail.
4. For a still view, stop moving and press Ctrl+Alt+B. The plugin waits until the terrain is loaded, then measures with its changes on, off and on again.
5. For a flight, press Ctrl+Alt+F. Wait for "Fly now" and fly for 60 seconds.
6. To stop early, press the same keys again. The plugin then stays on. Loading takes at most 60 seconds.

The results are in `PhotoModeVoxels/<date>` in the game's user data folder. `results.csv` has one line for each run, and `long-frames.csv` has one line for each frame over 100 ms, with the time spent in each part of the voxel work. The `clipmaps` time includes `ring_search`, `restitch`, `mesh_uploads` and `show_cells`. With the plugin on, `ring_search` and `restitch` run on another thread and do not add to the frame.

`memory.csv` has one line per second with the video memory (used, budget, and the part outside the card), grass, terrain and loaded cells.

Clouds move between the screenshots, so compare terrain and asteroids only, not every pixel.
