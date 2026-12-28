# Source 1 workshop tools

These tools inspect and edit Source 1 VMFs, ordinary brushes, entity I/O and mounted game assets. Start with the [mapper guide](mappers.md) for client setup. For an editor-free session, bind a saved map with `hammer-mcp-cli.exe --stdio --vmf C:\maps\demo.vmf`. Native reads and direct edits require the matching Hammer++ adapter in Auto mode. See [native terrain and scene setup](native-terrain.md).

Examples below are MCP `tools/call` parameters. Replace sample object IDs, vertex indices, asset paths and `<...>` tokens with values from your own inspection. Coordinates are world Hammer units (HU), except explicitly local procedural paths. A JSON string such as `primitivesJson` or `editsJson` contains another JSON document. It is not an array argument.

## Choose the source and output mode

| Tools | Reads | Writes |
| --- | --- | --- |
| `spatial_query`, `spatial_raycast` | Live scene by default. `liveScene:false` selects saved VMF | Nothing |
| `model_collision` | Saved VMF by default. Optional live scene and mounted assets | Nothing |
| `material_browser`, `material_faces`, `brush_geometry_inspect`, `visgroup_list` | Mounted assets or saved VMF | Nothing |
| `entity_io` | Saved VMF by default. Optional live scene with native workshop support | Nothing |
| `autoclip_generate` | Saved VMF or an explicit live preview | New VMF copy only. Live generation is preview-only |
| `texture_align`, `material_replace`, `brush_vertices_*`, `brush_split_plane`, `brush_merge_convex` | Saved VMF | New VMF copy only |
| `procedural_geometry`, `entity_batch_copy`, `prefab_export`, `prefab_insert`, `visgroup_create/rename/assign/delete` | Saved VMF | New VMF copy only |
| `workshop_inspect` | Unsaved live Hammer++ document | Nothing |
| `workshop_apply` | Unsaved live Hammer++ document | Live document when `preview:false`. No disk write |

A saved-file operation excludes unsaved editor work, even when an editor is attached. Copy tools do not open their output, update the live editor or save the active document.

### Review and create a copy

Copy-producing tools default to `preview:true`. A successful preview returns `sourcePath`, `sourceHash`, `changed` and a tool-specific `report`. `path`/`copy` remain null. Review that report, then repeat the same request with `preview:false`, `expectedHash` set to the returned `sourceHash`, and an unused `outputPath`.

A bare filename is placed in the source map's sibling `generated` directory. An absolute local `.vmf` path is also accepted. Its parent directory must exist. If no filename is supplied, the tool chooses a unique filename under `generated`. Existing files, the source path and UNC output paths are refused. A no-op can return `changed:false` and no output path even with `preview:false`. While change approval is enabled, copy generation is preview-only. The error explains this state.

The shared file boundary rechecks the selected source, validates changed VMF text, checks encoding round-trip and publishes a new file without overwriting an existing path. Use the returned hash rather than computing a replacement token yourself. A stale hash requires a new preview. Validation does not compile the map, check every pre-existing defect or certify game behavior.

```json
{"name":"procedural_geometry","arguments":{"primitivesJson":"[{\"kind\":\"stairs\",\"origin\":[0,0,0],\"size\":[256,128,128],\"steps\":8}]","preview":false,"outputPath":"stairs-review.vmf","expectedHash":"<sourceHash from the preview>"}}
```

Bind or open the resulting copy before building another operation on top of it. Repeating a copy request against the original source starts from that original saved map again.

## See the current camera view

Use `viewport_live` with `source:"auto"`. The first text block identifies `actualViewport`. A successful window capture shows the current 3D viewport. A blank capture or a minimized editor triggers software rendering of the unsaved native scene. The fallback uses the current camera position and direction. Projection, lighting, transparency, effects and materials can differ. This is the geometry view used by `scene_pick`. It never switches to a saved map. The tool skips retries after a blank capture until `source:"capture"` is requested for that editor. Choose `source:"scene"` to bypass window capture.

## Search once, then query a spatial snapshot

