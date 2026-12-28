using System.ComponentModel;
using System.Runtime.Versioning;
using HammerMcp.Core.Maps;
using HammerMcp.Shell;
using ModelContextProtocol.Server;

namespace HammerMcp.Server.Tools;

public sealed record LiveVisgroupMembershipResult(bool Ok, string Mode, string Message,
    string? Revision = null, int? BrushId = null, string? Name = null, bool? Create = null,
    int? GroupId = null, int[]? Memberships = null, bool? SelectionChanged = null, bool Verified = false);

[McpServerToolType]
[SupportedOSPlatform("windows")]
public sealed class VisgroupMembershipTools(TerrainTools terrain)
{
    [McpServerTool(Name = "visgroup_membership_live", Destructive = false, Idempotent = false)]
    [Description("Add exactly one explicitly identified visible WORLD brush to an existing manual VisGroup by exact unique name, or create a fresh root group with create=true. Preserves other memberships and does not hide objects. Requires Hammer++ native scene/manualFilters and an unminimized addressable UI. preview=true reads scene/manual tree/selection only and returns scene revision. Commit requires that revision and preview=false. Uses the ALREADY SELECTED single brush; the status bar must expose exactly brushId and its face count. Does not change selection unless selectBrush=true explicitly requests Go To Brush ID (which can center the camera). Checks the selection again inside Move To Visgroup immediately before OK. Commit verifies actual membership and all other map semantics using two existing TEMP VMF exports, deleted after reading; never saves or replaces the open map, writes user paths, uses clipboard/global input, or reopens the project. Preview creates no export. Entity/group/multiple selection is refused. No guarantee about Hammer Undo grouping. On mode=inspect stop and inspect the map; never retry or Undo automatically.")]
    public LiveVisgroupMembershipResult Membership(int brushId, string name, bool create = false,
        string? revision = null, bool preview = true, bool selectBrush = false) =>
        terrain.VisgroupMembership(brushId, name, create, revision, preview, selectBrush);
}

