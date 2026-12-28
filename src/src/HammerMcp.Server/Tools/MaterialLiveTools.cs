using System.ComponentModel;
using System.Runtime.Versioning;
using HammerMcp.Core.Maps;
using ModelContextProtocol.Server;

namespace HammerMcp.Server.Tools;

/// <summary>Direct native UV/material updates on existing visible ordinary world faces.</summary>
[McpServerToolType]
[SupportedOSPlatform("windows")]
public sealed class MaterialLiveTools(TerrainTools terrain)
{
    [McpServerTool(Name = "material_live", ReadOnly = false, Destructive = false, Idempotent = false)]
    [Description("Read or directly edit materials/UV on existing ordinary visible world faces in the current UNSAVED Hammer++ scene. action=inspect returns revision and paginated faces (offset>=0, limit1..256), optionally selected sideIds. action=replace requires 1..256 sideIds, materialId (Source material name or materials/... .vmt browser ID) and exact revision. action=align requires sideIds and revision, plus referenceSideId or UV adjustments: rotateDegrees RELATIVE to observed axes, absolute scaleU/scaleV (nonzero; negative flips allowed), shiftU/shiftV in texture pixels. Live frames do not contain Hammer rotation metadata. Reference alignment transports observed U/V onto each target plane and preserves phase on the plane intersection; rotateToFace=false copies world projection. copyMaterial optionally uses the reference material. Preview=true by default. preview=false requires native materials capability, checks revision and updates only changed material/U/V fields in one native Undo group. No geometry, IDs, files, VMF copy or save. Brush entities, hidden objects and every brush containing any displacement face are refused. Native text uses bounded printable ASCII. On mode=inspect/error stop and inspect the scene before retrying.")]
    public object MaterialLive(string action = "inspect", int[]? sideIds = null, string? revision = null,
        string? materialId = null, int? referenceSideId = null, float? rotateDegrees = null,
        float? scaleU = null, float? scaleV = null, float? shiftU = null, float? shiftV = null,
        bool copyMaterial = false, bool rotateToFace = true, bool preview = true, int offset = 0, int limit = 256)
    {
        try
        {
            if (action is not ("inspect" or "replace" or "align")) throw new ArgumentException("action must be inspect, replace or align.");
            bool alignment = referenceSideId is not null || rotateDegrees is not null || scaleU is not null || scaleV is not null || shiftU is not null || shiftV is not null || copyMaterial;
            if (action == "inspect" && (materialId is not null || alignment)) throw new ArgumentException("Use action=replace or align for edits.");
            if (action == "replace" && (materialId is null || alignment)) throw new ArgumentException("replace requires materialId and does not accept alignment fields.");
            if (action == "align" && materialId is not null) throw new ArgumentException("Use replace for materialId, or copyMaterial with referenceSideId.");
            if (action != "inspect" && (string.IsNullOrWhiteSpace(revision) || sideIds is null)) throw new ArgumentException("Editing requires revision and explicit sideIds from the live scene.");
            var world = terrain.ReadWorld();
            if (revision is not null && revision != world.Revision) throw new InvalidOperationException("Stale live scene revision. Inspect material_live again.");
            if (action == "inspect")
            {
                var faces = MaterialLivePlan.Inspect(world.Scene.Brushes, sideIds, offset, limit);
                int total = sideIds?.Length ?? world.Scene.Brushes.Values.Where(MaterialLivePlan.Eligible).Sum(b => b.Faces.Length);
                return new { ok = true, mode = "inspect", source = "live scene", world.Path, world.Revision, world.Minimized,
                    total, offset, limit, nextOffset = offset + limit < total ? (int?)(offset + limit) : null, faces,
                    note = "Only visible ordinary world brushes without displacements are eligible. Rotation is represented by observed U/V axes." };
            }
            var plan = action == "replace" ? MaterialLivePlan.Replace(world.Scene.Brushes, sideIds!, materialId!) :
                MaterialLivePlan.Align(world.Scene.Brushes, sideIds!, referenceSideId, rotateDegrees, scaleU, scaleV, shiftU, shiftV, copyMaterial, rotateToFace);
            if (plan.Changes.Count == 0)
                return new { ok = true, mode = preview ? "preview" : "unchanged", source = "live scene", world.Revision,
                    changedFaces = 0, before = plan.Before, faces = plan.After, undoSteps = 0 };
            if (!preview && !terrain.NativeMaterialsAvailable)
                throw new InvalidOperationException("The selected Hammer++ adapter does not provide native material edits. Inspect hammer_status.adapter before committing.");
            var result = terrain.ApplyMaterials(world.Revision, plan.Changes, preview);
            return new { ok = result.Ok, mode = result.Ok ? result.Mode : result.Mode == "inspect" ? "inspect" : "error",
                result.Message, source = "live scene", revision = result.Revision ?? world.Revision,
                changedFaces = plan.Changes.Count, sideIds = plan.Changes.Select(f => f.Id).ToArray(),
                before = plan.Before, plannedFaces = plan.After, native = result };
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or InvalidDataException or
            FormatException or OverflowException or NotSupportedException or TimeoutException or UnauthorizedAccessException or
            System.Text.Json.JsonException or System.ComponentModel.Win32Exception)
        { return new { ok = false, mode = "error", error = ex.Message }; }
    }
}