`spatial_query` uses a cached bounding-volume hierarchy (BVH). Its modes are `aabb`, `radius`, `neighbors`, `intersections` and `free`. `precision:"bounds"` compares geometry AABBs. `precision:"exact"` tests represented brush volumes, displacement triangles, brush-entity unions and point origins. Touching counts as an intersection, with 0.0001 HU tolerance.

Follow these steps to discover assets.

1. Select the source explicitly. Use `liveScene:false` in file-only mode. The default is live.
2. Start with a bounded `aabb` or `radius` query. Narrow by `className`, `includeBrushes`, `includeEntities` and `includeHidden` before paginating.
3. Use `exact` for the final geometric test. Bounds can include empty corners around rotated brushes.
4. Read `complete`, `SkippedSolids`, `UnlocatedEntities`, `matched` and `nextOffset`. A missing representation limits what an empty result proves.
5. For many queries against that same observation, pass its spatial `revision` and `reuseRevision:true`. Keep the same source mode and `includeHidden` setting.
6. Before an edit or a decision about the current map, synchronize again with `reuseRevision:false` and normally omit `revision`.

```json
{"name":"spatial_query","arguments":{"mode":"aabb","min":[40,80,20],"max":[43,83,30],"precision":"exact","liveScene":false,"includeEntities":false}}
```

```json
{"name":"spatial_query","arguments":{"mode":"neighbors","referenceKind":"brush","referenceId":2,"radius":500,"precision":"exact","liveScene":false,"revision":"<spatial revision>","reuseRevision":true}}
```

Normal calls synchronize the source once and reuse the BVH when its revision is unchanged. An optional `revision` with `reuseRevision:false` requires that the newly observed source still matches that spatial revision. There is no implicit stale fallback.

**Snapshot reuse deliberately skips editor/file freshness checks.** Its response has `snapshotOnly:true` and `freshness:"not-checked"`. It can answer an old observation after later edits. It is not permission to edit using old IDs. The cache retains a bounded current observation, not an archive: source, visibility or revision changes can invalidate a token. Saved freshness uses file metadata. Live freshness is a native observation.

`free` reports `representedSpaceEmpty` after the requested filters. It does not prove that a player hull fits. Props are origin points in this index, not model bounds or meshes. Brush entities also appear as their owned brushes, so filter the two categories when counting. Displacements are open sheets. Their support brush volumes are excluded.

### Batch rays and model discovery

`spatial_raycast` casts double-sided geometric rays through actual brush/displacement triangles. Give either `directions` or `targets`, never both. A single origin can be shared across the whole batch. Target segments stop at their target, capped by `maxDistance`.

```json
{"name":"spatial_raycast","arguments":{"origins":[[20,20,200]],"directions":[[0,0,-1],[1,0,0]],"maxDistance":500,"layers":8,"liveScene":false,"revision":"<spatial revision>","reuseRevision":true}}
```

Hits carry object/side IDs, material, position, normal, triangle index and barycentric coordinates. `blocked` and `clear` describe these geometric rays. They omit texture transparency, PVS, model occlusion and engine collision rules. `includePointEntities:true` adds mathematical origin hits, not prop mesh hits.

For props, first find candidate entity IDs with a spatial radius query, then inspect their model properties. On saved maps, use `get_entities`. On live maps, `scene_live` can return selected keys and a bounded center/radius neighborhood. Switch to `model_collision` for the selected prop's actual geometry. Use `material_browser` with `kind:"models"` to search mounted model asset paths. Those path IDs are not placed entity IDs.

```json
{"name":"spatial_query","arguments":{"mode":"radius","center":[200,0,0],"radius":256,"className":"prop_static","includeBrushes":false,"liveScene":false}}
```

```json
{"name":"get_entities","arguments":{"ids":[101],"keys":["model","angles","body","skin","modelscale","solid"]}}
```

**Limits**

Spatial result pages are 1–500. Radius is 0–262144 HU. Ray batches contain 1–256 rays, 1–32 layers per ray and a positive `maxDistance` up to 262144 HU. Rays and coordinate vectors must be finite and nonzero where a direction is required.

## Model geometry and conservative PLAYERCLIP

