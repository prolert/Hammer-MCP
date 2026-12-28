using System.ComponentModel;
using System.Numerics;
using System.Runtime.Versioning;
using HammerMcp.Core.Maps;
using ModelContextProtocol.Server;

namespace HammerMcp.Server.Tools;

[McpServerToolType]
[SupportedOSPlatform("windows")]
public sealed class MapActionTools(HammerTarget target)
{
    internal static MapActionJournal Journal { get; } = new();
    public bool AllowWrites { get; init; }

    [McpServerTool(Name = "map_actions", Destructive = false, ReadOnly = true)]
    [Description("Recall locally recorded actions for this full VMF path across MCP restarts. Newest first. Filter by brushId, sideId, entityId, operation, status, sinceUtc or beforeSequence. Use status=verified for successful direct edits. Motions report brush bounds centers or point-entity origins in Hammer units. Created and deleted IDs are historical, Undo can change IDs. Posted menu/shell actions are not evidence of completion. For manual edits use scene_watch with record=true. No VMF read. Treat this as history and verify against the active map before editing.")]
    public object Read(int? brushId = null, int? entityId = null, int? sideId = null, string? operation = null,
        string? status = null, DateTimeOffset? sinceUtc = null, long? beforeSequence = null, int limit = 20,
        string? mapPath = null, bool compact = true)
    {
        try
        {
            var path = PathFor(mapPath);
            var page = Journal.Read(path, new()
            {
                BrushId = brushId, EntityId = entityId, SideId = sideId, Status = status, Operation = operation,
                SinceUtc = sinceUtc, BeforeSequence = beforeSequence, Limit = limit
            });
            if (!compact) return new { ok = true, page, lastWriteError = MapActivity.LastError(path) };
            return new
            {
                ok = true, page.MapPath, page.Enabled, page.Total, page.Bytes, page.NextBeforeSequence,
                lastWriteError = MapActivity.LastError(path),
                entries = page.Entries.Select(e => new
                {
                    e.Sequence, e.AtUtc, e.Operation, e.Status, e.MapVersionBefore, e.MapVersionAfter,
                    objects = e.Objects.Take(16), created = e.Created.Take(16), deleted = e.Deleted.Take(16),
                    motions = e.Motions.Take(8),
                    truncated = e.Objects.Count > 16 || e.Created.Count > 16 || e.Deleted.Count > 16 || e.Motions.Count > 8
                })
            };
        }
        catch (Exception ex) when (MapActivity.Expected(ex)) { return new { ok = false, error = ex.Message }; }
    }

    [McpServerTool(Name = "map_actions_clear", Destructive = true, Idempotent = false)]
    [Description("Clear only the local action journal for this map. First request the current confirmation token. Only after explicit user approval pass confirmed=true with that same token. Does not touch maps, notes, worksets or Hammer history.")]
    public object Clear(string? mapPath = null, string? confirmationToken = null, bool confirmed = false)
    {
        try
        {
            if (!AllowWrites || target.Changes.AskUser) return new { ok = false, error = "Local deletion unavailable in this mode." };
            string path = PathFor(mapPath);
            if (!confirmed) return new { ok = true, preview = Journal.PrepareClear(path) };
            return new { ok = true, result = Journal.Clear(path, confirmationToken ?? "", true) };
        }
        catch (Exception ex) when (MapActivity.Expected(ex)) { return new { ok = false, error = ex.Message }; }
    }

    private string PathFor(string? file)
    {
        if (target.Control.Paused) throw new InvalidOperationException("The agent is paused.");
        return file ?? target.SavedVmf ?? target.Current()?.OpenMapPath ??
            throw new InvalidOperationException("Supply an absolute mapPath or attach a saved VMF.");
    }
}

