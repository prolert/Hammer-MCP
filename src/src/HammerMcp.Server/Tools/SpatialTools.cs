using System.ComponentModel;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.Versioning;
using System.Text.Json;
using HammerMcp.Core.Maps;
using ModelContextProtocol.Server;

namespace HammerMcp.Server.Tools;

/// <summary>Read-only geometric queries against explicitly versioned live or saved scenes.</summary>
[McpServerToolType]
[SupportedOSPlatform("windows")]
public sealed partial class SpatialTools(HammerTarget target, TerrainTools? terrain = null) : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly SavedMapPickingCache _saved = new();
    private readonly SpatialSnapshotCache _savedSpatial = new();
    private sealed record Observation(SpatialSnapshotCache.Entry Snapshot, string Source, string Path, int? SavedVersion,
        SavedMapPickingCache.Entry? Saved, bool SnapshotOnly);
    private Observation? _last;

    [McpServerTool(Name = "spatial_query", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Query a cached scene BVH. mode=aabb or free requires min/max; radius requires center/radius; neighbors or intersections requires referenceKind=brush|entity and referenceId. precision=bounds tests actual geometry AABBs; exact tests brush volumes, open displacement triangles, brush-entity unions and point-entity origins. Touching counts as intersection, tolerance 0.0001 HU. free reports empty only for represented geometry, never engine collision clearance. Props are origin points; model meshes, physics, moving entities and material visibility are not simulated. liveScene=true reads unsaved Hammer++ geometry; false reads the selected saved VMF, including --vmf. Default synchronizes source once and reuses BVH if its revision is unchanged. revision optionally requires an exact spatial revision. reuseRevision=true requires revision from spatial_query/raycast or spatialRevision from scene_live: queries that retained historical snapshot WITHOUT editor/file checks; response explicitly says snapshotOnly and freshness=not-checked. No implicit stale fallback. Query coordinates use world Hammer units.")]
    public object Query(string mode = "aabb", float[]? min = null, float[]? max = null, float[]? center = null, float radius = 512,
        string precision = "bounds", string referenceKind = "brush", int? referenceId = null, bool liveScene = true,
        bool includeHidden = false, bool includeBrushes = true, bool includeEntities = true, string? className = null,
        int offset = 0, int limit = 100, string? revision = null, bool reuseRevision = false)
    {
        lock (_gate)
        {
            try
            {
                ValidatePage(offset, limit);
                bool exact = precision switch { "bounds" => false, "exact" => true, _ => throw new ArgumentException("precision must be bounds or exact.") };
                var kind = Kind(referenceKind);
                if (mode is not ("aabb" or "free" or "radius" or "neighbors" or "intersections")) throw new ArgumentException("Unknown spatial query mode.");
                // Validate request geometry before synchronizing the editor.
                Vector3 lo = default, hi = default, point = default;
                if (mode is "aabb" or "free")
                {
                    lo = V(min); hi = V(max);
                    if (lo.X > hi.X || lo.Y > hi.Y || lo.Z > hi.Z) throw new ArgumentException("AABB min must be <= max.");
                }
                if (mode == "radius") point = V(center);
                if (mode is "radius" or "neighbors")
                    if (!float.IsFinite(radius) || radius < 0 || radius > 262144) throw new ArgumentException("radius must be 0..262144.");
                if (mode is "neighbors" or "intersections" && referenceId is not > 0) throw new ArgumentException("Supply a positive referenceId.");
                var observed = Read(liveScene, includeHidden, revision, reuseRevision);
                var index = observed.Snapshot.Index;
                var result = mode switch
                {
                    "aabb" or "free" => index.QueryBox(lo, hi, exact),
                    "radius" => index.QueryRadius(point, radius, exact),
                    "neighbors" => index.Neighbors(kind, referenceId!.Value, radius, exact),
                    _ => index.Intersections(kind, referenceId!.Value, exact),
                };
                var matches = result.Matches.Where(m => (includeBrushes && m.Object.Kind == SpatialKind.Brush || includeEntities && m.Object.Kind == SpatialKind.Entity) &&
                    (className == null || m.Object.ClassName.Equals(className, StringComparison.OrdinalIgnoreCase))).ToArray();
                EnsureCurrent(observed);
                return new
                {
                    ok = true,
                    mode,
                    precision,
                    source = observed.Source,
                    path = observed.Path,
                    savedMapVersion = observed.SavedVersion,
                    revision = observed.Snapshot.Revision,
                    sourceRevision = observed.Snapshot.SourceRevision,
                    snapshotOnly = observed.SnapshotOnly,
                    freshness = Freshness(observed),
                    includeHidden,
                    representedSpaceEmpty = mode == "free" ? (bool?)(matches.Length == 0) : null,
                    complete = index.SkippedSolids == 0 && index.UnlocatedEntities == 0,
                    index = new { objects = index.Objects.Count, triangles = index.TriangleCount, index.SkippedSolids, index.UnlocatedEntities, result.CandidateTests },
                    matched = matches.Length,
                    nextOffset = offset + limit < matches.Length ? (int?)(offset + limit) : null,
                    matches = matches.Skip(offset).Take(limit).Select(m => new { item = Object(m.Object), distance = m.Distance }).ToArray(),
                    limitations = Limitations,
                };
            }
            catch (Exception e) when (Expected(e)) { return new { ok = false, error = e.Message }; }
        }
    }

    [McpServerTool(Name = "spatial_raycast", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Cast 1..256 world-space rays through a cached triangle BVH in one synchronized scene observation. origins is [[x,y,z],...]; supply either directions or targets with equal length (one origin may be shared). Targets use segment length as cutoff, useful for geometric cover/occlusion tests. Returns nearest double-sided surface hits, up to 32 layers per ray, one per side, plus blocked/clear counts. Rays hit actual brush/displacement triangles and retain IDs, materials, normals and barycentrics. Brush entities are represented by their owned brushes; includePointEntities=true also hits mathematical entity origins (not model bounds). No texture transparency, PVS, model occlusion or engine collision simulation. liveScene=false supports saved VMF and --vmf. Default synchronizes once for the whole batch. reuseRevision=true requires an exact spatial revision and explicitly queries a retained historical snapshot with no editor/file synchronization; freshness=not-checked.")]
    public object Raycast(float[][] origins, float[][]? directions = null, float[][]? targets = null, float maxDistance = 32768,
        int layers = 8, bool includePointEntities = false, bool liveScene = true, bool includeHidden = false,
        string? revision = null, bool reuseRevision = false)
    {
        lock (_gate)
        {
            try
            {
                if (origins is not { Length: >= 1 and <= 256 } || (directions == null) == (targets == null))
                    throw new ArgumentException("Supply 1..256 origins and either directions or targets.");
                var endpoints = directions ?? targets!;
                if (endpoints.Length is < 1 or > 256 || origins.Length != 1 && origins.Length != endpoints.Length)
                    throw new ArgumentException("Supply one shared origin or one origin per direction/target, at most 256 rays.");
                if (!float.IsFinite(maxDistance) || maxDistance <= 0 || maxDistance > 262144 || layers is < 1 or > 32)
                    throw new ArgumentException("Use maxDistance >0..262144 and layers 1..32.");
                var rays = endpoints.Select((p, i) =>
                {
                    var origin = V(origins[origins.Length == 1 ? 0 : i]); var direction = V(p);
                    if (targets != null) direction -= origin;
                    float length = direction.Length();
                    if (!float.IsFinite(length) || length < 1e-5f) throw new ArgumentException("Ray directions and target segments must have nonzero finite length.");
                    return (Origin: origin, Direction: direction, Distance: targets != null ? MathF.Min(maxDistance, length) : maxDistance);
                }).ToArray();
                var observed = Read(liveScene, includeHidden, revision, reuseRevision); var index = observed.Snapshot.Index;
                var results = rays.Select(ray => index.Raycast(ray.Origin, ray.Direction, ray.Distance, layers, includePointEntities)).ToArray();
                EnsureCurrent(observed);
                int blocked = results.Count(r => r.Hits.Count > 0);
                return new
                {
                    ok = true,
                    source = observed.Source,
                    path = observed.Path,
                    savedMapVersion = observed.SavedVersion,
                    revision = observed.Snapshot.Revision,
                    sourceRevision = observed.Snapshot.SourceRevision,
                    snapshotOnly = observed.SnapshotOnly,
                    freshness = Freshness(observed),
                    rays = results.Length,
                    blocked,
                    clear = results.Length - blocked,
                    complete = index.SkippedSolids == 0,
                    candidateTests = results.Sum(r => r.CandidateTests),
                    samples = results.Select((r, i) => new
                    {
                        index = i,
                        origin = XYZ(rays[i].Origin),
                        direction = XYZ(Vector3.Normalize(rays[i].Direction)),
                        maxDistance = rays[i].Distance,
                        blocked = r.Hits.Count > 0,
                        hits = r.Hits.Select(h => new
                        {
                            item = Object(h.Object),
                            h.Distance,
                            position = XYZ(h.Position),
                            normal = XYZ(h.Normal),
                            sideId = h.Surface?.SideId,
                            material = h.Surface?.Material,
                            displacement = h.Surface?.Displacement,
                            triangleIndex = h.Surface?.TriangleIndex,
                            barycentric = h.Surface is { } s ? XYZ(s.Barycentric) : null,
                        }).ToArray(),
                    }).ToArray(),
                    limitations = Limitations,
                };
            }
            catch (Exception e) when (Expected(e)) { return new { ok = false, error = e.Message }; }
        }
    }

    private Observation Read(bool live, bool hidden, string? revision, bool reuse)
    {
        if (reuse)
        {
            if (string.IsNullOrWhiteSpace(revision)) throw new ArgumentException("reuseRevision=true requires a spatial revision.");
            if (live)
            {
                if (terrain == null) throw new InvalidOperationException("Live scene adapter is unavailable.");
                var retained = terrain.ReuseSpatial(revision, hidden);
                return new(retained.Snapshot, "native scene", retained.Frame.Path, retained.Frame.SavedVersion, null, true);
            }
            var before = _last ?? throw new InvalidOperationException("Synchronize spatial_query or spatial_raycast first.");
            if (before.Source != "saved VMF") throw new InvalidOperationException("This spatial revision belongs to a different source mode.");
            var snapshot = _savedSpatial.Reuse(revision, hidden);
            if (before.Snapshot.Revision != snapshot.Revision) throw new InvalidOperationException("This spatial revision is not the latest observation of these tools.");
            return before with { SnapshotOnly = true };
        }
        try
        {
            Observation current;
            if (live)
            {
                if (terrain == null || target.SavedVmf != null) throw new InvalidOperationException("Use liveScene=false for --vmf; live requires an attached native Hammer++ scene adapter.");
                var world = terrain.ReadWorld(); var snapshot = terrain.LiveSpatial(world, hidden);
                current = new(snapshot, "native scene", world.Path, world.SavedVersion, null, false);
            }
            else
            {
                var (path, binding) = Source(); var saved = _saved.Get(path, binding, hidden);
                var source = FormattableString.Invariant($"{saved.Length}:{saved.LastWriteTimeUtc.Ticks}:{saved.CreationTimeUtc.Ticks}:{saved.MapVersion}");
                var snapshot = _savedSpatial.Get(binding, source, hidden, () =>
                {
                    var entities = SavedMapReadCache.Shared.GetEntities(path);
                    _saved.EnsureCurrent(saved);
                    return SpatialIndex.FromPicker(saved.Picker, entities, hidden);
                });
                current = new(snapshot, "saved VMF", path, saved.MapVersion, saved, false);
            }
            if (revision != null && revision != current.Snapshot.Revision) throw new InvalidOperationException("Spatial revision changed; omit revision to synchronize the current source.");
            _last = current; return current;
        }
        catch
        {
            _last = null;
            if (live) terrain?.InvalidateSpatial(); else _savedSpatial.Invalidate();
            throw;
        }
    }

    private void EnsureCurrent(Observation observed)
    {
        if (observed.SnapshotOnly || observed.Saved == null) return;
        try
        {
            _saved.EnsureCurrent(observed.Saved);
            if (Source() != (observed.Path, observed.Saved.Binding)) throw new InvalidOperationException("The selected saved map changed during the spatial query.");
        }
        catch { _savedSpatial.Invalidate(); _last = null; throw; }
    }
    private (string Path, string Binding) Source()
    {
        if (target.SavedVmf is { } file) { var full = Path.GetFullPath(file); return (full, "file:" + full); }
        var editor = target.Current() ?? throw new InvalidOperationException("Attach an editor with a saved VMF or use --vmf.");
        if (editor.OpenMapPath is not { } path || !Path.IsPathFullyQualified(path) || !path.EndsWith(".vmf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Spatial saved-map queries require a saved Source 1 VMF.");
        using var process = Process.GetProcessById(editor.ProcessId);
        return (Path.GetFullPath(path), FormattableString.Invariant($"{editor.ProcessId}:{process.StartTime.ToUniversalTime().Ticks}:{path}"));
    }
    private static SpatialKind Kind(string name) => name switch { "brush" => SpatialKind.Brush, "entity" => SpatialKind.Entity, _ => throw new ArgumentException("referenceKind must be brush or entity.") };
    private static Vector3 V(float[]? value) => value is { Length: 3 } && value.All(float.IsFinite) ? new(value) : throw new ArgumentException("Coordinates require three finite numbers.");
    private static float[] XYZ(Vector3 v) => [v.X, v.Y, v.Z];
    private static object Object(SpatialObject o) => new { kind = o.Kind.ToString().ToLowerInvariant(), o.Id, o.EntityId, o.ClassName, min = XYZ(o.Min), max = XYZ(o.Max), origin = o.Origin is { } p ? XYZ(p) : null, geometry = o.Geometry };
    private static string Freshness(Observation o) => o.SnapshotOnly ? "not-checked" : o.Saved != null ? "file-metadata-checked" : "native-observation";
    private static readonly string[] Limitations = ["Exact geometry is not engine collision or rendered visibility.", "Displacements are open sheets; support hulls are excluded.", "Point entities, including props, are represented only by their origin; model bounds/meshes and physics are absent.", "Brush entities also appear as their individual brushes; filter includeEntities/includeBrushes as needed.", "Snapshot-only reuse deliberately does not observe later edits. Saved freshness uses file metadata."];
    private static void ValidatePage(int offset, int limit) { if (offset < 0 || limit is < 1 or > 500) throw new ArgumentException("Use offset >=0 and limit 1..500."); }
    private static bool Expected(Exception e) => e is ArgumentException or IOException or InvalidOperationException or UnauthorizedAccessException or
        NotSupportedException or FormatException or OverflowException or TimeoutException or JsonException or System.ComponentModel.Win32Exception;
}