`model_collision` accepts 1–128 distinct positive `propIds`/`brushIds`. Props require a resolvable Source 1 game configuration and mounted assets. `configName` can select one. The tool transforms real `.phy` convex parts or explicitly selected LOD0 mesh triangles into world coordinates. It does not substitute a model AABB when physics is missing.

```json
{"name":"model_collision","arguments":{"propIds":[101],"geometry":"physics","fallback":"none","points":[[4,4,4],[16,4,4]],"rays":[[16,4,4,1,0,0]],"maxDistance":100,"liveScene":false}}
```

Separate physics parts stay separate, so gaps remain gaps. Physics ray intervals are combined as a union. An internal overlapping-part face is not the final exit. `exitDistance:null` means no exit was found within the cutoff. Open meshes return unknown containment, although their surface hits and distances remain useful. `SurfaceDistance` measures supplied triangles, including internal faces of overlapping physical pieces.

Physics supports the verified single-solid `.phy` representation and refuses missing/unsupported physics, `solid=0` or nonzero body selection. Request `geometry:"mesh"` or explicitly opt into `fallback:"mesh"` when that is the intended representation. Meshes use the first sequence's first frame and the entity transform, not running animation or game physics. Brush displacements use terrain tools.

`autoclip_generate` slices those parts into height bands and adds conservative `TOOLS/TOOLSPLAYERCLIP` prisms to a copy. Lower `sliceHeight` follows taper more closely and increases brush/work cost. Padding offsets XY side planes and expands Z. Physics parts and disconnected mesh islands remain separate. Each mesh contour is convexified, filling its concavities. Padding, overlaps and band approximation can close narrow gaps.

```json
{"name":"autoclip_generate","arguments":{"propIds":[101],"geometry":"physics","fallback":"none","sliceHeight":8,"padding":2,"precision":0.01,"maxBrushes":128,"preview":true,"liveScene":false}}
```

`precision` is a welding/coverage tolerance, not vertex snapping. The report includes generated IDs, per-part/per-band prisms, input geometry counts and work statistics. The summed prism volume counts overlaps. Live previews use provisional IDs. Slab contours merge near-collinear intersections within the precision budget and expand the supporting planes to maintain coverage. Live geometry can be inspected with `liveScene:true`, but live autoclip must remain a preview. Save the document and generate from the saved revision to create a faithful copy.

**Limits**

At most 1,000,000 selected triangles. Up to 128 point probes and 128 rays. Inspection work up to 20,000,000 triangle/probe visits. `sliceHeight` is 0.125–4096 HU, padding 0–1024, precision 0.001–1 and `maxBrushes` 1–1024 (default 512). At most 4096 slices per part and 20,000,000 triangle/slice visits. Exceeding a budget refuses the operation without publishing partial output. No compile or gameplay check is implied.

## Materials and texture alignment

`material_browser` produces a numbered PNG contact sheet of mounted `.vmt`, `.vtf` or `.mdl` assets. `query` is a case-insensitive path substring. `kind` is `all`, `materials`, `textures` or `models`. Stable IDs are full relative asset paths. Checkerboards and warnings explicitly identify unsupported previews. Model thumbnails are static geometry previews, not full shader rendering.

```json
{"name":"material_browser","arguments":{"kind":"materials","query":"floor","offset":0,"limit":8,"thumbnailSize":128,"columns":4}}
```

Inspect saved side IDs before editing. `material_faces` returns material, independent U/V axes, rotation and the displacement flag, plus the shared source hash. VMT path IDs such as `materials/new/floor.vmt` normalize to a Source material name. Standalone VTF or MDL IDs cannot be assigned as brush materials.

```json
{"name":"material_faces","arguments":{"sideIds":[11,12]}}
```

```json
{"name":"texture_align","arguments":{"sideIds":[11],"rotation":90,"scaleU":0.5,"scaleV":0.125,"shiftU":8,"shiftV":-4,"preview":true,"expectedHash":"<sourceHash>"}}
```

```json
{"name":"texture_align","arguments":{"sideIds":[12],"referenceSideId":11,"copyMaterial":true,"rotateToFace":true,"preview":true,"expectedHash":"<sourceHash>"}}
```

