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

### Timings from one Windows machine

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
