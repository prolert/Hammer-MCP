# Native terrain editing implementation plan

**Goal** — Apply ID-preserving changes to several displacement grids with one native Hammer Undo and no per-stroke VMF export.

**Architecture** — Extend the opt-in Hammer-MCP adapter with narrow editor operations on Hammer's UI thread. Keep computation, planning, approval and validation in C#. Use a separate verified copy when the native route is unavailable and stop on uncertain outcomes.

**Tech stack** — .NET 10, C++20, Windows x64, standalone Hammer++ 8873, Source 1 VMF.

**Specification** — The existing [terrain workflow](../../terrain-vision.md) plus a single editor transaction for arbitrary interior and seam edits, fresh reads, picking, background operation and measured timings. Execute in stages with Superpowers and regression tests.

## Global constraints

Only the tested, fingerprinted editor and its matching adapter may use the native path. Use the existing opt-in connection and no global input. Keep all other editor and offline modes usable. Never replace brushes to satisfy a same-ID request. Use a disposable VMF on a separate, non-input Windows desktop for live tests. Keep private maps, binary analysis, paths and local configuration out of the release.

## Review focus

- A switched document, wrong version or competing edit must fail before mutation.
- Wrong, missing, duplicated or hidden IDs must never redirect a patch to another face.
- A disconnected client or failed postcondition must not trigger a retry after dispatch.
- Undo must retain pre-existing work, preserve the native redo stack for read-only operations and persist correct data after Save.
- No background operation should restore a minimized editor or take keyboard focus.

## Stages

1. **Direct grids.** Establish the editor's actual displacement read and update behavior. Build the Windows adapter in `src/native`. Compare IDs, power, positions and alpha against exported grids using a read-only probe before enabling changes.
2. **Undo.** Verify a single history record for a mixed multi-face change. Test Undo and Redo on the lab and compare a saved VMF. Gate writes by product identity, document identity and live revision. Prove rejected edits do not enter history.
3. **Incremental reads.** Add a revisioned read path to the server's terrain session. Compare changed tiles, test stale and missing faces, count VMF exports and retain explicit copy output.
4. **Sew and smooth.** Route validated operations on adjacent faces through the same transaction. Compare the full result with the staged plan and recheck edges and triangles.
5. **Picking.** Resolve actual live grid coordinates to unambiguous vertex addresses. Test tilted surfaces, occlusion and unknown targets.
6. **Live changes.** Refresh terrain views after manual changes and Undo without taking focus. Test edits outside the draft, conflicts and pause behavior.
7. **Batching and background mode.** Expose one bounded request for multiple strokes and verify a minimized inactive window retains its state throughout. Keep camera and UI operations explicit.
8. **Profiling and delivery.** Measure matching operations against upstream develop and previous preview on identical fixtures. Report median latency, trial count and percentage change. Separate unavailable features from speed comparisons. Run the .NET tests, file and editor smoke tests, native build and VBSP/VVIS/VRAD on the generated lab before packaging.

## Verification commands

From `src` run `dotnet build HammerMcp.sln -c Release`, `dotnet test --solution HammerMcp.sln -c Release --no-build` and the file-based tests under `tests`. From the repository root build `src/native` with CMake and Visual Studio. Compare saved results in an independent CLI session. Publish only verified outputs.
