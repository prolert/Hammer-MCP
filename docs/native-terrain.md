# Native displacement editing

[Mapper guide](mappers.md) · [Инструкция на русском](mappers.md#ru) · [Other editing modes](terrain-vision.md#5-apply)

## First batch

Use a disposable copy of [terrain-lab.vmf](../samples/terrain-lab.vmf) in standalone Hammer++ 8873 x64. Start the server with `hammer-mcp-cli.exe --stdio --pid 1234 --adapter` in Auto mode using the editor's actual PID. Verify the full path, process, saved version, `shellChannel`, `liveEdits` and `adapter.nativeTerrain` in `hammer_status`. The current adapter checks the exact editor module fingerprint for `hpp-gmod-8873-x64`. Keep the native directory from the same package as the server.

1. Call `terrain_live` with `{"sideIds":[45,52],"vertices":true}`. Check both `nativeEditable` flags. The example uses the sample's center vertices. Use the actual IDs and grid indices on your map.
2. Send this to `terrain_commit_batch` with the returned token.

```json
{
  "token": "REPLACE_WITH_CURRENT_TOKEN",
  "dabs": [
    { "sideId": 45, "row": 4, "column": 4, "channel": "z", "amount": 16 },
    { "sideId": 52, "row": 4, "column": 4, "channel": "alpha", "amount": 64 }
  ]
}
```

3. Check `ok=true`, `mode=direct`, `transport=native`, both ID maps and `undoSteps=1`. Reuse the new token. A single Ctrl+Z reverses the batch. A native edit stays unsaved. Make a backup before editing valuable work. Use `save_map` only when explicitly requested.

For a preview, stage the operations first and pass each new token to the next tool. Use `terrain_sew` to repair shared edges and `terrain_continuous_smooth` for several adjacent grids. Check `terrain_preview`, `terrain_find_gaps`, and `terrain_validate`. Apply all staged changes together using `terrain_apply` with `direct=true`. The default apply mode writes a new VMF copy.

## What is live

- `terrain_live` reads current displacement grids directly on the editor UI thread. The adapter checks the active document and rereads all terrain to notice manual changes. It returns new or changed tiles and deleted IDs after the initial snapshot. A cache miss can require the full terrain response. Direct editing does not export a VMF.
- `terrain_pick_vertex` accepts a world `position`, optional `sideIds` and a distance tolerance. It reports tied addresses at a shared vertex. Without a position, it reports the last native paint hit if exactly one selected face has a valid paint index and Paint Geometry or Paint Alpha is still open. Moving the pointer alone does not update this index.
- `scene_render` with `liveTerrain=true` renders live grids over saved solids, saved UV axes and saved model placements. It does not show uncommitted draft strokes. Use `terrain_preview` for those. `scene_pick` checks the current terrain revision and returns the nearest grid vertex on a visible displacement. Render again if the frame has expired.
- `terrain_watch` takes the current token. It checks every 200 ms by default for up to 3 seconds, configurable up to 30 seconds. On change use `terrain_sync` and render again. There is no continuous worker after the call returns. A conflict on a staged side keeps the draft intact.
- `terrain_profile` reports local elapsed time in milliseconds, recent median and p95 (at most 128 samples), last adapter timings, the latest validation scope, and VMF export counts. The byte count covers the hexadecimal grid data field only.

## Live scene

The optional adapter exposes `hammer_status.adapter.liveScene` for the same verified standalone Hammer++ 8873 x64 build in Auto mode. A saved path identifies the open map. The scene itself comes from the current document. No write, temporary VMF, clipboard operation, camera movement or focus change is needed.

- Start with `scene_live`. Filters include `brushIds`, `entityIds`, `material`, `className`, `includeHidden` and `keys` for entity properties. With `center` and `radius`, the search sphere tests brush bounds from actual polygons or displacement sheets and entity origins. Use `origin` on the entity itself for its current position. Use `entity_io(liveScene=true)` to inspect ordered connections with the workshop adapter. Editor helpers remain outside the snapshot. Counts cover the full document including hidden objects. Filtered results page brushes and entities separately using the same `offset` and `limit`.
- Pass the latest revision to `scene_watch`. It polls the whole scene for up to 30 seconds. Set `timeoutMs=0` for one read. Each result groups changed, added or removed IDs by kind, capped at 500 per list. The next call takes the returned revision. A different `scene_live` call can replace the observation. Each poll checks the document again. Very short polling intervals on a large map can interrupt interactive editing.
- `get_live_brush_faces` can read an individual brush without transferring the full scene. It and `list_live_brushes` prefer native reads when available. Choose `native=true` to require this path. Choose `native=false` for legacy export on a restored window. Compare geometry by ID because face order, material case and decimal formatting can differ.
- Use `scene_render` with `liveScene=true`. Omit both camera vectors to use the current 3D camera pose. The supplied horizontal FOV and image proportions determine the projection. For speed start with `models=false` and `textures=false`. Enable them for a closer look using installed Source assets. The image represents current polygons and prop placements with simplified shading. It cannot reproduce baked lighting, transparency or all editor visibility filters. Only the latest successful frame is pickable. `scene_pick` accepts either one pixel or up to 128 pairs and checks the live revision once per call.
- `hammer_pick` with `liveScene=true` reports up to 32 distinct sides along a ray. Eight is the default. Check `coincidentWithFirst` for overlapping surfaces within 1/32 unit of the first hit. A depth buffer and ray can choose different sides where clip and decorative faces coincide. Props are excluded from this ray. `selection_inspect` with `liveScene=true` uses current object IDs on the verified build and confirms that the selection stayed stable.
- The adapter returns changed records after the initial snapshot. A different process, map, unsupported layout or stale revision can require a refresh. Stop on errors before editing. A scene revision is separate from the terrain token. Reading the scene leaves any staged edits untouched. Use `terrain_preview` to see the draft.

## Background operation

Direct operations leave the camera, clipboard, focus and window state alone. Dialog-based brush commands refuse to open their dialogs while minimized. The saved-file workflow and software preview work independently of the visible desktop. The editor must still be responsive. Camera tours, menu operations and UI-based tools have their own requirements.

On a minimized editor, `terrain_live` with `{"boostSeconds":5}` temporarily uses Hammer's full-rate UI processing. This can increase CPU/GPU usage. The optional interval is 1–30 seconds. Use 0 for early release. The adapter checks expiry on its UI timer and on terrain calls. Pause, disconnection, foreground use or restoring the window also end the request. Normal reads leave the update rate alone.

## Limits and recovery

A native write accepts visible displacements on solids directly owned by the world with unchanged ID, base grid, material and power (2–4). Limits are 256 changed faces, 65,536 changed vertices, 4,096 units per coordinate change, and alpha 0–255. The document limit is 16,384 tiles and 1.5 million vertices. Hidden, grouped or entity-owned targets can require a VMF copy. Other editor builds retain the file and legacy workflows.

`terrain_commit_batch` requires a clean session. It applies ordered `strokes` (up to 128, including `continuous_smooth`), additive `dabs` (up to 4,096), absolute `vertices` and optional `sewSideIds` in that order. Absolute vertices use `sideId`, `row`, `column`, and `position` and/or `alpha`. The default movement limit for absolute edits and sewing is 64 units. Use `sewAlpha=true` to include alpha when sewing. Native validation covers edited faces and potential neighbors of changed edges. Full draft validation remains available separately.

A refused request has no confirmed edit. Check the message, refresh or reconcile stale data and inspect the draft. On `mode=inspect`, stop. A disconnected pipe, timeout or failed postcondition may follow an actual change. Check Hammer's history and live grids before any other action. The server never retries or sends an automatic Undo. There is no automatic conversion from a native batch to clipboard replacement.

The adapter uses version-specific editor internals. This is a preview. An early prototype exposed a grid pool relocation when Hammer cloned solids for Undo. The adapter now reacquires grids by handle and checks ownership after history capture and before each paint channel.

## Verification

Run the following command on the same desktop as a fresh disposable copy of the bundled sample. The test verifies the file, status, grid IDs and initial surface before it writes. It exercises invalid and stale requests, mixed XYZ and alpha, one Undo, Redo and a final Undo. It does not save the map.

```powershell
dotnet run --file src/tests/TerrainNativeSmoke.cs -- C:\tools\hammer-mcp-cli.exe 1234 C:\maps\lab-copy.vmf samples/terrain-lab.vmf --edit-lab
```

### Preview 8 session and live edit checks

On an isolated Windows desktop with Hammer++ 8873 x64, two open editors were selected by PID, process start time and full path in 69 and 51 ms. After restarting the CLI with the wrong tab active, the remembered project remained write-blocked until its tab was reactivated. A separate refresh from the previous adapter took 164 ms and retained camera, unsaved geometry and Undo. These are individual observations.

A synthetic room containing ten world brushes, eight point entities and two displacement surfaces was used for a single +8 HU vertical translation. Each row gives the median of 11 local MCP requests or sequences after one warm-up, in the same unminimized editor. After every move and Undo, separate live face reads confirmed the six side IDs and expected elevation. These extra reads and Undo were outside the timed interval.

| Operation | Median | Relative to develop |
| --- | ---: | ---: |
| [EpicMorg develop fa4ced7](https://github.com/EpicMorg/Hammer-MCP/commit/fa4ced736624ea59dfebe97190bf13d77b9f9229) `move_brush` | 422.3 ms | 1× |
| Preview 8 `workshop_apply` with an existing revision | 8.4 ms | 50.3× |
| Preview 8 `scene_live`, preview and apply | 20.6 ms | 20.5× |

The first cold call in each series took 434.0, 75.5 and 159.3 ms respectively. The comparison covers one small-map editing operation. Larger maps, capture and compilation have different costs.

The same editor created a separate prefab consisting of a world brush and two linked point entities in one minimized transaction. One Undo removed all three. Redo restored their IDs and I/O. Saving the room through Hammer and compiling it with the local Half-Life 2 VBSP, VVIS and VRAD succeeded. This fixture does not test in-game behavior.

### Preview 7 verification and GPU measurements

The optional editor renderer requires `hpp-gmod-8873-x64`, Auto mode, a single 3D pane and the checked shaderapidx9.dll (SHA-256 `6253630b232342a628976ab1a0bcb43caca312028f8636362691914694079777`). The hello flag advertises command availability. The adapter checks the renderer when called. Run the existing smoke command with `HAMMER_MCP_TEST_EDITOR_FRAME=1` to require direct capture and projected picking in addition to the editor tests.

An isolated, non-input Windows desktop hosted minimized Hammer++ with a 1787×1106 textured 3D pane. For each requested maximum size, two warm-ups preceded 11 timed local stdio calls to `viewport_live(source="editor")` on the synthetic two-tile lab. Both paths rendered real D3D9 frames and returned PNGs. The first implementation transferred the native-sized camera pixels and resized in the server. The second scales on the GPU before readback when the driver supports it. The filters differ, so scaled images can differ slightly.

| Maximum dimension | CPU resize median | GPU resize median | Speedup |
|---|---:|---:|---:|
| 900 px | 109.92 ms | 36.47 ms | 3.01× |
| 1280 px | 114.02 ms | 67.20 ms | 1.70× |

These are frame timings. Upstream and Preview 6 lack this exact capture operation. External Windows Graphics Capture could not provide a frame on the isolated desktop. It returned a labeled software fallback.

In a second lab, a point at normalized (0.23, 0.41) hit brush 110, side 111. Moving that brush revealed displacement side 45 at that pixel and moved side 111 to the center ray. A single Undo restored the original image byte-for-byte. Two other tour viewpoints each reproduced their original frames after Undo. A separate verified edit/save/reopen run produced 13 world brushes, 6 point entities and 2 displacements. The saved lab compiled with HL2 VBSP, VVIS and VRAD. These checks do not establish game-specific behavior, performance on other maps, HDR fidelity or compatibility with other graphics drivers.

### Preview 6 measurements

On a separate non-input Windows desktop, Hammer++ 8873 x64 opened disposable copies of a small test map and a 61.5 MB VMF with 14,518 live solids, 7,500 live entities and 4,104 displacement grids. The comparison uses [EpicMorg develop fa4ced7](https://github.com/EpicMorg/Hammer-MCP/commit/fa4ced736624ea59dfebe97190bf13d77b9f9229), [Preview 5](https://github.com/prolert/Hammer-MCP/releases/tag/terrain-v1.0.0-preview.5) and this build. Each row measures a specific task using local stdio after two warm-ups. No map data from the large fixture is distributed.

| Task | Upstream median | Preview 5 median | Preview 6 median | Speedup | Trials |
|---|---:|---:|---:|---:|---:|
| One world brush, +8 HU vertically, large map | 3442.6 ms | 3492.6 ms | 136.8 ms | 25.2× vs upstream | 7 each |
| Same translation, nine-brush map | 477.8 ms | 484.7 ms | 50.5 ms | 9.5× vs upstream | 11 each |
| Eight live surface picks, large map | unavailable | 672.034 ms | 65.282 ms | 10.3× vs Preview 5 | 7 / 11 |
| One local `scene_live` radius query, large map | unavailable | 63.130 ms | 63.593 ms | about equal | 11 each |

**Translation.** The previous command uses the Transformation dialog. The new `workshop_apply` uses an existing scene revision. Durations include the edit response and its internal checks. They exclude the initial inspection, optional preview, additional geometry checks, Undo, application startup and model inference. Geometry and side identity were checked after each move and Undo. The two commands can handle texture lock differently. Native plane edits keep the existing world-space UV axes. The table compares restored windows on an isolated desktop. The same native operation while minimized took 133.5 ms on the large fixture and 50.6 ms on the small one. A temporary minimized UI boost reduced the small case to 4.7 ms. UI throttling varies, particularly after activation. A typical one-brush reply on the large map carried 1,972 characters of changed geometry. The editor still checks the scene before and after the edit.

**Picking.** Eight individual `hammer_pick` calls with separate camera and scene checks were compared with one `spatial_raycast` using the same eight world rays and a single scene check. All first-hit side IDs matched. With a cold server the initial scene transfer, spatial index construction and first batch took 1.41 seconds. Explicitly reusing a retained snapshot took 1.371 ms median over 21 trials and skipped all checks for editor changes. Use this only for repeated analysis of a fixed snapshot.

**Verification.** On the synthetic map a single history entry combined an existing brush edit, a new solid, point motion, a key change and an additional output. Undo and Redo restored the corresponding geometry and connections. After a save the copy contained 10 brushes, 5 entities and 2 displacements. The saved copy and a separate model-clip fixture passed HL2 VBSP, VVIS and VRAD. These checks cover geometry and compilation. Playtest in the target game before shipping.

See [workshop modes and caveats](workshop.md) and [the native smoke test](../src/tests/TerrainNativeSmoke.cs).

### Preview 5 measurements

On the same 61.5 MB fixture, the native traversal matched the file's complete set of 14,518 solid IDs, 87,706 side IDs and 7,500 entity IDs, including hidden objects. The saved summary uses the original direct-child counting convention. The table compares the same calls against [upstream develop](https://github.com/EpicMorg/Hammer-MCP/commit/fa4ced736624ea59dfebe97190bf13d77b9f9229) in a single hidden desktop session. These are elapsed times for warmed local stdio calls after two warm-ups. They exclude startup, agent inference and approval. The editor stayed minimized during the fork trials.

| Operation | Upstream median | Preview 5 median | Preview 5 p95 | Time saved | Trials per version |
|---|---:|---:|---:|---:|---:|
| Saved `map_summary` | 101.472 ms | 0.411 ms | 0.512 ms | 99.59% | 21 |
| Saved `list_entities` with limit 50 | 185.915 ms | 0.492 ms | 0.586 ms | 99.74% | 21 |
| `get_live_brush_faces` on the same six-sided brush | 1,515.183 ms | 25.920 ms | 31.218 ms | 98.29% | 11 |

All six side IDs, materials ignoring case and displacement flags agreed. Plane coordinates and texture axes agreed within 0.00001 on this brush. A repeated scene read with one brush filter took 69.47 ms median over 11 trials. The initial transfer included about 47.5 MB of hexadecimal scene and grid data. An unchanged delta carried zero record bytes. A repeated 640×480 render without models or textures took 324.45 ms median for one fixed view over seven trials. Costs depend on map and camera.

Upstream lacks the direct grid transaction. On the same large fixture the one-vertex XYZ and alpha commit went from 59.03 ms in Preview 4 to 33.03 ms median in Preview 5, with a 41.01 ms p95 over 11 trials. The update carried 4,628 data bytes. The sample inspection and 3×3 dab during a minimized boost took 10.29 ms median over 15 trials. Each trial checked the resulting vertices and a single Undo outside the timed interval. These measurements do not predict end-to-end mapping time.

### Preview 4 measurements

These are local warmed stdio request times. They exclude model inference, server startup, user approval and external verification. The large fixture was a private 61.5 MB VMF with 4,104 displacement grids on a separate non-input desktop. No fixture content is distributed. The reference CLI was built from [EpicMorg develop fa4ced7](https://github.com/EpicMorg/Hammer-MCP/commit/fa4ced736624ea59dfebe97190bf13d77b9f9229). The same editor, saved file and PID were used for each pair.

| Task | Reference median | Fork median | Elapsed time reduction | Trials per side |
|---|---:|---:|---:|---:|
| Saved `map_summary` on a warm cache | 107.10 ms | 0.44 ms | 99.59% | 21 |
| Saved `list_entities` with limit 50 on a warm cache | 198.24 ms | 0.50 ms | 99.75% | 21 |
| Find the live displacement side and material by brush ID | 1,534.49 ms | 25.45 ms | 98.34% | 11 / 21 |

The first two rows include earlier saved-map caching improvements. Cold file reads still require parsing. The third compares different calls for the same lookup. Upstream `get_live_brush_faces` exports all brush faces. The fork uses `terrain_live(brushIds=[...])` on a warm terrain session. It does not supply the other faces' planes or texture axes.

Upstream has no equivalent grid write. For the write comparison the reference was [Preview 3](https://github.com/prolert/Hammer-MCP/tree/terrain-v1.0.0-preview.3). The lab task was one fresh inspection and one 3×3 positive Z dab of 16 units at row 4, column 4 on side 45. Each trial checked the five changed vertices and restored the baseline with one Undo outside the timed interval. Each row has 15 trials after a warm-up.

| Lab workflow | Median | p95 | Time reduction vs Preview 3 |
|---|---:|---:|---:|
| Preview 3 inspect, dab and direct apply, including legacy backup and camera work | 2,277.03 ms | 2,487.03 ms | — |
| Native inspect, dab and direct apply | 100.94 ms | 102.76 ms | 95.57% |
| Minimized native inspect and commit batch | 101.24 ms | 104.54 ms | 95.55% |
| Minimized native inspect and commit batch during a temporary boost | 9.70 ms | 11.44 ms | 99.57% |

On the large fixture a one-vertex XYZ and alpha commit took 59.03 ms median and 66.75 ms p95 over 11 warmed trials. The initial grid response contained 11,528,948 data bytes. A power-3 tile update used 4,628 data bytes and an unchanged read used zero. The editor still scans terrain for conflicts. A separate 256-face batch changed 6,904 alpha values in 1.43 seconds. All 256 grids matched after Undo, Redo and Undo. Three sides on a single solid also passed the same history check.

On the synthetic lab, 24 successive mixed transactions passed 72 history transitions with the window minimized. A separate mixed edit on the lab passed saved-file checks and VBSP, VVIS and VRAD. These checks cover one Hammer++ build and the tested fixtures. Timing varies with map, hardware and the editor's background update rate.
