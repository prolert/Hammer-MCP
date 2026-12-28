# Adapter ↔ server protocol (named pipe)

Pipe `\\.\pipe\hammer-mcp-adapter-<hammer pid>`, created by the adapter (server side of the pipe, local clients only);
the Hammer-MCP server connects as the client. One UTF-8 JSON object per line (`\n`). Either side may send at any time.

- Messages **to the adapter** have `"cmd"`, messages **from the adapter** have `"type"`.
- A request that expects an answer carries `"id"` (any string); the answer repeats it.
- Unknown fields are ignored; unknown `cmd` / `type` → `{"type":"error","message":...}` (adapter) or ignored (server).

## Layer 0 — lifecycle (implemented)

| direction | message | meaning |
|---|---|---|
| adapter → | `{"type":"hello","adapter":"x64","version":"0.1.0","pid":N,"build":"hpp-tf2-8873-x64","support":"menu","editorSha256":"…"}` | first line after connect; `adapter` = bitness of the DLL, `build` = registry id it found, `support` = registry `injectAdapter` level |
| → adapter | `{"cmd":"ping"}` | heartbeat (server: every ~5 s; no pong for ~15 s = adapter gone) |
| adapter → | `{"type":"pong"}` | |
| → adapter | `{"cmd":"unload"}` | adapter answers `{"type":"bye"}`, removes its menu, restores the window procedure and unloads itself |

## Layer 1 — the MCP menu in Hammer

The adapter adds an **MCP** menu to Hammer's main menu bar. Items:

| item | enabled when | on click, adapter sends |
|---|---|---|
| Agent: active / **paused** (check mark = paused) | always | `{"type":"menu","item":"pause"}` or `"resume"` |
| Send selection to agent | layer 2 (greyed until then) | `{"type":"selection","items":[…]}` (layer 2) |
| Chat with the agent… (was "Ask agent…" before layer 1.1) | always | opens the chat window, see Layer 1.1 |
| Pending changes (N)… | approval mode is `ask` and N > 0 | `{"type":"menu","item":"pending","id":"…"}` → server answers `{"cmd":"pending","id":"…","items":[{"id":"c1","text":"create light …"}]}` → dialog → `{"type":"approval","apply":["c1"],"reject":["c2"]}` |
| Undo agent's last step | server says `canUndo` | `{"type":"menu","item":"undo_agent_step"}` (the server reverts its own last edit group) |
| Activity log… | always | `{"type":"menu","item":"log","id":"…"}` → server answers `{"cmd":"log","id":"…","lines":["12:01 create light …", …]}` (last ~200) → adapter shows them |
| Status… | always | shows the last `state` (no message) |
| Disconnect adapter | always | `{"type":"menu","item":"disconnect"}` → the server sends `unload` |
| About Hammer-MCP adapter… | always | no message: icon, adapter version, server version (from `state`), build id + first 12 hex of sha256, state, links |

The server pushes its state right after `hello` and whenever it changes; the adapter uses it for check marks, enabling,
the pending counter, Status and About:

```json
{"cmd":"state","server":"0.6.0","mode":"Auto","agent":"active","approval":"auto","pending":0,"canUndo":true}
```

- `agent`: `active` | `paused` — paused means the server refuses every edit from the agent (shell channel too).
- `approval`: `auto` | `ask` (approval mode; `pending` = changes waiting for the user).
- The server may also send `{"cmd":"notify","text":"…"}` — the adapter flashes the Hammer window and shows the text in the
  status of the MCP menu (no modal popups from the server side).

The adapter never decides anything itself: pause, approval and undo live in the server, the menu only asks for them.

## Layer 1.1 — chat, live log, approval list, build profile (agreed 2026-11-14)

