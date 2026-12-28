using System.ComponentModel;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.Versioning;
using System.Text.Json;
using HammerMcp.Core.Maps;
using ModelContextProtocol.Server;

namespace HammerMcp.Server.Tools;

internal sealed record WorldRead(string Path, int? SavedVersion, NativeTerrain Grids, LiveScene Scene,
    bool Delta, int ChangedRecords, int PayloadBytes, double UiMs, double ElapsedMs, bool Minimized)
{
    internal string Revision => Scene.Revision + "/" + Grids.Revision;
}

public sealed partial class TerrainTools
{
    private (Binding Bound, WorldRead Read)? _world;
    private (LiveScene Scene, NativeTerrain Grids, bool Hidden, MapPicking Picker)? _livePicking;

    internal WorldRead ReadWorld(string? path = null)
    {
        lock (Gate)
        {
            long start = Stopwatch.GetTimestamp();
            try
            {
                var (bound, editor) = Bind();
                if (editor == null || path != null && !string.Equals(path, bound.Path, StringComparison.OrdinalIgnoreCase) ||
                    target.Adapter is not { CanUseScene: true } adapter || adapter.Hello?.Pid != bound.Pid)
                    throw new InvalidOperationException("Check the attached Hammer++ tab, Auto mode and hammer_status.adapter.liveScene.");
                var before = _world?.Bound == bound ? _world.Value.Read : null;
                var prevGrid = _preview?.Bound == bound ? _preview.Value.Frame : before?.Grids;
                var reply = adapter.SceneAsync(bound.Window, prevGrid?.Revision, before?.Scene.Revision).GetAwaiter().GetResult();
                return DecodeWorld(bound, before, prevGrid, reply, start);
            }
            catch (Exception ex) when (ex is TimeoutException or JsonException or OperationCanceledException or FormatException)
            { throw new InvalidOperationException("Could not read the active Hammer++ scene.", ex); }
            finally { _metrics.Record("Live scene", start); }
        }
    }

    private WorldRead DecodeWorld(Binding bound, WorldRead? before, NativeTerrain? prevGrid,
        System.Text.Json.Nodes.JsonObject reply, long start)
    {
        var grids = DecodeFrame(reply, prevGrid, start, false);
        var data = (string?)reply["sceneData"] ?? throw new InvalidDataException("Missing native scene data.");
        int changed = (int?)reply["sceneChanged"] ?? -1;
        bool delta = (bool?)reply["sceneDelta"] == true;
        var scene = LiveScene.Decode(before?.Scene, (string?)reply["sceneRevision"] ?? "", delta,
            (int?)reply["brushCount"] ?? -1, (int?)reply["entityCount"] ?? -1, changed,
            (string?)reply["sceneRemoved"] ?? "", data);
        if (Bind().Bound != bound || target.Adapter?.CanUseScene != true) throw new InvalidOperationException("The selected editor or tab changed.");
        var current = new WorldRead(bound.Path, bound.Version, grids, scene, delta && _lastRead!.Delta,
            changed, data.Length + _lastRead!.Bytes, _lastRead.UiMs, Elapsed(start), _lastRead.Minimized);
        // Never overwrite a terrain draft when rendering, picking or monitoring.
        _world = (bound, current);
        _preview = (bound, grids);
        return current;
    }

    internal VmfBrushFace[] ReadBrushFaces(int brushId)
    {
        lock (Gate)
        {
            long start = Stopwatch.GetTimestamp();
            try
            {
                var (bound, editor) = Bind();
                if (editor == null || target.Adapter is not { CanUseScene: true } adapter || adapter.Hello?.Pid != bound.Pid)
                    throw new InvalidOperationException("Native live brush access requires the attached Hammer++ scene adapter.");
                if (brushId <= 0) throw new InvalidOperationException("Use a positive brush ID.");
                var reply = adapter.SceneAsync(bound.Window, null, null, brushId).GetAwaiter().GetResult();
                if ((string?)reply["type"] != "brush_faces" || reply["sceneData"] == null)
                    throw new InvalidOperationException((string?)reply["message"] ?? "Unexpected live brush response.");
                var scene = LiveScene.Decode(null, "single", false, 1, 0, 1, "", (string)reply["sceneData"]!);
                if (Bind().Bound != bound || !adapter.CanUseScene) throw new InvalidOperationException("The selected editor or tab changed.");
                if (!scene.Brushes.TryGetValue(brushId, out var brush) || brush.Hidden)
                    throw new InvalidOperationException("Brush ID is absent, hidden or ambiguous.");
                return brush.Faces;
            }
            catch (Exception ex) when (ex is TimeoutException or JsonException or OperationCanceledException or FormatException)
            { throw new InvalidOperationException("Could not read the active Hammer++ brush.", ex); }
            finally { _metrics.Record("Live brush faces", start); }
        }
    }

