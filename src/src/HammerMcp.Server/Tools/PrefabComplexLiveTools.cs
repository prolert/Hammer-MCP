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
    [Description("Prepare a SHA/revision-checked complex prefab and optionally insert it into unsaved Hammer++. Requires current scene_live revision, local prefabPath, namespace, optional anchor/position [x,y,z]. Translation locks UV and rewrites closed I/O/parent names. Default route uses nativePointInsert for visible ungrouped plain solids and points in one native Undo. For editor groups use editorPaste=true, which requires an unminimized UI. That route opens an owned temporary source tab, verifies its readback, copies it, pastes in place once, closes only the clean source and verifies two destination VMF exports including original objects, nested editor groups, manual VisGroups, memberships, side data and I/O. Commit requires allowClipboardOverwrite=true and replaces the internal Hammer++ object clipboard. The Windows clipboard is protected against writes during Copy. If it is busy no copy or paste is sent. Preview does not access the clipboard. Hidden/visibility-disabled sources are refused. Both routes require expectedPrefabHash and expectedPreviewHash from the same preview for preview=false and keep the input file locked. includeVmf=true returns the fragment. Source file data and active-map file are never replaced. Editor route reports actual created IDs and leaves changes unsaved. configName resolves real VTF dimensions for whole-period UV wrapping during source loading. Hammer may propagate a top-level group color to descendants. Reported normalizations and a color warning disclose that behavior while root colors and hierarchy remain verified. Its Undo grouping needs editor QA. On inspect stop and inspect the map/Undo before any retry.")]
    public object Preview(string revision, string prefabPath, string nameSpace, float[]? anchor = null,
        float[]? position = null, string? expectedPrefabHash = null, string? expectedPreviewHash = null,
        bool includeVmf = false, bool preview = true, bool editorPaste = false, bool allowClipboardOverwrite = false,
        string? configName = null)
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
            if (editorPaste)
            {
                dispatched = !preview;
                var editorResult=terrain.ApplyEditorPrefab(revision,prepared,preview,allowClipboardOverwrite,configName);
                return new
                {
                    ok=editorResult.Ok,mode=editorResult.Mode,readOnly=preview,
                    route="editor",liveCommitAvailable=editorResult.Ok,
                    result=editorResult,revision=editorResult.Revision,sourceRevision=revision,
                    targetPath=before.Path,prefabPath=Path.GetFullPath(prefabPath),prefabHash,previewHash=prepared.PreviewHash,
                    previewVmf=includeVmf?prepared.Vmf:null,
                    report=prepared.Report with { LiveCommitAvailable=editorResult.Ok,CommitBlockers=editorResult.Ok?[]:[editorResult.Message], IntegrationPlan=[], Limitations=["Editor Copy/Paste Special requires explicit permission to replace the editor clipboard and an unminimized UI.","Source loading may add editor/FGD defaults; these are captured and checked in the pasted result.","Hidden sources and unsupported dependencies are refused. Compile/runtime behavior and Undo grouping require separate validation."] },
                    requiresClipboardOverwrite=true,clipboardScope="editor",protectWindowsClipboardDuringCopy=true,
                    limitation="Editor route opens an owned temporary tab and uses Copy/Paste Special. It requires an unminimized UI and explicit allowClipboardOverwrite=true at commit. Source/readback and destination full VMF exports verify preserved hierarchy and attributes. Undo grouping requires a separate editor QA check."
                };
            }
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
