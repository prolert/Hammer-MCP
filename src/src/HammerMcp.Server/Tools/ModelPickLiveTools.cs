using System.ComponentModel;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.Versioning;
using HammerMcp.Core.Maps;
using HammerMcp.Shell;
using ModelContextProtocol.Server;

namespace HammerMcp.Server.Tools;

/// <summary>Read-only picking of actual model triangles under the projection of a captured editor frame.</summary>
[McpServerToolType]
[SupportedOSPlatform("windows")]
public sealed class ModelPickLiveTools(HammerTarget target, GameData data, TerrainTools terrain)
{
    private sealed record Binding(int Pid, long Started, nint Document, string Path);

    [McpServerTool(Name = "model_pick_live", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Identify a live Source 1 prop model at normalized screenX/screenY (0..1, origin top-left) using projectionId from an actual editor D3D9/GPU frame. Uses that captured inverse view-projection against current unsaved geometry in the same process, document and map; never guesses FOV/aspect or falls back to saved VMF/model boxes. Loads mounted MDL/VVD/VTX LOD0 meshes with current origin/angles/scale/body and StudioPose's first sequence/frame. Returns front-to-back model IDs, exact triangle hits, ambiguity and optional nearest-brush/displacement occlusion. Occluded candidates stay inspectable but hit is null; coincident model hits are ambiguous. Missing/unsupported assets or triangle budget omissions make results partial, never a globally verified nearest pick. Brush occlusion is geometric and includes tool/transparent faces; editor rendering filters, alpha cutouts, skin/LOD and running animations can differ from the GPU image. Does not select, move or modify objects. Use hit.entityId with the separate selection operation. No full VMF read, hash, export or write; document checks can read saved header metadata.")]
    public object Pick(string projectionId, float screenX = .5f, float screenY = .5f, float maxDistance = 32768,
        bool checkBrushOcclusion = true, bool includeHidden = false, int maxTriangles = 250000,
        int limit = 8, string? configName = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(projectionId) || projectionId.Length > 128)
                throw new ArgumentException("Supply projectionId from a captured editor frame.");
            if (!float.IsFinite(maxDistance) || maxDistance is <= 0 or > 262144 || maxTriangles is < 1 or > 1_000_000 || limit is < 1 or > 32)
                throw new ArgumentException("Use maxDistance (0,262144], maxTriangles 1..1000000 and limit 1..32.");
            if (target.Control.Paused) throw new InvalidOperationException("The agent is paused.");
            var adapter = target.Adapter;
            if (adapter is not { Connected: true, CanUseScene: true })
                throw new InvalidOperationException("Require the attached native live-scene adapter.");
            var binding = Bind();
            var projection = target.Projections.Resolve(projectionId, binding.Pid, binding.Started, binding.Document, binding.Path);
            var direction = projection.Ray(screenX, screenY);
            var world = terrain.ReadWorld(binding.Path);
            var selected = data.Select(configName);
            var assets = selected.Active is { } config ? data.Assets(config) : null;
            var loaded = SceneAssets.Models(world.Scene.Entities.Values.ToArray(), assets, maxTriangles, includeHidden);
            var warnings = loaded.Warnings.ToList();
            MapPicking.Hit? brush = null; bool occlusionChecked = false; int skippedSolids = 0;
            if (checkBrushOcclusion)
            {
                try
                {
                    var picker = terrain.LivePicker(world, includeHidden);
                    brush = picker.Pick(projection.Origin, direction, maxDistance);
                    skippedSolids = picker.SkippedSolids;
                    occlusionChecked = skippedSolids == 0;
                    if (skippedSolids > 0) warnings.Add("Some brush geometry could not be checked for occlusion.");
                }
                catch (InvalidDataException ex) { warnings.Add("Brush occlusion unavailable: " + ex.Message); }
            }
            var result = ModelPicking.Cast(projection, screenX, screenY, loaded.Triangles, brush, occlusionChecked, maxDistance, limit: limit);
            if (terrain.ReadWorld(binding.Path).Revision != world.Revision || Bind() != binding ||
                !ReferenceEquals(adapter, target.Adapter) || target.Control.Paused)
                throw new InvalidOperationException("The live scene, active document or adapter changed. Refresh and pick again.");
            bool complete = warnings.Count == 0;
            var nearest = result.Candidates.FirstOrDefault();
            object? Format(ModelPickHit? hit)
            {
                if (hit == null) return null;
                var entity = world.Scene.Entities[hit.EntityId];
                return new { entityId = hit.EntityId, model = hit.Model, className = entity.ClassName,
                    distance = hit.Distance, position = ModelCollisionGeometry.Xyz(hit.Position), normal = ModelCollisionGeometry.Xyz(hit.Normal),
                    triangleIndex = hit.TriangleIndex, origin = entity.Origin is { } origin ? ModelCollisionGeometry.Xyz(origin) : null };
            }
            return new
            {
                ok = true, source = "captured editor projection against current native model meshes", projectionId,
                sourcePath = world.Path, revision = world.Revision, savedMapVersion = world.SavedVersion,
                status = result.Occluded == true ? "occluded" : result.CoincidentIds.Length > 1 ? "ambiguous" :
                    nearest == null ? complete ? "miss" : "unknown" : complete ? "picked" : "partial",
                complete, nearestVerified = complete && occlusionChecked && result.Hit != null, selectionChanged = false,
                ray = new { screenX, screenY, origin = ModelCollisionGeometry.Xyz(projection.Origin), direction = ModelCollisionGeometry.Xyz(direction) },
                hit = Format(result.Hit), candidates = result.Candidates.Select(Format).ToArray(), result.CoincidentIds,
                occlusion = new { requested = checkBrushOcclusion, checkedGeometry = occlusionChecked, occluded = result.Occluded,
                    skippedSolids, brush = brush == null ? null : new { brush.SolidId, brush.SideId, brush.EntityId, brush.Material,
                        brush.Distance, brush.Displacement, position = ModelCollisionGeometry.Xyz(brush.Position) } },
                loadedTriangles = loaded.Triangles.Count, warnings,
                limitation = "Current live geometry is tested against the captured camera projection; the GPU frame's original geometry/time is not replayed. Meshes are LOD0 first sequence/frame; alpha, skin, animation and editor filters are not reproduced."
            };
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or
            ArgumentException or FormatException or OverflowException or NotSupportedException or TimeoutException or System.ComponentModel.Win32Exception)
        { return new { ok = false, source = "native live scene", error = ex.Message }; }
    }

    private Binding Bind()
    {
        var editor = target.Current() ?? throw new InvalidOperationException("No Hammer is attached.");
        string path = editor.OpenMapPath ?? throw new InvalidOperationException("Open a Source 1 VMF in Hammer++.");
        if (!Path.IsPathFullyQualified(path) || !Path.GetExtension(path).Equals(".vmf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The active document must have an absolute Source 1 VMF path.");
        nint document = new HammerBrushWindow(editor).Document;
        if (document == 0) throw new InvalidOperationException("No active Hammer document.");
        using var process = Process.GetProcessById(editor.ProcessId);
        return new(editor.ProcessId, process.StartTime.ToUniversalTime().Ticks, document, Path.GetFullPath(path));
    }
}