    internal MapPicking LivePicker(WorldRead frame, bool includeHidden)
    {
        lock (Gate)
        {
            if (_livePicking is { } p && ReferenceEquals(p.Scene, frame.Scene) && ReferenceEquals(p.Grids.Faces, frame.Grids.Faces) && p.Hidden == includeHidden)
                return p.Picker;
            var picker = MapPicking.FromLive(frame.Scene, frame.Grids, includeHidden);
            _livePicking = (frame.Scene, frame.Grids, includeHidden, picker);
            return picker;
        }
    }
}

[McpServerToolType]
[SupportedOSPlatform("windows")]
public sealed class LiveSceneTools(TerrainTools terrain)
{
    private WorldRead? _observed;
    private readonly object _watchGate = new();

    [McpServerTool(Name = "scene_live", ReadOnly = true, Destructive = false)]
    [Description("Inspect current unsaved Hammer++ brush, entity and displacement data without VMF export or restoring a minimized window. Requires hammer_status.adapter.liveScene. Returns a revision for scene_watch. Filter with brushIds, entityIds, className or material. Supply center=[x,y,z] and radius to search around a pick through a cached BVH of live brush bounds (displacement sheets) and entity origins. Optional keys selects entity properties, e.g. model, angles, body. Use entity_io for outputs. Does not change a terrain draft. Use scene_render(liveScene=true) to see current geometry.")]
    public object Inspect(int[]? brushIds = null, int[]? entityIds = null, string? className = null, string? material = null,
        string[]? keys = null, bool includeHidden = false, int offset = 0, int limit = 30, float[]? center = null, float radius = 512)
    {
        try
        {
            if (limit is < 1 or > 250 || offset < 0 || brushIds is { Length: > 8192 } ||
                entityIds is { Length: > 8192 } || keys is { Length: > 64 } || keys?.Any(string.IsNullOrWhiteSpace) == true)
                throw new ArgumentException("Use offset >= 0, limit 1..250, up to 8192 IDs per type and at most 64 property names.");
            if (center != null && (center.Length != 3 || !center.All(float.IsFinite) || !float.IsFinite(radius) || radius is < 0 or > 262144))
                throw new ArgumentException("Use a finite center [x,y,z] and radius 0..262144.");
            var point = center == null ? Vector3.Zero : new Vector3(center);
            var b = brushIds?.ToHashSet();
            var e = entityIds?.ToHashSet();
            var k = keys?.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var view = terrain.ReadWorld();
            var map = view.Scene;
            var spatial = center == null ? null : terrain.LiveSpatial(view, includeHidden);
            var nearby = spatial?.Index.QueryRadius(point, radius);
            var nearbyBrushes = nearby?.Matches.Where(m => m.Object.Kind == SpatialKind.Brush).Select(m => m.Object.Id).ToHashSet();
            var nearbyEntities = spatial?.Index.EntityOrigins(point, radius);
            var brushSource = nearbyBrushes == null ? map.Brushes.Values : nearbyBrushes.Select(id => map.Brushes[id]);
            var entitySource = nearbyEntities == null ? map.Entities.Values : nearbyEntities.Select(id => map.Entities[id]);
            bool Match(string name) => className == null || name.Equals(className, StringComparison.OrdinalIgnoreCase);
            var brushes = brushSource.Where(x => (includeHidden || !x.Hidden) &&
                (b?.Contains(x.Id) ?? e == null) && Match(x.ClassName) && (material == null ||
                    x.Faces.Any(f => f.Material.Contains(material, StringComparison.OrdinalIgnoreCase))) &&
                (nearbyBrushes == null || nearbyBrushes.Contains(x.Id))).OrderBy(x => x.Id).ToArray();
            var entities = entitySource.Where(x => (includeHidden || !x.Hidden) && Match(x.ClassName) &&
                (e?.Contains(x.Id) ?? (b == null && material == null)) &&
                (center == null || x.Origin is { } pos && Vector3.DistanceSquared(point, pos) <= radius * radius))
                .OrderBy(x => x.Id).ToArray();
            lock (_watchGate) _observed = view;
            return new
            {
                ok = true, view.Path, view.SavedVersion, view.Revision, view.Minimized, source = "native scene",
                spatialRevision = spatial?.Revision, spatialCandidates = nearby?.CandidateTests,
                counts = new { brushes = map.Brushes.Count, entities = map.Entities.Count, displacements = view.Grids.Faces.Count },
                transfer = new { view.Delta, view.ChangedRecords, view.PayloadBytes, view.UiMs, view.ElapsedMs },
                matchedBrushes = brushes.Length, matchedEntities = entities.Length,
                nextOffset = offset < Math.Max(brushes.Length, entities.Length) - limit ? offset + limit : (int?)null,
                brushes = brushes.Skip(offset).Take(limit).Select(x => new
                {
                    x.Id, x.ClassName, x.EntityId, x.Hidden, sideIds = x.Faces.Select(f => f.Id),
                    displacements = x.Faces.Where(f => f.HasDisplacement).Select(f => f.Id),
                    materials = x.Faces.Select(f => f.Material).Distinct(StringComparer.OrdinalIgnoreCase),
                    x.PlanePointMin, x.PlanePointMax
                }),
                entities = entities.Skip(offset).Take(limit).Select(x => new
                {
                    x.Id, x.ClassName, x.TargetName, x.Hidden, x.HasBrushes,
                    origin = x.Origin is { } v ? new float[] { v.X, v.Y, v.Z } : null,
                    properties = k == null ? null : x.KeyValues.Where(p => k.Contains(p.Key)).ToDictionary()
                })
            };
        }
        catch (Exception ex) when (Expected(ex)) { return new { ok = false, error = ex.Message }; }
    }

