# Source 1 terrain and vision

Start with the [mapper guide](mappers.md) for a Windows download, client configuration and a map with two adjacent grids. Use `--stdio --vmf FILE` for copy-only editing without an editor. The following sections describe the optional editor connection and the terrain workflow shared by both modes.

This fork extends the C# server and CLI on the develop branch. The tray app and CLI expose the same terrain commands in Auto or Shell mode. The clipboard and camera are local to the editor session. Do not share a mutable session with another agent.

## 1. Connect

On Windows, start the CLI on the same desktop as Hammer++. Pass the numeric process ID when more than one editor is running.

```powershell
hammer-mcp-cli.exe --stdio --pid 1234 --adapter
hammer-mcp-cli.exe --stdio --auto --adapter
```

Choose one command. With `--auto` the CLI waits for a single eligible editor, stays attached to that process and follows the same installation after a restart. An explicit PID never follows a recycled process ID. The CLI's optional `--adapter` flag connects the existing native adapter on supported standalone builds. Keep the matching native folder from this release. Native terrain uses the adapter in Auto mode and is gated by editor build and DLL fingerprint. Omit the adapter for shell-only editing.

Start with `hammer_status`. Check the process ID, family, full VMF path, saved map version, shell channel and live edit permission. Use a disposable document for first use. Never drive dialogs while someone is working in the same editor.

## 2. See the area

Use `viewport_live` to try the visible camera view or render the live scene from the current camera if the editor is minimized or its surface is blank. Check `actualViewport` in the first text block. Use `source="scene"` to bypass capture. [Workshop tools](workshop.md) cover spatial queries, solids, entities, assets and copy operations.

