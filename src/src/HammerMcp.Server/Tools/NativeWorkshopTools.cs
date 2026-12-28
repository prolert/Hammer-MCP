using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using HammerMcp.Core.Maps;
using ModelContextProtocol.Server;

namespace HammerMcp.Server.Tools;

public sealed record WorkshopResult(bool Ok, string Mode, string Message, string? Revision = null,
    int[]? EditedBrushes = null, int[]? RemovedBrushes = null, int[]? EditedEntities = null,
    int NewBrushCount = 0, int[]? CreatedBrushIds = null, int UndoSteps = 0, bool? Minimized = null,
    double? UiMs = null, int? PayloadBytes = null, string? Warning = null,
    int[]? CreatedEntityIds = null, int NewEntityCount = 0);

[McpServerToolType]
[SupportedOSPlatform("windows")]
public sealed class NativeWorkshopTools(TerrainTools terrain)
{
    [McpServerTool(Name = "workshop_inspect", ReadOnly = true, Destructive = false)]
    [Description("Inspect an ordinary visible world brush in unsaved Hammer++. Returns mesh with side IDs, vertex and edge indices, and revision for workshop_apply. Refresh indices after Undo/Redo, deletion or creation.")]
    public object Inspect(int brushId)
    {
        try
        {
            var view = terrain.ReadWorld();
            return new { ok = true, view.Revision, mesh = WorkshopPlan.Inspect(view.Scene.Brushes, brushId), view.Minimized };
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or InvalidDataException)
        { return new { ok = false, error = ex.Message }; }
    }

    [McpServerTool(Name = "workshop_apply", Destructive = true, Idempotent = false)]
    [Description("One native Hammer++ Undo group. Require hammer_status.adapter.nativeWorkshop and a scene_live/workshop_inspect revision. Preview first. action=batch supports absolute vertices, edge deltas, or brushIds plus translate [x,y,z]. action=snap/align uses selections; split one or merge convex world brushes using brushIds. Split/merge replace solids and lose editor metadata: clear selection, refresh side IDs after Undo/Redo. Any action can add primitivesJson (procedural_geometry array) and entities [{id,set,origin,addOutputs}]. With nativeEntityEdit you may also deleteKeys or replaceOutputs (full list, [] clears, omit addOutputs). Printable ASCII. No displacement solids, no disk write. preview=false commits. On mode=inspect stop and check the map, never repeat blindly.")]
    public WorkshopResult Apply(string revision, WorkshopRequest edit, bool preview = true) =>
        terrain.ApplyWorkshop(revision, edit, preview);
}

public sealed partial class TerrainTools
{
    internal bool NativePointInsertAvailable => target.Adapter?.CanInsertPoints == true;

    internal WorkshopResult ApplyPrefab(string revision, IReadOnlyList<VmfBrush> solids,
        IReadOnlyList<VmfEntity> points, bool preview) =>
        RunWorkshop(revision, preview, "prefab_complex_live", _ => WorkshopPlan.Insert(solids, points));

    internal bool NativeMaterialsAvailable => target.Adapter?.CanEditMaterials == true;

    internal WorkshopResult ApplyWorkshop(string revision, WorkshopRequest edit, bool preview) =>
        RunWorkshop(revision, preview, edit?.Action switch
        {
            "batch" when edit.Translate != null => "workshop_translate",
            "batch" when edit.PrimitivesJson != null => "workshop_create",
            "batch" when edit.Entities != null => "workshop_entities",
            "batch" => "workshop_deform",
            "snap" or "align" or "split" or "merge" => "workshop_" + edit.Action,
            _ => "workshop_apply"
        }, scene =>
            WorkshopPlan.Build(scene.Brushes, scene.Entities, edit ?? throw new ArgumentNullException(nameof(edit))));

    internal WorkshopResult ApplySolids(string revision, IReadOnlyList<VmfBrush> solids, bool preview, string operation) =>
        RunWorkshop(revision, preview, operation, _ => WorkshopPlan.Insert(solids));

    internal WorkshopResult ApplyMaterials(string revision, IReadOnlyList<VmfBrushFace> faces, bool preview) =>
        RunWorkshop(revision, preview, "material_live", scene =>
            NativeMaterialsAvailable ? WorkshopPlan.PaintMaterials(scene.Brushes, faces) :
            throw new InvalidOperationException("Require hammer_status.adapter.nativeMaterials."));