public sealed partial class TerrainTools
{
    internal LiveVisgroupMembershipResult VisgroupMembership(int brushId, string name, bool create,
        string? revision, bool preview, bool selectBrush)
    {
        static LiveVisgroupMembershipResult Refuse(string message) => new(false, "refused", message);
        try
        {
            VisgroupMembershipPlan.ValidateName(name);
            if (brushId <= 0) return Refuse("Supply one positive world brush ID.");
            if (!preview && string.IsNullOrWhiteSpace(revision)) return Refuse("Commit requires the scene revision returned by preview.");
            Binding observed;
            lock (Gate)
            {
                var context = ReadContext();
                observed = context.Bound;
                if (!selectBrush) VisgroupMembershipPlan.RequireSelection(context.Window.ReadSelection(), brushId, context.Brush.Faces.Length);
                if (preview)
                    return new(true, "preview", "No group, selection or map content changed. Commit uses temporary VMF exports for membership verification." +
                        (selectBrush ? " Explicit selectBrush=true permits selecting this brush at commit." : " The already selected brush ID was confirmed."),
                        context.World.Revision, brushId, name, create, SelectionChanged: false);
            }
            return target.Changes.Run(
                $"Add selected world brush #{brushId} to {(create ? "new" : "existing")} manual VisGroup '{name}' through the editor UI; verify using temporary exports",
                Apply, result => (result.Ok, result.Message), Refuse);

            (Binding Bound, HammerBrushWindow Window, WorldRead World, VmfBrush Brush) ReadContext()
            {
                if (target.SavedVmf is not null || target.Adapter is not { CanUseScene: true, CanFilter: true } adapter)
                    throw new InvalidOperationException("Require an attached Hammer++ native scene/manualFilters adapter; saved-file mode is unsupported.");
                var process = target.Current() ?? throw new InvalidOperationException("No editor is attached.");
                if (!process.HasShellChannel || !IsPlusPlus(process)) throw new InvalidOperationException("Require the verified Hammer++ shell channel.");
                if (HammerViewportCapture.IsMinimized(process)) throw new InvalidOperationException("UI membership assignment does not restore a minimized editor.");
                var bound = Bind().Bound;
                var window = new HammerBrushWindow(process);
                if (window.Document != bound.Window) throw new InvalidOperationException("The active document changed.");
                var world = ReadWorld(bound.Path);
                if (revision is not null && revision != world.Revision) throw new InvalidOperationException("Stale scene revision. Preview again.");
                if (!world.Scene.Brushes.TryGetValue(brushId, out var brush) || brush.Hidden || brush.EntityId is not null)
                    throw new InvalidOperationException("Require one visible world brush; entities, groups and hidden brushes are unsupported.");
                var answer = adapter.ManualFiltersAsync(bound.Window).GetAwaiter().GetResult();
                if ((string?)answer["type"] != "manual_filters" || (string?)answer["tree"] is not { } hex)
                    throw new InvalidOperationException((string?)answer["message"] ?? "Could not inspect manual groups.");
                var tree = ManualVisibility.Parse(hex, world.Revision);
                var groups = tree.Groups.Where(g => g.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (create ? groups.Length != 0 : groups.Length != 1 || groups[0].Name != name)
                    throw new InvalidOperationException(create ? "The requested new group name already exists." : "Require one exact, unambiguous existing manual group name.");
                if (Bind().Bound != bound || !ReferenceEquals(target.Adapter, adapter)) throw new InvalidOperationException("The selected editor or document changed.");
                return (bound, window, world, brush);
            }

            LiveVisgroupMembershipResult Apply()
            {
                lock (Gate)
                {
                    bool sent = false, selectionChanged = false;
                    try
                    {
                        var context = ReadContext();
                        if (context.Bound != observed) return Refuse("Document binding changed before assignment.");
                        var window = context.Window;
                        if (selectBrush && window.ReadSelection()?.Id != brushId)
                        {
                            window.Select(brushId);
                            selectionChanged = true;
                        }
                        VisgroupMembershipPlan.RequireSelection(window.ReadSelection(), brushId, context.Brush.Faces.Length);
                        // SnapshotText exports only to its own unique TEMP path and deletes it in finally.
                        // No user-controlled output path or opened-map replacement exists in this tool.
                        string before = window.SnapshotText();
                        var plan = VisgroupMembershipPlan.Prepare(before, brushId, name, create);
                        if (plan.Faces != context.Brush.Faces.Length || Bind().Bound != observed ||
                            ReadWorld(observed.Path).Revision != revision)
                            return Refuse("The selected document or brush changed while preparing membership verification.");
                        VisgroupMembershipPlan.RequireSelection(window.ReadSelection(), brushId, plan.Faces);
                        if (plan.Unchanged)
                        {
                            var unchanged = plan.Verify(before);
                            return new(true, "unchanged", "Membership already present; no assignment was sent.", revision, brushId,
                                name, create, unchanged.GroupId, unchanged.Memberships, selectionChanged, true);
                        }
                        sent = true;
                        // This helper checks the exact selected ID/face count both before the dialog
                        // and as its final operation immediately before the addressed OK command.
                        var expectedAdapter = target.Adapter;
                        window.AssignTerrainVisgroup(name, create, brushId, plan.Faces, () =>
                        {
                            if (target.Control.Paused || !ReferenceEquals(target.Adapter, expectedAdapter) || Bind().Bound != observed)
                                throw new InvalidOperationException("Paused, changed adapter or selected document before VisGroup confirmation.");
                        });
                        if (Bind().Bound != observed) throw new InvalidOperationException("Document changed after UI assignment.");
                        string after = window.SnapshotText();
                        if (Bind().Bound != observed) throw new InvalidOperationException("Document changed during verification export.");
                        var verified = plan.Verify(after);
                        var final = ReadWorld(observed.Path);
                        string? warning = MapActivity.Record(observed.Path, () => new MapActionEntry("visgroup_membership_live", "verified")
                        {
                            RevisionBefore = context.World.Revision, RevisionAfter = final.Revision,
                            MapVersionBefore = context.World.SavedVersion, MapVersionAfter = final.SavedVersion,
                            Objects = [MapActivity.Brush(brushId)],
                        });
                        return new(true, "live", "Additive membership verified from temporary exports; other map semantics retained. No map saved. " +
                            "Hammer Undo grouping was not asserted." + (warning == null ? "" : " " + warning), final.Revision,
                            brushId, name, create, verified.GroupId, verified.Memberships, selectionChanged, true);
                    }
                    catch (Exception ex) when (Recoverable(ex) || ex is System.ComponentModel.Win32Exception)
                    {
                        if (!sent) return Refuse(ex.Message + (selectionChanged ? " The explicitly requested selection change may remain." : ""));
                        _world = null;
                        return new(false, "inspect", ex.Message + " Assignment may have occurred. Inspect the group and map; do not retry or Undo automatically.",
                            BrushId: brushId, Name: name, Create: create, SelectionChanged: selectionChanged);
                    }
                }
            }
        }
        catch (Exception ex) when (Recoverable(ex) || ex is System.ComponentModel.Win32Exception) { return Refuse(ex.Message); }
    }
}