- With `hammer_status.adapter.liveScene` in Auto mode, use [scene_live, scene_watch and liveScene views](native-terrain.md#live-scene) for unsaved polygons, entity placements and terrain. These reads work while minimized.
- `camera_tour` with `action="baseline"`, a short `id` and 1–6 named views stores the actual camera images. Use `action="compare"` with the same ID in the same server to get paired frames, or `forget` to free them. The tour returns to the original pose. Keep the viewport arrangement and FOV fixed. If a render surface is blank or hidden, use the geometry preview.
- `hammer_pick` intersects a camera ray with saved brush and displacement triangles. At the center no FOV is needed. Off-center coordinates are normalized to 0..1 and require the actual horizontal FOV and viewport aspect ratio. Set `liveScene=true` for unsaved brush and grid geometry. The ray omits props. The `layers` list can reveal a coincident PLAYERCLIP surface.
- `selection_inspect` resolves live selected solids to unique saved IDs, face lists and coordinates. With `liveScene=true` the adapter can report exact selected object IDs and current sheet coordinates. Ambiguous selections are reported. Camera and selection features need an adapter with the corresponding capabilities.

## 3. Choose a terrain source

With `hammer_status.adapter.nativeTerrain=true`, use `terrain_live` or the default `terrain_inspect` for current grids. A clean native session refreshes on each inspection. A staged draft stays local until `terrain_sync`. Use `native=false` for the legacy live export and `live=false` for the saved file. Legacy and file sessions reuse the snapshot until `refresh=true`. Filter by brush IDs, side IDs or center and radius. Set `vertices=true` to get world position, base position and alpha. Addresses use zero-based row and column. The response is paged.

`terrain_neighbors` reports adjoining full and partial edges. `terrain_find_gaps` filters by XYZ and optional alpha tolerances. Base-edge matches can be intentional openings. Inspect the location before sewing.

## 4. Stage and review

Use the most recently returned token on every change. Calls can operate on arrays of sides. This example uses the included terrain lab. Substitute IDs and positions from the current inspection on another map.

| Call | Arguments |
| --- | --- |
| `terrain_inspect` | `{"live":true,"sideIds":[45,52],"vertices":true}` |
| `terrain_sculpt` | `{"token":"T0","sideIds":[45],"center":[96,96,0],"radius":212,"mode":"raise","amount":95}` |
| `terrain_paint_alpha` | `{"token":"T1","sideIds":[45],"center":[96,96,0],"radius":212,"alpha":255}` |
| `terrain_preview` | `{"sideIds":[45,52],"view":"isometric","playerClip":true}` |
| `terrain_validate` | `{}` |
| `terrain_apply` | `{"token":"T2","live":false}` |

Sculpt modes are raise, lower, smooth and flatten. Falloff choices are smooth, linear, constant and gaussian. Borders are protected by default. Alpha is 0..255. `terrain_set_vertices` accepts exact addresses with XYZ and/or alpha. `terrain_sew` handles reversed edges, mixed powers and partial seams. Limit movement with `maxMove`, optionally set `sewAlpha=true` and choose average, source or target as anchor.

`terrain_conform` projects along a ray onto explicit triangle triples or saved brush, side or prop IDs. Specify the game config when resolving model assets. Check missed vertices and limit the ray depth. `terrain_power` resamples powers 2–4. Unsupported channels, mixed triangle tags and restricted vertex masks block power conversion.

`terrain_history` undoes a staged operation or discards the draft. Up to 16 strokes are kept. Restarting the server loses the draft and camera baselines.

Preview PNGs compare original and proposed surfaces in isometric, perspective, top, front, side, alpha or seams view. The optional PLAYERCLIP overlay comes from the saved VMF. The preview covers up to 256 chosen faces. Validation checks the whole terrain for newly degenerate or inverted triangles and worsened XYZ or alpha seams, including outside neighbors. Inspect the baseline counts separately.

## 5. Apply

### Native batch on Hammer++ 8873 x64

Start with `terrain_live`. Check the target IDs and `nativeEditable` for each face. To review, stage several edits with their successive tokens, run `terrain_preview` and `terrain_validate`, then `terrain_apply` with `direct=true`. For an immediate transaction use `terrain_commit_batch` on a clean token. [Example, safety limits, manual edits and measurements](native-terrain.md).

Native direct writes leave the document unsaved. They preserve brush and side IDs with one native Undo and no clipboard use. No automatic backup VMF is exported. If a changed power or unsupported owner requires a copy, use `terrain_apply` with `live=false` on the staged draft. Export of unsaved data requires an unminimized editor. For saved data only, start from `terrain_inspect(live=false)`.

### Legacy single dab via a visible paint tool

1. Use a saved VMF, Hammer++ 8873 x64 (`hpp-gmod-8873-x64`), its stock displacement filters, the camera adapter, and exactly one visible 3D pane at least 240×180. Clear the selection and close face tools. Keep Hammer idle. The operation temporarily aims the camera, changes face selection and may recenter 2D panes. The server attempts to restore the 3D pose.
2. Run `terrain_inspect` with `{"live":true,"native":false,"refresh":true,"vertices":true,"sideIds":[45]}` on the sample. Confirm `source="live snapshot"` and `directCandidate=true`. The latter checks adapter eligibility only. Use the returned token.
3. Stage `terrain_dab` with `{"token":"T","sideId":45,"row":4,"column":4,"channel":"z","amount":16,"size":3}`. Zero-based indices address the current grid. Signed x/y/z amounts are limited to ±128 HU and alpha to ±255. Add brush sizes 1, 3, 5 and 7 affect at most 1, 5, 13 and 25 vertices. All must be interior. Each step away from the center halves the weight. Alpha clamps at 0 and 255.
4. Preview and validate. Use `terrain_apply` with `{"token":"T2","direct":true}` and the new token. This mode excludes clipboard replacement, opening a copy and `live=false`. A single representable dab staged by other tools also works. Arbitrary vertex batches, edge sewing and power changes use the separate copy. A direct attempt never falls back to replacement.
5. Check the mode. The server checks the center ray against exported brush geometry, verifies the active document, pane and paint settings, then sends one paint click. Point entities, props and user input can interfere with selection. The server re-exports and checks grids, IDs and painted solid metadata. A mismatch after dispatch requires manual inspection. No automatic Undo is sent.

### Output modes

For copy output and the legacy paint and replacement modes, the server rechecks the document and surface, reparses every changed solid, checks all seams, then creates a unique full VMF in a sibling `generated` directory. It never writes over the open VMF. Check `source` and `copyOnly` after inspection. Only a supported Hammer++ live session can use `live=true` with `allowClipboardOverwrite=true` to replace brushes. Setting `openCopy=true` opens a fallback copy in that session. File-only mode ignores these three options.

| Mode | Meaning |
| --- | --- |
| `direct` | A native grid batch or one legacy dab. Original brush and side IDs, no clipboard use. One Hammer Undo. |
| `live` | Hammer++ pasted verified replacements at original coordinates and removed originals. Use the returned brush and displacement side ID mapping and inspect the new grids. The document remains unsaved. |
| `copy`, `copy-open` | The full file preserves original IDs. Check the message and use the returned path. A saved-file copy excludes unsaved edits. |
| `refused` | Resolve stale state or validation issues before applying. |
| `inspect` | Stop. A native edit, paint click or paste may have completed. Review the active map, the returned file and Hammer's undo history. Never retry automatically. |

### Clipboard replacement only

Live editing uses standard editor commands. It replaces the editor clipboard, changes selection and can move the camera. The server attempts to restore the pose with a connected camera adapter. It checks positions, alpha, IDs, UV axes, other metadata and references before deleting originals. Only isolated visible world solids are eligible, up to 64 per call. Split batches by manual VisGroup. Grouped solids, referenced faces and ambiguous membership use the separate-file path. Each paste, group assignment and deletion can add separate undo entries. Live replacement is not atomic. Keep a backup. Save only with the map owner's authorization.

## 6. Verify

For the native batch and history test, see [native verification](native-terrain.md#verification). To exercise the legacy paint tool and Undo, open a fresh disposable copy of `samples/terrain-lab.vmf` in the supported editor. Append `--paint-lab` to the command below, using the matching PID and absolute path. This explicitly enables the adapter, paints two grids, checks each Undo and leaves safety copies in `generated/`. Run it on the editor's desktop. Use an isolated test session.

Run the optional stdio lifecycle check on a saved test map using .NET 10. Supply the real CLI path, process ID, VMF path and one displacement side ID. It stages an in-memory edit, checks token rejection, then undoes and discards the draft.

```powershell
dotnet run --file src/tests/TerrainSmoke.cs -- C:\tools\hammer-mcp-cli.exe 1234 C:\maps\scratch.vmf 45
```

After an authorized save, compare `hammer_status`, `map_summary`, a fresh terrain inspection and the compiled map. Reacquire side IDs after each live application. The saved-read cache uses file length and timestamps. Autosave reads bypass it. `get_entities` accepts up to 1000 IDs and optional key names. Model searches include supported local Garry's Mod mounts. For `check_model_clipping`, check the `incomplete` field and adjust `timeBudgetSeconds` for large maps.

Run `dotnet build HammerMcp.sln` and `dotnet test --solution HammerMcp.sln` from `src`. For an editor smoke test, open a saved disposable two-tile VMF, inspect it once and execute the sequence above over one stdio session. Confirm a stale token is rejected. Perturb one shared vertex, confirm validation fails, then sew both sides with alpha enabled and verify both saved coordinates and the compiled boundary. Repeat with a named VisGroup and with clipboard permission disabled.