    private WorkshopResult RunWorkshop(string revision, bool preview, string operation, Func<LiveScene, WorkshopPlan> prepare)
    {
        static WorkshopResult Refuse(string reason) => new(false, "refused", reason);
        long start = Stopwatch.GetTimestamp();
        try
        {
            WorkshopPlan plan;
            WorldRead before;
            Binding bound;
            lock (Gate)
            {
                bound = Bind().Bound;
                if (target.Adapter is not { CanEditScene: true } || string.IsNullOrEmpty(revision))
                    return Refuse("Require nativeWorkshop and a current scene_live revision.");
                before = !preview && _world?.Bound == bound ? _world.Value.Read : ReadWorld(bound.Path);
                if (before.Revision != revision || _world?.Bound != bound) return Refuse("Stale scene. Read scene_live.");
                plan = prepare(before.Scene);
                if (plan.NewEntityCount != 0 && !NativePointInsertAvailable)
                    return Refuse("Require hammer_status.adapter.nativePointInsert.");
                if (plan.NeedsEntityEdit && !target.Adapter.CanEditEntityData)
                    return Refuse("Require hammer_status.adapter.nativeEntityEdit.");
            }
            var summary = new WorkshopResult(true, "preview", "Planned, no changes.", revision,
                plan.Updated.Select(b => b.Id).ToArray(), plan.Removed.ToArray(), plan.Entities.Select(e => e.Id).ToArray(),
                plan.Created.Count, NewEntityCount: plan.NewEntityCount, Warning: plan.Created.Count + plan.NewEntityCount == 0 ? null :
                    "Hammer assigns new IDs. Re-read after Undo/Redo." +
                    (plan.Removed.Count > 0 ? " Split/merge lose group, visibility and side metadata." : ""));
            if (preview) return summary;
            return target.Changes.Run(
                $"Apply {plan.Count} workshop change(s) to {Path.GetFileName(bound.Path)} in one native Undo",
                () =>
                {
                    lock (Gate)
                    {
                        bool sent = false;
                        try
                        {
                            if (Bind().Bound != bound || target.Adapter is not { CanEditScene: true } adapter ||
                                (plan.NeedsEntityEdit && !adapter.CanEditEntityData) ||
                                (plan.NewEntityCount > 0 && !adapter.CanInsertPoints) ||
                                (plan.MaterialChanges.Count > 0 && !adapter.CanEditMaterials) ||
                                _world?.Bound != bound || _world.Value.Read.Revision != revision)
                                return Refuse("Active document or snapshot changed. Read scene_live.");
                            sent = true;
                            var reply = adapter.EditSceneAsync(bound.Window, before.Grids.Revision, before.Scene.Revision,
                                plan.Packet).GetAwaiter().GetResult();
                            if ((string?)reply["type"] == "refused") return Refuse((string?)reply["message"] ?? "Refused.");
                            if ((string?)reply["type"] != "terrain")
                                throw new InvalidDataException((string?)reply["message"] ?? "No verified result.");
                            var after = DecodeWorld(bound, before, before.Grids, reply, start);
                            var ids = plan.Verify(before.Scene, after.Scene);
                            var journalError = MapActivity.Record(before.Path, () => MapActivity.Scene(operation, before, after, plan, ids));
                            return summary with
                            {
                                Warning = journalError == null ? summary.Warning : (summary.Warning + " " + journalError).Trim(),
                                Mode = "native",
                                Message = "Applied and verified. Use one Undo to revert.",
                                Revision = after.Revision,
                                CreatedBrushIds = ids,
                                CreatedEntityIds = plan.CreatedEntityIds,
                                UndoSteps = 1,
                                Minimized = after.Minimized,
                                UiMs = after.UiMs,
                                PayloadBytes = after.PayloadBytes
                            };
                        }
                        catch (Exception ex) when (Recoverable(ex))
                        {
                            if (!sent) return Refuse(ex.Message);
                            _world = null;
                            MapActivity.Record(before.Path, () => new(operation, "inspect") { RevisionBefore = before.Revision, MapVersionBefore = before.SavedVersion });
                            return new WorkshopResult(false, "inspect", ex.Message + " Inspect the document before editing again.");
                        }
                    }
                }, result => (result.Ok, result.Message), Refuse);
        }
        catch (Exception e) when (Recoverable(e)) { return Refuse(e.Message); }
        finally { lock (Gate) _metrics.Record("Workshop", start); }
    }
}