```json
{"name":"material_replace","arguments":{"sideIds":[11],"materialId":"materials/new/floor.vmt","preview":true,"expectedHash":"<sourceHash>"}}
```

Rotation, scales and shifts are absolute overrides. Negative scales flip an axis and zero scales are refused. Reference alignment transports U/V axes onto the target face and keeps UV phase on the plane intersection. `rotateToFace:false` copies the reference world projection exactly. Explicit overrides apply after reference alignment. These operations change selected texture value tokens while preserving geometry, `dispinfo`, comments and unrelated text.

**Limits**

1–8192 explicit side IDs per edit. `material_faces` pages contain 1–1024 faces. Browser pages contain 1–24 cells, thumbnails 64–192 pixels and 1–6 columns. Its scan defaults to 100,000 files, can be set to 1–200,000, and retains at most 20,000 matches. A truncated page describes only the scanned subset. Refine `kind`/`query` or increase the scan budget before treating a missing asset as absent. Model thumbnails have bounded per-model and per-page triangle budgets.

## Ordinary brush geometry on a copy

`brush_geometry_inspect` intersects brush planes and returns real bounded face polygons, outward planes, side IDs, volume in HU³, and stable zero-based vertex/edge indices. Plane sample points alone are not brush corners. The indices apply only to that exact source hash.

```json
{"name":"brush_geometry_inspect","arguments":{"brushId":10}}
```

| Tool | Operation |
| --- | --- |
| `brush_vertices_deform` | Absolute `position` for each vertex move. Edge `delta` moves both endpoints |
| `brush_vertices_snap` | Round selected axes to a positive grid, then align to closest neighbor face support planes within `tolerance` |
| `brush_vertices_align` | Orthogonally project selected vertices onto `planePoint`/`planeNormal` |
| `brush_split_plane` | Keep both positive-volume halves of a brush cut |
| `brush_merge_convex` | Merge only when the exact union is convex, without filling gaps or concavity |

The following snap mirrors a test on a box from `[1,1,1]` to `[63,63,63]`. `xz` rounds its X/Z coordinates to 0/64 and keeps Y unchanged. Omitting `vertexIndices` selects every vertex of that brush.

```json
{"name":"brush_vertices_snap","arguments":{"selections":[{"brushId":10}],"grid":8,"axes":"xz","preview":true,"expectedHash":"<sourceHash>"}}
```

```json
{"name":"brush_split_plane","arguments":{"brushId":10,"planePoint":{"x":32,"y":0,"z":0},"planeNormal":{"x":1,"y":0,"z":0},"capMaterial":"tools/toolsnodraw","preview":true,"expectedHash":"<sourceHash>"}}
```

For the test box `[0,0,0]`–`[64,64,64]`, inspect first and select its complete top face. With the test's sorted indices, the deformation below raises that face to Z=80. Do not reuse these example indices on another brush.

```json
{"name":"brush_vertices_deform","arguments":{"vertices":[{"brushId":10,"vertexIndex":1,"position":{"x":0,"y":0,"z":80}},{"brushId":10,"vertexIndex":3,"position":{"x":0,"y":64,"z":80}},{"brushId":10,"vertexIndex":5,"position":{"x":64,"y":0,"z":80}},{"brushId":10,"vertexIndex":7,"position":{"x":64,"y":64,"z":80}}],"preview":true,"expectedHash":"<sourceHash>"}}
```

Deform, snap and align must preserve planar convex faces and topology. Conflicting shared-vertex targets, nonplanar quads, collapse and inversion are refused atomically. Neighbor brushes are read-only. Their face support planes extend beyond the actual polygons, so inspect the proposed result. A normal must be nonzero. Displacements are refused.

For copy-mode split, the negative half keeps the original brush ID and surviving side IDs. The positive half and caps receive fresh map-wide IDs. Tangent/exterior planes are refused. Copy-mode merge takes 2–32 brushes of the same owner/hidden container, keeps the first brush ID and selected boundary side metadata, and refuses incompatible coplanar materials/UV/metadata. Inspect overlays and other entities with face-ID references after a split/merge. Geometry validation is not a general remapper for external side references.

**Limits**