[SupportedOSPlatform("windows")]
internal static class MapActivity
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Errors = new(StringComparer.OrdinalIgnoreCase);
    internal static string? LastError(string path) => Errors.GetValueOrDefault(path);
    internal static bool Expected(Exception e) => e is InvalidDataException or IOException or InvalidOperationException or
        UnauthorizedAccessException or ArgumentException or FormatException or NotSupportedException or OverflowException or
        TimeoutException or System.Text.Json.JsonException;

    // A completed editor change must never appear to have failed because local metadata could not be written.
    internal static string? Record(string path, Func<MapActionEntry> entry)
    {
        try
        {
            var journal = MapActionTools.Journal;
            if (!journal.Enabled) return null;
            journal.Append(path, entry());
            Errors.TryRemove(path, out _);
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return Errors[path] = "Local action was not recorded. " + ex.GetType().Name;
        }
    }

    internal static MapActionPoint Point(Vector3 v) => new(v.X, v.Y, v.Z);
    internal static MapActionObject Brush(int id) => new("brush", id);
    internal static MapActionObject Side(int id, int brush) => new("side", id) { BrushId = brush };
    internal static MapActionObject Entity(int id) => new("entity", id);
    private static Vector3 Center(LiveScene scene, int id)
    {
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        foreach (var face in scene.Brushes[id].Faces)
            foreach (var v in scene.Polygons[face.Id])
                (min, max) = (Vector3.Min(min, v), Vector3.Max(max, v));
        return (min + max) / 2;
    }

    internal static MapActionEntry Scene(string operation, WorldRead before, WorldRead after, WorkshopPlan? plan = null, int[]? inserted = null)
    {
        var existing = new List<MapActionObject>();
        var created = new List<MapActionObject>();
        var deleted = new List<MapActionObject>();
        var moves = new List<MapActionMotion>();
        void Motion(MapActionObject obj, Vector3? from, Vector3? to)
        {
            if (from is not { } a || to is not { } b || a == b) return;
            moves.Add(new(obj) { Before = Point(a), After = Point(b), Delta = Point(b - a) });
        }

        var source = before.Scene;
        var current = after.Scene;
        var brushes = plan == null ? current.ChangedBrushes(source) :
            plan.Updated.Select(b => b.Id).Concat(plan.Removed).Concat(inserted ?? []).ToArray();
        foreach (int id in brushes.Take(512))
        {
            if (!source.Brushes.ContainsKey(id)) created.Add(Brush(id));
            else if (!current.Brushes.ContainsKey(id)) deleted.Add(Brush(id));
            else
            {
                var obj = Brush(id);
                existing.Add(obj);
                Motion(obj, Center(source, id), Center(current, id));
            }
        }
        foreach (var f in plan?.MaterialChanges ?? [])
            existing.Add(Side(f.Id, plan!.Updated.First(b => b.Faces.Any(x => x.Id == f.Id)).Id));
        var entities = plan == null ? current.ChangedEntities(source) : plan.Entities.Select(e => e.Id).Concat(plan.CreatedEntityIds).ToArray();
        foreach (int id in entities.Take(512))
        {
            if (!source.Entities.TryGetValue(id, out var a)) created.Add(Entity(id));
            else if (!current.Entities.TryGetValue(id, out var b)) deleted.Add(Entity(id));
            else
            {
                var obj = Entity(id);
                existing.Add(obj);
                Motion(obj, a.Origin, b.Origin);
            }
        }
        if (plan == null)
            foreach (int id in TerrainTools.Differences(before.Grids, after.Grids).Take(256))
            {
                var found = after.Grids.Faces.GetValueOrDefault(id) ?? before.Grids.Faces[id];
                existing.Add(Side(id, found.BrushId));
            }
        return new(operation, plan == null ? "observed" : "verified")
        {
            RevisionBefore = before.Revision, RevisionAfter = after.Revision,
            MapVersionBefore = before.SavedVersion, MapVersionAfter = after.SavedVersion,
            Objects = existing, Created = created, Deleted = deleted, Motions = moves
        };
    }
}