    [McpServerTool(Name = "scene_watch", ReadOnly = false, Destructive = false)]
    [Description("Wait for unsaved brush, entity or grid changes since the latest scene_live or scene_watch revision. Reports modified or deleted IDs. Use timeoutMs=0 to check once. No export or UI focus. Polling stops at the end of the call. Does not merge a terrain draft. record=true stores changed IDs and center movements in map_actions as observed, without attributing them to any user. Records at most 512 brushes, 512 entities and 256 grids.")]
    public async Task<object> Watch(string revision, int timeoutMs = 3000, int intervalMs = 350, bool record = false, CancellationToken cancellationToken = default)
    {
        try
        {
            if (timeoutMs is < 0 or > 30000 || intervalMs is < 150 or > 3000)
                throw new ArgumentException("Use timeoutMs 0..30000 and intervalMs 150..3000.");
            WorldRead before;
            lock (_watchGate) before = _observed ?? throw new InvalidOperationException("Start with scene_live.");
            if (before.Revision != revision) throw new InvalidOperationException("Expected the latest scene_live or scene_watch revision.");
            var sw = Stopwatch.StartNew();
            int reads = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var after = terrain.ReadWorld(before.Path);
                ++reads;
                bool changed = revision != after.Revision;
                if (changed || sw.ElapsedMilliseconds >= timeoutMs)
                {
                    lock (_watchGate)
                    {
                        if (_observed?.Revision != revision) throw new InvalidOperationException("Another scene observation replaced this revision.");
                        _observed = after;
                    }
                    var brushes = Report(after.Scene.ChangedBrushes(before.Scene));
                    var entities = Report(after.Scene.ChangedEntities(before.Scene));
                    var sides = Report(ReferenceEquals(before.Grids, after.Grids) ? [] :
                        TerrainTools.Differences(before.Grids, after.Grids));
                    string? journalWarning = changed && record
                        ? MapActivity.Record(before.Path, () => MapActivity.Scene("scene_watch", before, after)) : null;
                    return new { ok = true, changed, after.Revision, brushes, entities, sides, reads, sw.ElapsedMilliseconds,
                        recorded = changed && record && journalWarning == null && MapActionTools.Journal.Enabled, journalWarning };
                }
                await Task.Delay(Math.Min(intervalMs, Math.Max(1, timeoutMs - (int)sw.ElapsedMilliseconds)), cancellationToken);
            }
        }
        catch (Exception ex) when (Expected(ex)) { return new { ok = false, error = ex.Message }; }
    }

    private static object Report(int[] ids) =>
        new { count = ids.Length, ids = ids.Order().Take(500).ToArray(), truncated = ids.Length > 500 };

    private static bool Expected(Exception ex) => ex is InvalidDataException or InvalidOperationException or
        IOException or ArgumentException or UnauthorizedAccessException or OverflowException;
}