Ordinary brushes have 4–128 faces. Deformation accepts up to 100,000 vertex/edge operations. Snap/align accept 1–1000 distinct brush selections. These math limits are not engine map limits. Keep coordinates within the target game's supported range and compile the adopted copy.

## Procedural world-brush packages

`procedural_geometry` accepts a JSON string containing 1–64 shapes. It adds ordinary closed convex world brushes, allocates IDs above all existing IDs and retains unrelated source text. It checks generated geometry and coordinate/brush/side budgets. It does not check collisions, leaks, material availability or engine compiler limits.

```json
{"name":"procedural_geometry","arguments":{"primitivesJson":"[{\"kind\":\"box\",\"origin\":[100,200,300],\"size\":[32,64,16],\"yaw\":90,\"material\":\"brick/wall\",\"topMaterial\":\"grass/top\"},{\"kind\":\"rock\",\"origin\":[512,0,0],\"seed\":17}]","preview":true,"maxBrushes":256,"coordinateLimit":16384}}
```

```json
{"name":"procedural_geometry","arguments":{"primitivesJson":"[{\"kind\":\"road\",\"path\":[[0,0,16],[256,0,32],[256,256,64]],\"width\":32,\"thickness\":8}]","preview":true}}
```

| Shape | Placement and parameters |
| --- | --- |
| `box` | `origin` is minimum local corner. `size` defaults to `[128,128,128]` |
| `stairs` | Minimum corner. Rise along local +X. `steps` defaults to 8, range 1–256 |
| `arch`, `tunnel` | Radial center at `origin` in XZ. Extrude +Y by `size[1]`. Arch defaults to a 180° sweep, tunnel to 360° |
| `pipe` | Ring in XY. Extrude +Z by `size[2]` |
| `road` | 2–128 local centerline points. Thickness below the path. Shared miter joints. Two triangular prisms per segment |
| `rock`, `cliff` | Minimum corner. One seeded convex hull within `size`. `seed` defaults to 1, `roughness` to 0.18, range 0–0.4 |

`yaw` rotates any shape around its origin. Rings default to `radius:64`, `innerRadius:48`, `segments:12` and `startAngle:0`. Segments are 3–64. `capEnds:true` closes tunnel/pipe ends with `thickness` (default 16). Arch caps are unsupported. Size, road width and thickness must be at least 0.125 HU. Vertical/repeated road segments, folded/extreme turns and insufficient ring thickness are refused. Same seed and inputs yield the same rock/cliff geometry.

The default `maxBrushes` is 256, range 1–1024, with a package ceiling of 16384 sides. `coordinateLimit` defaults to ±16384 and can explicitly be set from 1 to 65536 for an appropriate engine. The shape JSON is limited to 1 MiB and rejects unknown properties, including spelling mistakes.

## Entity I/O graphs and batch copies

`entity_io` reads output links with their original per-entity `OutputIndex`, preserving duplicate outputs and duplicate targetnames. Select `entityId` or exact `targetname`, not both. Omit both to query all. `direction` is `inbound`, `outbound` or `both`. Exact names and `*` patterns produce candidate IDs. `!self` resolves to the source, while `!activator` and other runtime tokens remain explicitly unresolved. This is a name-link graph, not FGD validation or a runtime simulation.

```json
{"name":"entity_io","arguments":{"entityId":10,"direction":"outbound","liveScene":false,"offset":0,"limit":100}}
```

`entity_batch_copy` changes a saved VMF copy using a JSON string of distinct `entityId` edits. Each edit may contain `set`, `deleteKeys`, point-entity `position`, and output operations `add`/`replace`/`remove`. Output indices refer to the **original outputs of that same saved snapshot**, including outputs represented as direct keys. An original index can be replaced or removed only once in the batch. Removing one output does not renumber the remaining operations in that batch.

```json
{"name":"entity_batch_copy","arguments":{"editsJson":"[{\"entityId\":10,\"set\":{\"targetname\":\"relay_new\"},\"position\":[1,2,3],\"outputs\":[{\"action\":\"replace\",\"index\":0,\"output\":\"OnTrigger\",\"target\":\"door\",\"input\":\"SetText\",\"parameter\":\"one,two\",\"delay\":0.25,\"timesToFire\":1},{\"action\":\"remove\",\"index\":1},{\"action\":\"add\",\"output\":\"OnTrigger\",\"target\":\"!self\",\"input\":\"Enable\"}]}]","preview":true,"expectedHash":"<sourceHash>"}}
```

