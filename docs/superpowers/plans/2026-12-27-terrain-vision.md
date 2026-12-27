# Terrain and vision implementation plan

**Goal** — Make visible Hammer++ terrain edits fast and verifiable, with a separate VMF for operations the editor cannot safely perform.
**Architecture** — .NET 10 C# on develop. A snapshot holds displacement faces and their original VMF. Editing commands stage changes. The user can preview the result, apply supported operations in the current editor and keep a separate file for the rest.
**Specification** — Provide a camera and selection path, cached access, spatial lookup, seams, local surface editing, previews, validation, undo and a safe live handoff. Never replace the open VMF. No personal map data in this repository.

## Review focus

Reversed grid winding, stale revisions, mixed powers, partial live failures and selecting the wrong process must all be covered.

## Stages

1. [x] Connection and vision. Test PID and camera constraints in HammerMcp.Cli/Program.cs and HammerMcp.Server/Tools. Reuse the standalone editor adapter. Verify a real capture.
2. [x] Fast reads. Test invalidation and additional game mounts before wiring the cache to StatusTools and MapTools. Measure repeated requests.
3. [x] TerrainDocument and TerrainSeams in HammerMcp.Core/Maps. Pin asymmetric corner order and mixed-power edges with synthetic tests. Compare positions against a local compiled map.
4. [x] Terrain editing. Test alpha-only writes, smoothing, geometry and displacement limits. Stage edits on cloned faces. Reject changes that break connected edges.
5. [x] Hammer++ integration. Test copy creation, snapshot conflicts, selection safety, and the live path on a disposable two-patch document. Use explicit destinations for edits and report failures.
6. [x] Build and verify. Run dotnet test and dotnet build from src. Publish local CLI and app. Exercise the MCP protocol, inspect files, commit targeted code, verify the fork's head.
