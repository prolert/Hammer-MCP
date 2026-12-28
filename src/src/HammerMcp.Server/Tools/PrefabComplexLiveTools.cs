using System.ComponentModel;
using System.Numerics;
using System.Runtime.Versioning;
using HammerMcp.Core.Maps;
using ModelContextProtocol.Server;

namespace HammerMcp.Server.Tools;

/// <summary>Full complex preview plus a strictly validated clipboard-free native subset.</summary>
[McpServerToolType]
[SupportedOSPlatform("windows")]
public sealed class PrefabComplexLiveTools(HammerTarget target, TerrainTools terrain)
{
    [McpServerTool(Name = "prefab_complex_live", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("Prepare a complete SHA/revision-checked complex prefab and optionally insert the supported subset directly into unsaved Hammer++. Requires current scene_live/workshop_inspect revision, absolute local prefabPath, namespace, optional anchor/position [x,y,z]. Translation position-anchor locks UV; internal point I/O/parent names are rewritten and checked against live targetnames. preview=true returns prefabHash, canonical previewHash, full geometry/entities/groups manifest and optional includeVmf=true fragment. Capability nativePointInsert plus ApplyPrefab native preflight enables commit only for visible UNGROUPED ordinary world brushes + point entities/I/O. Groups/VisGroups, hidden objects, custom editor/side metadata, non-default rotation/lightmap/smoothing, non-ASCII/quoted native fields and unsupported dependencies remain full-preview-only. preview=false REQUIRES BOTH expectedPrefabHash and expectedPreviewHash from the same reviewed request; the file stays locked and target PID/path/revision are checked. Typed native insertion uses one Undo, returns actual created brush/entity IDs, and leaves the map unsaved. No clipboard access, global input, active-map replacement/write or disk copy. Native failure after dispatch returns inspect; stop and inspect Undo history, never retry blindly.")]
    public object Preview(string revision, string prefabPath, string nameSpace, float[]? anchor = null,
        float[]? position = null, string? expectedPrefabHash = null, string? expectedPreviewHash = null,
        bool includeVmf = false, bool preview = true)
    {
        bool dispatched = false;
        try
        {
            if (string.IsNullOrWhiteSpace(revision) || revision.Length > 200)
                throw new ArgumentException("Supply an explicit current scene_live/workshop_inspect revision.", nameof(revision));
            if (!Path.IsPathFullyQualified(prefabPath) || !Path.GetExtension(prefabPath).Equals(".vmf", StringComparison.OrdinalIgnoreCase) ||
                new Uri(prefabPath).IsUnc || prefabPath.StartsWith(@"\\", StringComparison.Ordinal))
                throw new ArgumentException("prefabPath must be an absolute local .vmf file.", nameof(prefabPath));
            var from = Coordinate(anchor ?? [0,0,0]);
            var to = Coordinate(position ?? [0,0,0]);
            if (target.Control.Paused || target.SavedVmf is not null || target.Adapter?.CanUseScene != true)
                throw new InvalidOperationException("Complex live prefab requires an active attached Hammer++ native scene reader; --vmf is not a live target.");
            var pid = target.Current()?.ProcessId;
            var before = terrain.ReadWorld();
            if (before.Revision != revision) throw new InvalidOperationException("Stale scene revision. Inspect the current target and preview again.");
            using var locked = new FileStream(prefabPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (locked.Length > PrefabComplexPlan.MaxBytes) throw new InvalidDataException("Complex prefab exceeds the 2 MiB input budget.");
            var bytes = new byte[checked((int)locked.Length)];
            locked.ReadExactly(bytes);
            string prefabHash = PrefabLiveGeometry.VerifyFileHash(bytes, expectedPrefabHash, requireHash:!preview);
            var saved = TerrainTools.ReadSaved(prefabPath);
            int maximum = before.Scene.Brushes.Keys.Concat(before.Scene.Entities.Keys)
                .Concat(before.Scene.Brushes.Values.SelectMany(b => b.Faces.Select(f => f.Id))).DefaultIfEmpty(0).Max();
            var names = before.Scene.Entities.Values.Select(e => e.TargetName).OfType<string>();
            var prepared = PrefabComplexPlan.Create(saved.Text, nameSpace, from, to, names, maximum);
            _ = PrefabComplexNative.VerifyPreviewHash(prepared,expectedPreviewHash,requireHash:!preview);
            PrefabComplexNativeObjects? native = null;
            WorkshopResult? preflight = null;
            string? refusal = null;
            try
            {
                native = PrefabComplexNative.Prepare(prepared);
                if (!terrain.NativePointInsertAvailable) refusal = "The active adapter does not provide nativePointInsert. Full preview is available; clipboard fallback is disabled.";
                else
                {
                    preflight = terrain.ApplyPrefab(revision,native.Solids,native.Points,true);
                    if (!preflight.Ok) refusal = preflight.Message;
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException or InvalidOperationException or FormatException or OverflowException)
            { refusal = ex.Message; }
            var after = terrain.ReadWorld();
            if (after.Revision != revision || !SameScope(after.Path))
                throw new InvalidOperationException("The active document/scene changed while preparing the complex prefab; result discarded.");
            bool canCommit = native is not null && refusal is null && preflight?.Ok == true && terrain.NativePointInsertAvailable;
            if (!preview && !canCommit) throw new InvalidOperationException(refusal ?? "Native point insertion capability changed. Preview the current target again.");
            WorkshopResult? result = preflight;
            if (!preview)
            {
                dispatched = true;
                result = terrain.ApplyPrefab(revision,native!.Solids,native.Points,false);
                if (result.Mode == "native")
                {
                    var current = terrain.ReadWorld();
                    if (!SameScope(current.Path) || current.Revision != result.Revision)
                        throw new InvalidOperationException("The scene/document changed after native dispatch. Inspect the document and Undo history.");
                }
            }
            var report = prepared.Report with
            {
                LiveCommitAvailable = canCommit,
                CommitBlockers = canCommit ? [] : [refusal ?? "Native point insertion is unavailable."]
            };
            return new
            {
                ok = preview || result?.Ok == true, mode = preview ? "preview" : result?.Mode,
                readOnly = preview, liveCommitAvailable = canCommit, nativePreflight = preflight, result = preview ? null : result,
                targetPath = before.Path, revision = preview ? revision : result?.Revision, sourceRevision = revision,
                prefabPath = Path.GetFullPath(prefabPath), prefabHash, previewHash = prepared.PreviewHash,
                previewVmf = includeVmf ? prepared.Vmf : null, previewEncoding = "UTF-8 without BOM; hash covers the exact canonical VMF string",
                previewBytes = System.Text.Encoding.UTF8.GetByteCount(prepared.Vmf), report
            };

            bool SameScope(string path) => string.Equals(path,before.Path,StringComparison.OrdinalIgnoreCase) && target.Current()?.ProcessId == pid;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or InvalidOperationException or ArgumentException or
            UnauthorizedAccessException or FormatException or OverflowException or NotSupportedException or TimeoutException or System.ComponentModel.Win32Exception)
        {
            return new { ok = false, mode = dispatched ? "inspect" : "refused", readOnly = !dispatched, liveCommitAvailable = false,
                error = ex.Message + (dispatched ? " Native dispatch may have occurred. Inspect the map/Undo history; do not retry automatically." : "") };
        }
    }

    private static Vector3 Coordinate(float[] value) => value is { Length:3 } ? new(value) :
        throw new ArgumentException("anchor/position require [x,y,z].");
}