Add/replace defaults are `parameter:""`, `delay:0`, `timesToFire:-1`. Delay must be finite/nonnegative and firing count at least -1. Commas in fields are represented with ESC output separators. New values reject embedded quotes, control characters, repeated backslashes and a final backslash. IDs are immutable, `classname` cannot be removed, and `origin` is changed through `position` rather than `set`. Brush-entity origin moves are refused. Renaming a targetname here does not automatically rewrite references in other entities. Use a closed prefab for coordinated namespacing.

The copy editor preserves unrelated blocks/comments/geometry. Pages are 1–500 graph edges. Batch JSON is at most 1 MiB and contains 1–256 entities. Each entity supports up to 128 set keys, 128 deletions and 256 output edits. Position defaults to ±16384 via `coordinateLimit`, configurable from 1 to 65536. For live graph reads use `liveScene:true` with native workshop support. Live output indices must not be used to edit a different saved snapshot. For direct live key/origin/output additions, use `workshop_apply` below.

## Prefabs and manual VisGroups

`prefab_export` selects 1–10000 distinct entity/solid IDs and produces a standalone VMF. Geometry and point origins are translated by `-anchor`, so insertion position becomes that anchor's new location. Selecting a brush entity includes its solids. Selecting just a solid owned by an unselected entity is refused.

```json
{"name":"prefab_export","arguments":{"objectIds":[10,30,40],"anchor":[10,20,30],"preview":true,"outputPath":"prefab.vmf"}}
```

After creating the reviewed prefab file, bind a destination map and preview insertion there. Use the actual returned file path. The example assumes the source was `C:\maps\demo.vmf`.

```json
{"name":"prefab_insert","arguments":{"prefabPath":"C:\\maps\\generated\\prefab.vmf","position":[100,200,300],"nameSpace":"copy1","preview":true}}
```

Inserted entity/solid/side IDs are allocated above destination IDs. A targetname `door` becomes `copy1_door`. Supported internal target keys, parent attachments, output targets and entity-target input parameters are rewritten together. Texture phase is locked during translation. Use a new namespace for each repetition. Collisions are refused. `expectedHash` protects the destination, while `expectedPrefabHash` can protect the prefab bytes identified in the insertion preview.

A referenced name must resolve entirely inside the selection, including every selected-name duplicate that the reference would address. External names, wildcard/runtime dependencies other than `!self`, dynamic `AddOutput`/script dependencies, unsupported spatial fields, displacements, overlays and instances are refused. Translation is supported. Rotation/scale are not. Custom FGD semantics, game assets and compile/runtime behavior are not certified. Insertions refuse nontrivial worldspawn settings: export objects rather than trying to insert a whole level as a prefab.

Prefab processing normalizes formatting, does not retain comments, and removes editor group/visgroup memberships from exported/imported objects. The source remains untouched. Targetnames use static ASCII letters/digits/underscore/dot/hyphen, maximum 128 characters. Namespace is a simple 1–64 character prefix beginning with a letter or underscore, and the final name must fit 128 characters. Prefab parsing is bounded to 64 MiB/64 nesting levels. Coordinates use the implementation's ±131072 range. Choose positions valid for the target engine.

Manual VisGroups are saved editor metadata. These tools do not expose Hammer's automatic VisGroups. Membership operations accept entity/solid IDs, including hidden objects, and preserve other memberships. VisGroup edits also reserialize the VMF: geometry and parsed unrelated blocks/values survive, but formatting/comments are not retained.

| Tool | Arguments and behavior |
| --- | --- |
| `visgroup_list` | Read ID, name, RGB color, parent ID and directly assigned object IDs |
| `visgroup_create` | `name`, positive unused `id`, optional `parentId`, RGB `color` string |
| `visgroup_rename` | `id`, `name`. Preserves ID, nesting and members |
| `visgroup_assign` | `id`, `objectIds`. `assigned:false` removes only that membership |
| `visgroup_delete` | Remove the group and its memberships without deleting geometry. Promote child groups to its parent |

