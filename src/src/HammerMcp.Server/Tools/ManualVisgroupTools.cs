using System.ComponentModel;
using System.Runtime.Versioning;
using HammerMcp.Core.Maps;
using ModelContextProtocol.Server;

namespace HammerMcp.Server.Tools;

public sealed record ManualFilterResult(bool Ok, string Mode, string Message, string? Revision = null,
    object? Groups = null, int[]? ChangedBrushes = null, int[]? ChangedEntities = null,
    bool? PreviousShown = null, bool? Shown = null, string? SceneRevision = null);

[McpServerToolType]
[SupportedOSPlatform("windows")]
public sealed class ManualVisgroupTools(TerrainTools terrain)
{
    [McpServerTool(Name = "visgroup_live", Destructive = false, Idempotent = false)]
    [Description("Inspect the manual VisGroups in the current Hammer++ User tree. For a unique visible leaf, specify name, shown and the returned filter revision. Preview defaults to true. False sets the checkbox and reads back the new tree and changed IDs. Only manual leaf filters currently exposed in the User tab. No scrolling, global Show All, group membership edits, file writes or automatic retries. May change the selection. To restore, set previousShown with a fresh filter revision. This filter has no guaranteed Undo group. On mode=inspect re-read first.")]
    public ManualFilterResult Visibility(string? name = null, bool? shown = null, string? revision = null, bool preview = true) =>
        terrain.ManualFilter(name, shown, revision, preview);
}

public sealed partial class TerrainTools
{
    internal ManualFilterResult ManualFilter(string? name, bool? shown, string? revision, bool preview)
    {
        static ManualFilterResult Refuse(string message) => new(false, "refused", message);
        static object Rows(ManualVisibility tree) => tree.Groups.Select(row => new
        {
            row.Name, row.Depth, row.Leaf, row.OnScreen,
            shown = row.State is 1 or 2 ? (bool?)(row.State == 2) : null
        }).ToArray();
        lock (Gate)
        {
            bool sent = false;
            try
            {
                if (target.Adapter is not { CanFilter: true } adapter) return Refuse("Require hammer_status.adapter.manualFilters.");
                var bound = Bind().Bound;
                (ManualVisibility Tree, string Hex) Read(WorldRead world)
                {
                    if (_world?.Bound != bound || !ReferenceEquals(target.Adapter, adapter))
                        throw new InvalidOperationException("The selected document changed.");
                    var result = adapter.ManualFiltersAsync(bound.Window).GetAwaiter().GetResult();
                    if ((string?)result["type"] != "manual_filters" || (string?)result["tree"] is not { } hex)
                        throw new InvalidOperationException((string?)result["message"] ?? "Manual filter read failed.");
                    if (Bind().Bound != bound) throw new InvalidOperationException("Document changed while reading filters.");
                    return (ManualVisibility.Parse(hex, world.Revision), hex);
                }
                var before = ReadWorld(bound.Path);
                var (tree, data) = Read(before);
                if (name == null && shown == null && preview)
                    return new(true, "list", "Manual User tab filters.", tree.Revision, Rows(tree), SceneRevision: before.Revision);
                if (string.IsNullOrEmpty(name) || shown == null || string.IsNullOrEmpty(revision))
                    return Refuse("Supply name, shown and the filter revision from visgroup_live.");
                var group = tree.RequireLeaf(name, revision);
                bool was = group.State == 2;
                if (was == shown || preview)
                    return new(true, was == shown ? "unchanged" : "preview", "No filter changed.", revision,
                        PreviousShown: was, Shown: shown, SceneRevision: before.Revision);
                // Only Auto mode exposes CanFilter. Hold the scene gate through the read-back.
                if (target.Changes.AskUser) return Refuse("Manual filter changes require Auto mode.");
                sent = true;
                var reply = adapter.ManualFiltersAsync(bound.Window, before.Scene.Revision, group.Index,
                    shown.Value ? 2 : 1, data).GetAwaiter().GetResult();
                if ((string?)reply["type"] == "refused") return Refuse((string?)reply["message"] ?? "Filter refused.");
                if ((string?)reply["type"] != "filter_posted") throw new InvalidOperationException("Unclear editor response.");
                var after = ReadWorld(bound.Path);
                var (current, _) = Read(after);
                var final = current.RequireLeaf(name, current.Revision);
                if ((final.State == 2) != shown || final.Index != group.Index)
                    throw new InvalidOperationException("Requested manual checkbox was not confirmed.");
                var brushes = after.Scene.ChangedBrushes(before.Scene);
                var entities = after.Scene.ChangedEntities(before.Scene);
                string? warning = MapActivity.Record(before.Path, () => MapActivity.Scene("visgroup_live", before, after));
                return new(true, "live", $"Checkbox verified. Observed {brushes.Length} brush and {entities.Length} entity changes. " +
                    "Set previousShown with the new revision to restore. ID lists limited to 512 each." +
                    (warning == null ? "" : " " + warning), current.Revision, Rows(current),
                    brushes.Take(512).ToArray(), entities.Take(512).ToArray(), was, shown, after.Revision);
            }
            catch (Exception e) when (Recoverable(e))
            {
                if (!sent) return Refuse(e.Message);
                _world = null;
                return new(false, "inspect", e.Message + " Re-read visibility before another change.");
            }
        }
    }
}
