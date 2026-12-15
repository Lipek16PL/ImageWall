# ImageWall 4.1.2

An SCP:SL 15.0 / LabAPI 2 plugin for displaying images and animated GIFs as mosaics of in-game objects. Placements are stored on disk and restored when a round starts.

Author: [Lipek16PL](https://github.com/Lipek16PL)

## Language

The plugin commands, messages, and this README are in English. ImageWall currently has no Polish translation or `Language` setting.

## Installation

1. Use the SCP:SL `public-beta` 15.0 server files. Copy the server's `SCPSL_Data\Managed` DLLs into this project's `Managed` folder, including `netstandard.dll`. Do not use DLLs from SCP:SL 14.x.
2. Build with `dotnet build ImageWall.csproj -c Release`. The plugin is written to `Build\ImageWall.dll`.
3. Copy the DLL to `LabAPI\plugins\global\` (or the folder for the relevant server port), then restart the server.
4. Put PNG, JPG, or GIF files in `LabAPI\configs\...\ImageWall\images\`. New image files do not require a restart.

Commands are run in the in-game Remote Admin console. LabAPI 2.0.0 or later is required. The plugin uses its own GIF decoder and the `System.Text.Json` assembly shipped with SCP:SL 15.0; it has no additional runtime dependencies.

## Commands

```text
img files                                  List image files
img set logo.png                          Place on the wall/floor you are looking at
img here logo.png                         Place 2.5 m in front of you
img set logo.png 64 0.04                   64 px wide; 4 cm pixels (2.56 m image)
img set anim.gif 24 0.08                   GIF using its embedded frame timing
img list                                   List saved placements
img info <name>                            Show placement and image details
img remove <name>                          Remove a saved placement
img reload                                 Reload saved images from disk
img room                                   Show the current room and persistence suitability
img status                                 Show save path, counts, and spawn results
```

### Moving and editing

```text
img grab <name> [distance]                 Hold an image in front of you
img drop                                   Place and save it at the new location
img nudge <name> up|down|left|right|forward|back [meters=0.1]
img rotate <name> <yaw> [pitch] [roll]
img scale <name> 1.5                       Enlarge (0.5 makes it smaller)
img hide <name> / img show <name>
img set logo.png name=logo_hall             Save the same file at multiple locations
```

### Image options

Options are written as `key=value`:

| Option | Description |
|---|---|
| `tol=6` | Merge nearby colors in static images. `tol=0` keeps only identical colors. |
| `q=1` | Color quantization; static images use full color by default, GIFs default to `q=4`. |
| `dither=1` | Ordered dithering; improves photos at the cost of more objects. |
| `sharp=0.25` | Edge sharpening (`0` disables it; maximum `2`). |
| `b=1.1` / `c=1.1` | Brightness / contrast. |
| `two=1` | Make the image visible from both sides. `2s=1` is also accepted. |
| `abs=1` | Save an absolute world position; only use this with the same map layout every round. |

Use `img style <name> tol=3 b=1.2` to change the appearance of an existing placement.

## Placement persistence

Placements are saved in `placements.json` inside the plugin's `ImageWall` configuration directory. `img status` prints the exact path and saved-entry count. Each successful placement/edit is serialized and checked before it is written to a temporary file, then atomically replaces the previous file; the previous version is kept as `placements.json.bak`. Save failures are logged and reported instead of being presented as successful.

SCP:SL generates a different map layout each round. The plugin therefore stores images relative to a named room when possible:

- **A uniquely named room:** the image returns to that room at the saved relative position.
- **Surface:** stored as an absolute position because its layout is fixed.
- **Unnamed room or corridor:** cannot be reliably restored on a randomized map. Use a named room, or `abs=1` only if the map layout is identical every round.
- **Several rooms with the same name:** the image can return to another matching instance. `img room` and `img list` help diagnose this.

On each round start, the plugin waits for map generation to settle before restoring placements. It also attempts restoration when enabled after the map has already loaded.

## Performance and configuration

The plugin limits image object counts and GIF update rates to reduce network load. If an image exceeds its configured object limit, it first adjusts color merging and then reduces resolution while preserving the physical image size.

`config.yml` is created on first launch. Important settings include `max_objects_static` (6000), `max_objects_animated` (1500), `total_object_budget` (25000), `default_tol` (6), `default_quant_animated` (4), `anim_threshold` (8), `spawn_per_frame` (60), `changes_per_frame` (150), `max_changes_per_second` (3000), `max_width_static` (128), `max_width_animated` (48), `max_frames` (120), and `allowed_user_ids` (empty means any Remote Admin user).

## Troubleshooting

- Image missing after restart or round change: run `img status` and `img list`; check the reported save path and whether the room exists in the current map.
- Placement cannot be saved in an unnamed room: use a named room or a fixed map layout with `abs=1`.
- Nothing was hit: aim at a wall/floor within 15 m, or use `img here`.
- Image is too dark or bright: try `img style <name> b=1.3 c=1.1`.
- GIF is too slow: reduce its width or increase `max_changes_per_second` carefully.
- Build errors: make sure the `Managed` DLLs match the server version.

You can report any bugs or errors on Discord.
https://discord.gg/jdHfyXeWGH