```json
{"name":"visgroup_create","arguments":{"name":"Detail","id":2,"parentId":1,"color":"12 34 56","preview":true}}
```

```json
{"name":"visgroup_assign","arguments":{"id":2,"objectIds":[10,30],"assigned":false,"preview":true,"expectedHash":"<sourceHash>"}}
```

Names are 1–128 characters without control characters, quotes or backslashes. RGB components are 0–255. Assignment accepts 1–10000 distinct objects. Each operation targets the currently bound saved map. Preview/create the required parent group first, then bind the resulting copy before assigning to a newly created group.

## Direct live workshop: inspect, preview, apply

`workshop_inspect(brushId)` and `workshop_apply(revision, edit: WorkshopRequest, preview:true)` operate on the **unsaved live document**. They never export a VMF or write a disk copy. This mode is separate from all copy operations above.

Require `hammer_status.adapter.nativeWorkshop:true`, the matching supported Hammer++ build/adapter in Auto mode, and a current `revision` from `scene_live` or `workshop_inspect`. A saved `sourceHash` or a spatial BVH revision is not a workshop revision. If several editors are running, bind the intended PID. Finish mouse operations and keep the active document stable. Existing brush edits require ordinary visible world brushes. Hidden, grouped/otherwise unsupported targets, brush entities and displacements are refused by the native path.

```json
{"name":"workshop_inspect","arguments":{"brushId":10}}
```

Inspect returns a mesh with side IDs and vertex/edge indices. Preview checks a `WorkshopRequest` against that live snapshot. `preview:false` sends the verified packet to Hammer's UI thread, rechecks document/revisions and compares the resulting scene with the plan. It leaves the map modified and unsaved.

```json
{"name":"workshop_apply","arguments":{"revision":"<scene/workshop revision>","edit":{"action":"batch","brushIds":[10],"translate":[3,5,7]},"preview":true}}
```

To commit, repeat that reviewed request with the same revision and `preview:false`. A changed scene requires a fresh inspection and preview. Do not switch to a new token without reviewing its geometry.

In-place translation and vertex edits retain the existing UV axes in world space. Check texture placement if you normally use texture lock in Hammer. For a live asset query outside the configured map directories, pass the desired `configName` from `game_configs`.

### WorkshopRequest actions

Nested points use `{ "x": 0, "y": 0, "z": 0 }`. Coordinate vectors such as `translate` and entity `origin` use three-number arrays.

| `action` | Relevant fields |
| --- | --- |
| `batch` (default) | `vertices:[{brushId,vertexIndex,position}]`, `edges:[{brushId,edgeIndex,delta}]`, and/or `brushIds` paired with `translate` |
| `snap` | `selections:[{brushId,vertexIndices?}]`, `grid` and/or `neighborBrushIds`, optional `tolerance` and `axes` |
| `align` | `selections`, `planePoint`, `planeNormal` |
| `split` | Exactly one `brushIds` entry, `planePoint`, `planeNormal`, optional `capMaterial` |
| `merge` | At least two `brushIds` with a convex exact union. Geometry merge permits at most 32 |

Any action can also include `primitivesJson` and existing visible `entities:[{id,set?,origin?,addOutputs?}]`. This can combine creation, brush edits and entity I/O additions in one native transaction. The following structure mirrors the mixed packet test. Entity 200 must exist in the current live map, and `targetname:"test"` must be meaningful there.

```json
{"name":"workshop_apply","arguments":{"revision":"<scene/workshop revision>","edit":{"action":"batch","primitivesJson":"[{\"kind\":\"box\",\"origin\":[0,0,0],\"size\":[64,64,64]}]","entities":[{"id":200,"set":{"spawnflags":"1"},"origin":[0,0,0],"addOutputs":[{"output":"OnTrigger","target":"test","input":"Disable","parameter":"arg,1","delay":0.125,"timesToFire":-1}]}]},"preview":true}}
```