**Chat replaces "Ask agent…"**: the menu item **Chat…** opens a tool window (a plain window owned by Hammer, opened from the menu; docking into Hammer's side panels comes with the MFC work later)
where the user writes to the agent and sees its answers.

| direction | message | meaning |
|---|---|---|
| adapter → | `{"type":"chat","text":"…"}` | the user wrote in the chat (old `{"type":"ask"}` is still accepted, same meaning) |
| → adapter | `{"cmd":"chat","from":"user"\|"agent","text":"…","at":"HH:mm:ss"}` | a chat line to show; the server echoes the user's own lines too, so every window shows the same history |
| adapter → | `{"type":"menu","item":"chat_history","id":"…"}` | sent when the chat window opens |
| → adapter | `{"cmd":"chat_history","id":"…","items":[{"from":"user","text":"…","at":"…"}, …]}` | last ~200 lines |

The agent gets the user's lines through `user_requests` / `hammer_status` as before and answers with a new MCP tool
(`say_to_user(text)`), which the server turns into `{"cmd":"chat","from":"agent",…}`.

**Live activity log**: **Activity log…** opens a tool window; it asks once (`{"type":"menu","item":"log","id":…}` →
`{"cmd":"log",…}` as before) and then the server pushes every new line while connected:
`{"cmd":"log_line","line":"12:01 create light …"}` (the adapter keeps the newest ~500).

**Approval list**: **Pending changes (N)…** opens a list with a check box per change (like the app's window):
Apply selected / Apply all / Reject all → the same `{"type":"approval","apply":[…],"reject":[…]}`.

**Build profile**: right after `hello` the server sends the profile of the build the adapter reported (from its registry,
which a `registry/hammers.json` next to `hammer-mcp.exe` overrides):
`{"cmd":"profile","build":"hpp-tf2-8873-x64","support":"menu","features":{}}`. The adapter uses it instead of the
copy embedded in its resources (the fallback when no server sent one). `features` (signatures / offsets per feature)
arrive with layer 2; until then it is empty.

All adapter windows (chat, log, approval, status, about) show the Hammer-MCP icon in the title and in the body.

**Adapter side (implemented 2026-11-14):**
- Menu items carry icons (glyphs of Segoe Fluent Icons / Segoe MDL2 Assets in the menu text colour; About = the Hammer-MCP logo); no icon font (Windows 7/8) = text-only items.
- A chat line `from:"agent"` opens the chat window if it is closed, without taking the focus from the map. The user's own line shows up only when the server echoes it.
- Enter sends, Shift+Enter is a new line, Esc closes a window, Tab moves between controls. Keys typed in adapter windows never reach Hammer's accelerators (a `WH_GETMESSAGE` hook handles them first), so Delete / Ctrl+Z in the chat do not touch the map.
- Pending list: **Apply selected** applies the checked rows and leaves the unchecked ones pending; **Later** closes the window. While the list is open, a `state` with another `pending` count makes the adapter ask for the list again.
- `profile` for a `build` other than the one in `hello` is ignored; `support` from the profile replaces the built-in level (Status shows "profile from the server").
- Activity log and chat keep the newest 500 / 200 lines.

## Layer 2 — live reading (2026-11-15; first build: Valve Hammer Editor 3.5)

The adapter reads what Hammer holds in memory: the selection and the 3D camera. Nothing build-specific is compiled in:
the layout comes from the server's registry entry (`"memory"` in `registry/hammers.json`) as the profile's `features`,
a flat object of `"name": "0x…"`:

| name | meaning |
|---|---|
| `module` | module the addresses are relative to (default: the exe) |
| `activeDoc` | address (module-relative) of the global pointer to the active map document |
| `doc.vtable` | the document's vtable (module-relative); checked before anything is read |
| `doc.views`, `doc.selection` | offsets of the document's view list and selection list (MFC `CPtrList`) |
| `doc.selectionBounds` | offset of the selection's mins (maxs follow) |
| `view3d.vtable`, `view3d.camera` | the 3D view's vtable and the offset of its camera pointer |
| `camera.position`, `camera.matrix` / `camera.forward`, `camera.fov` | camera fields; `matrix` = OpenGL modelview (forward = minus its third row) |
| `doc.setCamera` | address (module-relative) of the document method that moves the camera of every view: `void (const Vector* position, const Vector* target, const float* zoom2d)`, thiscall on the document, any argument may be null; it rebuilds the matrices and marks the views for redraw. UI thread only |
| `object.origin`, `.mins`, `.maxs`, `.parent` | fields of every map object |
| `entity.vtable`, `.className`, `.classNameLength`, `.keyValues`, `.keyValueCount`, `.keyValueSize`, `.keyLength`, `.valueOffset`, `.valueLength` | entities: class name and the key/value array |
| `solid.vtable`, `.faces`, `face.size`, `.texture`, `.textureLength` | solids: the face array (`new[]`, count right before it) and each face's texture |

A feature is on only when every field it needs is named and lengths (`…Length`) are 1…4096, strides (`entity.keyValueSize`, `face.size`) 1…64 KB; otherwise it answers with an error that names the bad key (also in MCP > Status). Every read goes through
`ReadProcessMemory` on the adapter's own process (a wrong address = an error, never a crash) and runs on Hammer's UI
thread. Other objects in the selection are reported by their RTTI class name (`group`, `sprite`, …).

| direction | message | meaning |
|---|---|---|
| → adapter | `{"cmd":"get_selection","id":"…"}` | → `{"type":"selection","id":"…","count":N,"bounds":{"mins":[…],"maxs":[…]},"items":[…],"truncated":true?}` (first 200 items) |
| → adapter | `{"cmd":"get_camera","id":"…"}` | → `{"type":"camera","id":"…","position":[…],"forward":[…],"yaw":°,"pitch":° (positive = down),"fov":°}` |
| → adapter | `{"cmd":"set_camera","id":"…","view":"x y z tx ty tz"}` | moves the camera of all views to x y z, looking at tx ty tz, with Hammer's own method (`doc.setCamera`); → the new `camera`. The 2D views are centred there too |
| adapter → | `{"type":"selection",…}` without `id` | the user chose **Send selection to agent** (enabled when the server is connected and the layout has a selection) |
| adapter → | `{"type":"error","id":"…","message":"…"}` | no map open, layout does not match, Hammer busy (no answer from its window in 3 s) |

Items: `{"kind":"entity","className":…,"origin":[…],"mins":[…],"maxs":[…],"keyValues":{…}}`,
`{"kind":"solid","mins":[…],"maxs":[…],"faces":6,"textures":[…],"entity":"func_door"?}` (`entity` = the owning brush entity).


### Layer 2 — Source Hammer layouts (`"layout": "source"`)
Source Hammer (stock Valve, Hammer++) keeps the same data in other containers, so its layouts carry `"layout": "source"`
and `"module"` (addresses are relative to `hammer_dll.dll` / `hammerplusplus_dll.dll`, not to the exe):

| key | meaning (Hammer++ 8862 x86 value) |
|---|---|
| `activeDoc`, `doc.vtable` | as for GoldSrc (`0x931280`, `0x74d8b4`) |
| `doc.selection` | **pointer** to the document's `CSelection` (`0x9f0`) |
| `selection.list` | the `CUtlVector<CMapClass*>` inside `CSelection` (`0xc`): memory pointer, then allocated, grow, size |
| `selection.blockItem`, `selection.blockObject` | Hammer++ 8846–8849 only: the list is a `CUtlVector` over `CUtlBlockMemory` (block pointer array, block count, `indexMask:27`/`indexShift:5`, then size); item *i* is `blocks[i >> shift] + (i & mask) * blockItem` and holds the object pointer at `blockObject` (`0xc`, `0x8`). Both or neither |
| `object.origin`, `object.mins`, `object.maxs`, `object.parent` | `CMapClass` fields; mins/maxs = the box Hammer's own selection bounds use |
| `entity.className` (+`Length`), `entity.keyValues` | in the `CEditGameClass` part of `CMapEntity` (`0x144`, `0x124`) |
| `kv.nodes`, `kv.alloc`, `kv.root`, `kv.nodeSize`, `kv.left`, `kv.right`, `kv.key`(+`Length`), `kv.value`(+`Length`) | the keyvalue `CUtlDict` (a red-black tree with 16-bit indices): node array, its size, root index, node stride, child links, `MDkeyvalue` key / value |
| `solid.faces`, `solid.faceCount` | Contiguous face array pointer and 32-bit count in Hammer++ |
| `solid.faceBlocks`, `solid.faceBlockSize`, `solid.faceCount16` | Alternative used by stock SDK 2013 SP. The solid contains an inline table of block pointers, with a fixed number of faces per block and a signed 16-bit total count |
| `face.size`, `face.texture`(+`Length`) | Face stride and material name within each face |

The adapter walks the keyvalue tree from its root (never the raw node array), checks every index against the array
size and stops after 128 nodes. Camera keys are optional for Source layouts until they are found.

Episode One (2007) Hammer keeps an entity's keyvalues as a flat `CUtlVector<MDkeyvalue>` instead of a `CUtlDict`: its Source
layout carries the GoldSrc-style array keys (`entity.keyValueCount`, `entity.keyValueSize`, `entity.keyLength`,
`entity.valueOffset`, `entity.valueLength`; `entity.keyValues` is the vector, whose first field is the data pointer)
instead of the `kv.*` tree keys. A Source layout needs one of the two sets complete.

## Native scene snapshot

The optional standalone Hammer++ profile advertises `terrainProtocol=1` and `sceneProtocol=1` only for the verified x64 build. These calls require active Auto mode and the matching document window. The adapter dispatches through the existing UI-thread handler. A failed check rejects the operation. Grid edits use `terrain_edit`. The optional `workshopProtocol=1` enables the bounded scene edit described below.

- `scene_read` takes the same decimal document window string as `terrain_read`, an optional terrain `revision` and a separate `sceneRevision`. Both snapshots use the same UI dispatch. The response is a terrain frame with additional `sceneRevision`, `sceneDelta`, `brushCount`, `entityCount`, `sceneChanged`, `sceneRemoved` and `sceneData` fields. Missing or unmatched revisions trigger full transfers of the corresponding frame.
- Positive `brushId` requests only that brush's face data. The `brush_faces` response contains one isolated record in `sceneData`. The owner field is omitted semantically and encoded as zero. Neither baseline changes.
- The scene fields carry hex-encoded little-endian records. Integers and flags are 32-bit, coordinates are finite binary32 and strings use a byte count followed by UTF-8. Each deletion is a kind and ID pair. Records begin with kind, ID and hidden flag. Kind 1 adds owner ID, face count and faces. Each face has side ID, displacement flag, material, three plane points, two five-float texture axes, vertex count and XYZ polygon points. Kind 2 adds a brush-owner flag, XYZ origin, class name, property count and key/value strings.
- The scene budget is 100,000 solids, 100,000 entities and 128,000,000 binary record bytes. The reader rejects missing owners, duplicate IDs, malformed fields or trailing data. The adapter does not expose a generic memory access operation.

### Workshop protocol 1

With the negotiated extension, `scene_read` can set numeric `includeOutputs=1`. Its entity record kind is 3 with the kind 2 layout followed by the number of ordered connections. Each contains output, target, input and parameter strings, float delay and integer fire count. Deletions still use entity kind 2. Clients without the extension continue to use kind 2.

`scene_edit` requires the document, both revision strings and a hex patch from the checked geometry planner. It revalidates the foreground document within the attached editor, snapshot contents, operation budget and object ownership on the UI thread. The window may stay minimized. Changes use one native history group. A successful response includes the updated scene and terrain frames, including outputs. Validate the returned polygons, IDs, key values and output order. Only `refused` indicates a refusal before history starts. On `inspect`, a disconnect or a verification mismatch, inspect the editor before doing anything else. Never blindly replay a write.

A patch starts with 1..256 operations. Each operation has an integer kind and object ID. Kind 1 updates planes using the complete side-ID set of one existing plain world solid. Kind 2 changes selected keys, optionally moves a point entity and appends outputs. Kind 3 creates a solid from planes, material and U/V axes with zero input IDs. Kind 4 removes an ordinary world solid for topology changes and requires an empty selection. The protocol is implemented in [WorkshopPlan](../src/HammerMcp.Core/Maps/WorkshopPlan.cs) and [workshop.inl](adapters/base/workshop.inl).

### Preview 9 manual VisGroups

- `manualGroupProtocol=1` enables `manual_groups` and the checked edit request on the supported x64 profile. The returned tree encodes manual group IDs, parents, names, visibility and memberships. The operation must refer to the current document, revision and tree.
- The edit kinds are visibility, creation, renaming, reparenting, leaf deletion, assignment and removal of membership. Group creation returns the editor-assigned ID. The server verifies both tree and scene after dispatch. Automatic groups are excluded. Changing visibility can remove hidden objects from the selection. Undo coverage varies by operation.

### Preview 8 optional extension

- `pointProtocol=1` on a workshop-enabled profile permits operation 7 in the existing scene edit packet. It carries an int32 zero ID, a length-prefixed ASCII point class (1 to 63 letters, digits or underscores), then the operation 2 body with a mandatory origin. No key deletion or output replacement. The class cannot be worldspawn, func_* or trigger_*. Model keys are reserved.
- The editor assigns IDs and records point creation in the same history group as the rest of the batch. Verify the inserted points and their outputs against the returned scene. If verification fails after dispatch, inspect the document before taking further action.
- Adapter refresh uses the existing unload acknowledgement and handshake. A disconnected pipe alone is insufficient. CLI session switching only releases the connection.

### Preview 7 optional extensions

- With `materialProtocol=1`, kind 5 sets a subset of the existing solid's faces. The payload contains a count and records of side ID, material, U axis and V axis. It does not contain planes.
- With `entityEditProtocol=1`, kind 6 uses the entity layout and appends an integer replacement flag, deletion count and key strings. The flag treats the output records as the entire ordered list, including an empty list. Kind 2 keeps its original append behavior.
- With `editorFrameProtocol=1`, `editor_frame` requires the active document handle and accepts `maxSize` (128–2048). The verified x64 editor and shader module render one active 3D view on the UI thread, resolve MSAA, then crop and scale when supported. The response includes source and delivered sizes and hex BGRA pixels. An optional projection contains 19 little-endian floats (eye position and a row-major inverse view-projection matrix). No desktop capture, persistent graphics hook or arbitrary view address is involved. Driver readback and freshness after presentation depend on the machine. Blank images fall back at the tool layer.
- With `filterProtocol=1`, `manual_filters` returns the manual tree as a hex frame. Its int32 count precedes preorder rows of depth, state image index, leaf flag, visible-row flag and byte-prefixed UTF-16LE name. A requested change requires the exact preceding tree as `patch`, a zero-based groupIndex, desiredState 1 or 2 and a fresh sceneRevision. The adapter verifies the tree, document, scene and checkbox hit before addressing a leaf on the User tab. The server verifies the resulting tree in a separate read. This sets visibility independently of edit history.