Native entity editing sets selected keys, moves point origins and appends outputs. It does not delete keys or replace/remove outputs. Those operations use `entity_batch_copy`. Reserved native keys are `origin`, `id`, `classname`, `hammerid`, `model` and `connections`. Use the separate `origin` field for point movement. Entity fields must be bounded printable ASCII without quotes. Output delay is 0–86400 seconds, and firing count is -1 or a positive integer. No FGD or runtime target resolution is performed by this packet editor.

### Undo, new IDs and recovery

A successful `mode:"native"` reports one native Undo step and the actual `createdBrushIds`. Use Hammer's Undo/Ctrl+Z to revert and inspect the scene afterward. The adapter's “undo agent step” menu is not implemented. Direct edits make no backup VMF and do not save the document. Keep an independently saved working copy before using this path.

**Live split/merge create replacement solids and remove originals.** Unlike copy-mode split/merge, they do not retain the old brush/side identities or all editor metadata. Hammer assigns IDs to every new brush and side, including procedural creation. Split/merge lose group, visibility and side metadata. Created sides use generated defaults for such fields as lightmap scale and smoothing. In-place deformations keep existing side identity.

Clear the editor selection before operations that remove originals. The planner refuses recognized entity `sides*` references to faces being removed. Custom reference semantics are not automatically remapped. Do not copy planned fragment IDs into other tools. Re-read `scene_live` and `workshop_inspect` to acquire actual IDs/indices after creation, split/merge, deletion, Undo or Redo. Even a visually identical Undo result can have a different revision or side identity.

| Result | Next step |
| --- | --- |
| `preview` | No mutation. Review the planned counts, affected IDs and warning |
| `native` | Applied and verified. Inspect the actual scene and new IDs. Save only when the result is accepted |
| `refused` | No verified application was started. Resolve the stated input/capability/stale-state issue and preview again |
| `inspect` | Dispatch may already have changed the map, or verification failed afterward. Stop and inspect the document and Undo history. Never retry automatically. |

There is no automatic rollback after a partially applied native operation. One Undo is the successful transaction's intended recovery. An error after dispatch requires checking what actually happened before choosing Undo or any further edit. Geometry matching verifies planned live polygons/materials with a 0.125 HU vertex tolerance, not compile/playtest correctness.

**Native limits**

One request can contain 1–256 changes. At most 256 target brushes and 256 neighbor/selection entries. Up to 32768 explicit vertex/edge operations. Every ordinary brush has 4–128 faces. The binary packet is at most 900000 bytes. Live coordinates/plane samples are finite within ±65536. Entity operations allow at most 64 set keys and 128 appended outputs per entity. Native field lengths are bounded. Generated shapes retain procedural defaults and budgets, and each created/removed/updated object contributes to the transaction's total count. Split large requests into separately reviewed transactions.

## Validate the adopted result

Review a generated copy in Hammer++ before replacing your working map. For live operations, inspect the unsaved scene first, then save only the accepted result. Reacquire IDs and source tokens from the chosen version, compare object/face counts and intended geometry, and compile/playtest the affected area for the target engine. Geometric free-space, model-mesh, texture-preview and name-link reports are separate kinds of evidence. None alone proves gameplay collision or visibility.

Examples and edge cases are covered by [spatial tests](../src/tests/HammerMcp.Tests/SpatialIndexTests.cs), [model collision tests](../src/tests/HammerMcp.Tests/ModelCollisionTests.cs), [material tests](../src/tests/HammerMcp.Tests/MaterialWorkshopTests.cs), [brush geometry tests](../src/tests/HammerMcp.Tests/BrushGeometryTests.cs), [procedural tests](../src/tests/HammerMcp.Tests/ProceduralGeometryTests.cs), [I/O tests](../src/tests/HammerMcp.Tests/EntityIoTests.cs), [prefab tests](../src/tests/HammerMcp.Tests/PrefabVmfTests.cs), [VisGroup tests](../src/tests/HammerMcp.Tests/VisGroupVmfTests.cs) and [workshop plan tests](../src/tests/HammerMcp.Tests/WorkshopPlanTests.cs). Planner/unit tests do not establish native hook or Undo behavior on an untested Hammer build.
