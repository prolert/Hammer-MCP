using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HammerMcp.Core.Maps;

public sealed record EntityIoEntity(int Id, string ClassName, string? TargetName, bool Hidden);
public sealed record EntityIoEdge(int SourceId, string? SourceTargetName, int OutputIndex, VmfConnection Connection, int[] TargetIds, string Resolution)
{
    public int TargetCount { get; init; }
    public IReadOnlyList<EntityIoEntity> Targets { get; init; } = [];
    public bool TargetsTruncated => TargetCount > TargetIds.Length;
}
public sealed record EntityIoGraph(int EntityCount, int SelectedCount, int Total, int Offset, int Limit,
    IReadOnlyList<int> SelectedIds, IReadOnlyList<EntityIoEdge> Edges)
{
    public IReadOnlyList<EntityIoEntity> SelectedEntities { get; init; } = [];
    public bool SelectedTruncated => SelectedCount > SelectedIds.Count;
    public string[] Limitations { get; init; } = ["Target IDs are name-match candidates; runtime tokens, class fallback, templates, scripts and game-specific I/O are not resolved.",
        "Output indices are zero-based per entity in this snapshot; preview again after source changes."];
}
public sealed record EntityIoBatchReport(int Entities, int KeySets, int KeyDeletes, int Positions,
    int OutputsAdded, int OutputsReplaced, int OutputsRemoved, int[] EntityIds);

public static class EntityIo
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    { PropertyNameCaseInsensitive = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, MaxDepth = 16 };

    public static IReadOnlyList<VmfEntity> Read(string text) => EntityIoDocument.Parse(text).Entities.Select(ReadEntity).ToArray();

    public static EntityIoGraph Query(IEnumerable<VmfEntity> entities, int? entityId = null, string? targetname = null,
        string direction = "both", int offset = 0, int limit = 100, bool includeHidden = false)
    {
        ArgumentNullException.ThrowIfNull(entities);
        if (entityId.HasValue && targetname is not null || entityId is <= 0 || targetname is not null && string.IsNullOrWhiteSpace(targetname))
            throw new ArgumentException("Supply a positive entityId or a non-empty exact targetname, or omit both for all entities.");
        if (offset < 0 || limit is < 1 or > 500) throw new ArgumentOutOfRangeException(nameof(limit), "offset must be non-negative and limit 1..500.");
        direction = direction?.ToLowerInvariant() ?? throw new ArgumentException("direction is required.");
        if (direction is not ("inbound" or "outbound" or "both")) throw new ArgumentException("direction must be inbound, outbound or both.");
        var all = entities.Where(e => includeHidden || !e.Hidden).OrderBy(e => e.Id).ToArray();
        if (all.Any(e => e.Id <= 0) || all.Select(e => e.Id).Distinct().Count() != all.Length) throw new InvalidDataException("Entity IDs must be positive and unique.");
        var selected = all.Where(e => entityId is { } id ? e.Id == id : targetname is null || string.Equals(e.TargetName, targetname, StringComparison.OrdinalIgnoreCase)).ToArray();
        if ((entityId.HasValue || targetname is not null) && selected.Length == 0) throw new KeyNotFoundException("No matching visible entity; includeHidden=true includes hidden entities.");
        var selectedIds = selected.Select(e => e.Id).ToHashSet();
        var byId = all.ToDictionary(e => e.Id);
        var names = all.Where(e => !string.IsNullOrEmpty(e.TargetName)).GroupBy(e => e.TargetName!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(e => e.Id).ToArray(), StringComparer.OrdinalIgnoreCase);
        var page = new List<EntityIoEdge>();
        int total = 0;
        foreach (var source in all)
        {
            int index = 0;
            foreach (var connection in source.AllOutputs)
            {
                ValidateConnection(connection);
                int outputIndex = index++;
                int[] targets;
                string resolution;
                if (connection.Target.Equals("!self", StringComparison.OrdinalIgnoreCase)) { targets = [source.Id]; resolution = "self"; }
                else if (connection.Target.StartsWith('!')) { targets = []; resolution = "runtime-token"; }
                else if (connection.Target.Contains('*'))
                {
                    targets = names.Where(kv => MatchWildcard(kv.Key, connection.Target)).SelectMany(kv => kv.Value).Order().ToArray();
                    resolution = targets.Length == 0 ? "unresolved-wildcard" : "wildcard-name-candidates";
                }
                else
                {
                    targets = names.GetValueOrDefault(connection.Target) ?? [];
                    resolution = targets.Length == 0 ? "unresolved-name" : "exact-name-candidates";
                }
                bool outbound = selectedIds.Contains(source.Id), inbound = targets.Any(selectedIds.Contains);
                if (!(direction == "outbound" ? outbound : direction == "inbound" ? inbound : outbound || inbound)) continue;
                if (total++ >= offset && page.Count < limit)
                {
                    int[] visibleTargets = targets.Take(500).ToArray();
                    page.Add(new(source.Id, source.TargetName, outputIndex, connection, visibleTargets, resolution)
                    { TargetCount = targets.Length, Targets = visibleTargets.Select(id => Endpoint(byId[id])).ToArray() });
                }
            }
        }
        return new(all.Length, selected.Length, total, offset, limit, selected.Select(e => e.Id).Take(500).ToArray(), page)
        { SelectedEntities = selected.Take(500).Select(Endpoint).ToArray() };
    }

    public static (string Text, EntityIoBatchReport Report) Apply(string text, string editsJson,
        double coordinateLimit = 16384)
    {
        ArgumentNullException.ThrowIfNull(editsJson);
        if (!double.IsFinite(coordinateLimit) || coordinateLimit is < 1 or > 65536) throw new ArgumentOutOfRangeException(nameof(coordinateLimit));
        if (editsJson.Length > 1_048_576) throw new ArgumentException("Entity edits exceed 1 MiB.", nameof(editsJson));
        Edit?[] edits;
        try { edits = JsonSerializer.Deserialize<Edit?[]>(editsJson, JsonOptions) ?? throw new ArgumentException("Supply an array of entity edits."); }
        catch (JsonException ex) { throw new ArgumentException("Invalid edit JSON: " + ex.Message, nameof(editsJson), ex); }
        if (edits.Length is < 1 or > 256 || edits.Any(e => e is null) || edits.Any(e => e!.EntityId <= 0) || edits.Select(e => e!.EntityId).Distinct().Count() != edits.Length)
            throw new ArgumentException("Supply 1..256 edits with distinct positive entityId values.");
        var document = EntityIoDocument.Parse(text);
        var byId = document.Entities.ToDictionary(e => e.Id);
        var patches = new List<Patch>();
        string newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        int sets = 0, deletes = 0, positions = 0, added = 0, replaced = 0, removed = 0;
        foreach (var editOrNull in edits)
        {
            var edit = editOrNull!;
            if (!byId.TryGetValue(edit.EntityId, out var entity)) throw new ArgumentException($"Entity ID {edit.EntityId} does not exist.");
            var read = ReadEntity(entity);
            var set = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (edit.Set is { Count: > 128 } || edit.DeleteKeys is { Length: > 128 } || edit.Outputs is { Length: > 256 })
                throw new ArgumentException("An entity edit supports up to 128 set keys, 128 deleteKeys and 256 output edits.");
            foreach (var pair in edit.Set ?? [])
            {
                ValidateKey(pair.Key);
                if (pair.Key.Equals("id", StringComparison.OrdinalIgnoreCase) || pair.Key.Equals("origin", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("ID is immutable; use position to change point entity origin.");
                ValidateText(pair.Value, "keyvalue", 65536, true);
                if (pair.Key.Equals("classname", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(pair.Value)) throw new ArgumentException("classname must not be empty.");
                if (LooksLikeOutput(pair.Key, pair.Value)) throw new ArgumentException("Use outputs edits for entity outputs.");
                if (!set.TryAdd(pair.Key, pair.Value)) throw new ArgumentException("Set keys must be distinct ignoring case.");
            }
            var delete = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string key in edit.DeleteKeys ?? [])
            {
                ValidateKey(key);
                if (key.Equals("id", StringComparison.OrdinalIgnoreCase) || key.Equals("classname", StringComparison.OrdinalIgnoreCase) || key.Equals("origin", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("id, classname and origin cannot be deleted.");
                if (!delete.Add(key) || set.ContainsKey(key)) throw new ArgumentException("Delete keys must be distinct and cannot also be set.");
            }
            var append = new StringBuilder();
            foreach (var pair in set)
            {
                var existing = Scalar(entity, pair.Key);
                if (existing is not null && LooksLikeOutput(existing.Name, existing.Value!)) throw new ArgumentException("Use output indices to edit existing outputs.");
                if (existing?.Value == pair.Value) continue;
                if (existing is null) append.Append(newline).Append('\t').Append(Line(pair.Key, pair.Value)).Append(newline);
                else patches.Add(new(existing.ValueStart, existing.ValueEnd, Quote(pair.Value)));
                sets++;
            }
            foreach (string key in delete)
            {
                var existing = Scalar(entity, key);
                if (existing is null) continue;
                if (LooksLikeOutput(existing.Name, existing.Value!)) throw new ArgumentException("Use output indices to remove outputs.");
                patches.Add(new(existing.Start, existing.End, ""));
                deletes++;
            }
            if (edit.Position is { } position)
            {
                if (read.HasBrushes) throw new InvalidDataException("position supports point entities only. Brush entity movement requires translating its geometry and dependent spatial fields.");
                if (position.Length != 3 || position.Any(v => !double.IsFinite(v) || Math.Abs(v) > coordinateLimit))
                    throw new ArgumentException("position requires three finite numbers within coordinateLimit.");
                string value = string.Join(' ', position.Select(v => v.ToString("0.#########", CultureInfo.InvariantCulture)));
                var existing = Scalar(entity, "origin");
                if (existing?.Value != value)
                {
                    if (existing is null) append.Append(newline).Append('\t').Append(Line("origin", value)).Append(newline);
                    else patches.Add(new(existing.ValueStart, existing.ValueEnd, Quote(value)));
                    positions++;
                }
            }
            var outputs = OutputNodes(entity);
            var touched = new HashSet<int>();
            var newOutputs = new StringBuilder();
            foreach (var outputOrNull in edit.Outputs ?? [])
            {
                var output = outputOrNull ?? throw new ArgumentException("Output edits cannot be null.");
                string action = output.Action?.ToLowerInvariant() ?? throw new ArgumentException("An output edit requires action.");
                if (action is not ("add" or "replace" or "remove")) throw new ArgumentException("Output action must be add, replace or remove.");
                EntityIoNode? existing = null;
                if (action == "add")
                {
                    if (output.Index.HasValue) throw new ArgumentException("Added outputs must omit index.");
                }
                else
                {
                    if (output.Index is not { } index || index < 0 || index >= outputs.Count || !touched.Add(index)) throw new ArgumentException("replace/remove requires an existing zero-based output index used once in this batch.");
                    existing = outputs[index];
                }
                if (action == "remove") { patches.Add(new(existing!.Start, existing.End, "")); removed++; continue; }
                var connection = new VmfConnection(output.Output ?? "", output.Target ?? "", output.Input ?? "", output.Parameter ?? "", output.Delay, output.TimesToFire);
                ValidateConnection(connection, portable: true);
                string value = string.Join('\u001b', connection.Target, connection.Input, connection.Parameter,
                    connection.Delay.ToString("R", CultureInfo.InvariantCulture), connection.TimesToFire.ToString(CultureInfo.InvariantCulture));
                string line = Line(connection.Output, value);
                if (action == "replace") { patches.Add(new(existing!.Start, existing.End, line)); replaced++; }
                else { newOutputs.Append(newline).Append("\t\t").Append(line).Append(newline); added++; }
            }
            if (newOutputs.Length > 0)
            {
                var connections = entity.Children.Where(n => n.Is("connections") && n.Value is null).ToArray();
                if (connections.Length > 1) throw new InvalidDataException("Multiple connections blocks are ambiguous; additions require a single block.");
                if (connections.Length == 1) patches.Add(new(connections[0].Close, connections[0].Close, newOutputs.ToString()));
                else append.Append(newline).Append("\tconnections").Append(newline).Append("\t{").Append(newOutputs).Append("\t}").Append(newline);
            }
            if (append.Length > 0) patches.Add(new(entity.Close, entity.Close, append.ToString()));
        }
        var outputText = new StringBuilder(text);
        foreach (var patch in patches.OrderByDescending(p => p.Start).ThenByDescending(p => p.End))
            outputText.Remove(patch.Start, patch.End - patch.Start).Insert(patch.Start, patch.Value);
        string result = outputText.ToString();
        _ = Read(result);
        return (result, new(edits.Length, sets, deletes, positions, added, replaced, removed, edits.Select(e => e!.EntityId).ToArray()));
    }

    private static VmfEntity ReadEntity(EntityIoNode entity)
    {
        var outputs = OutputNodes(entity);
        var outputSet = outputs.ToHashSet();
        var keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in entity.Children.Where(n => n.Value is not null && !outputSet.Contains(n)))
            if (!keys.TryAdd(node.Name, node.Value!)) throw new InvalidDataException($"Entity {entity.Id} has duplicate scalar key '{node.Name}'.");
        string className = keys.GetValueOrDefault("classname") ?? throw new InvalidDataException($"Entity {entity.Id} has no classname.");
        Vector3? origin = null;
        if (keys.TryGetValue("origin", out var value))
        {
            origin = VmfEntities.ParseVector(value);
            if (origin is not { } v || !float.IsFinite(v.X) || !float.IsFinite(v.Y) || !float.IsFinite(v.Z)) throw new InvalidDataException($"Entity {entity.Id} has an invalid origin.");
        }
        bool brushes = entity.Children.Any(n => n.Value is null && (n.Is("solid") || n.Is("hidden") && n.Descendants().Any(d => d.Is("solid") && d.Value is null)));
        return new(entity.Id, className, origin, keys.GetValueOrDefault("targetname"), entity.Hidden, brushes, keys)
        { Connections = outputs.Select(ParseConnection).ToArray() };
    }

    private static EntityIoNode? Scalar(EntityIoNode entity, string key)
    {
        var nodes = entity.Children.Where(n => n.Value is not null && n.Is(key)).ToArray();
        if (nodes.Length > 1) throw new InvalidDataException($"Scalar key '{key}' is ambiguous; use output indices for duplicate outputs.");
        return nodes.FirstOrDefault();
    }

    private static List<EntityIoNode> OutputNodes(EntityIoNode entity)
    {
        var result = new List<EntityIoNode>();
        foreach (var node in entity.Children)
        {
            if (node.Value is not null && LooksLikeOutput(node.Name, node.Value)) result.Add(node);
            else if (node.Is("connections") && node.Value is null)
            {
                if (node.Children.Any(n => n.Value is null)) throw new InvalidDataException("Output connection blocks cannot contain nested blocks.");
                result.AddRange(node.Children);
            }
        }
        return result;
    }

    private static VmfConnection ParseConnection(EntityIoNode node)
    {
        string value = node.Value!;
        var parts = value.Split(value.Contains('\u001b') ? '\u001b' : ',');
        if (parts.Length != 5 || !float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float delay) ||
            !int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out int times))
            throw new InvalidDataException("An existing output must contain exactly five target,input,parameter,delay,times fields.");
        var connection = new VmfConnection(node.Name, parts[0], parts[1], parts[2], delay, times);
        try { ValidateConnection(connection); }
        catch (ArgumentException ex) { throw new InvalidDataException("Invalid existing output: " + ex.Message, ex); }
        return connection;
    }

    private static bool LooksLikeOutput(string key, string value) => (key.StartsWith("On", StringComparison.OrdinalIgnoreCase) ||
        key.StartsWith("Out", StringComparison.OrdinalIgnoreCase)) && (value.Contains(',') || value.Contains('\u001b'));

    private static void ValidateConnection(VmfConnection connection, bool portable = false)
    {
        ValidateKey(connection.Output);
        ValidateText(connection.Target, "target", 1024, false, portable);
        ValidateText(connection.Input, "input", 1024, false, portable);
        ValidateText(connection.Parameter, "parameter", 4096, true, portable);
        if (!float.IsFinite(connection.Delay) || connection.Delay < 0 || connection.TimesToFire < -1)
            throw new ArgumentException("Output delay must be finite and non-negative; timesToFire must be >= -1.");
    }

    private static void ValidateKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 256 || key.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '"' or '\\' or '{' or '}'))
            throw new ArgumentException("Keys/output names require 1..256 characters without whitespace, quotes, braces or backslashes.");
    }
    private static void ValidateText(string? value, string what, int maximum, bool empty, bool portable = true)
    {
        if (value is null || value.Length > maximum || (!empty && string.IsNullOrWhiteSpace(value)) || value.Any(char.IsControl))
            throw new ArgumentException($"{what} must be {(empty ? "0" : "1")}..{maximum} characters with no control characters (including ESC separators).");
        if (portable && (value.Contains('"') || value.Contains("\\\\", StringComparison.Ordinal) || value.EndsWith('\\')))
            throw new ArgumentException($"{what} contains nonportable VMF quoting or backslash escapes. Use plain text/forward slashes; embedded quotes, consecutive backslashes and a trailing backslash are not generated.");
    }
    private static bool MatchWildcard(string value, string pattern)
    {
        int v = 0, p = 0, star = -1, restart = -1;
        while (v < value.Length)
        {
            if (p < pattern.Length && char.ToUpperInvariant(pattern[p]) == char.ToUpperInvariant(value[v])) { p++; v++; }
            else if (p < pattern.Length && pattern[p] == '*') { star = p++; restart = v; }
            else if (star >= 0) { p = star + 1; v = ++restart; }
            else return false;
        }
        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }
    private static string Quote(string value) => "\"" + value + "\"";
    private static EntityIoEntity Endpoint(VmfEntity entity) => new(entity.Id, entity.ClassName, entity.TargetName, entity.Hidden);
    private static string Line(string key, string value) => Quote(key) + " " + Quote(value);
    private sealed record Patch(int Start, int End, string Value);
    private sealed class Edit
    {
        public int EntityId { get; set; }
        public Dictionary<string, string>? Set { get; set; }
        public string[]? DeleteKeys { get; set; }
        public double[]? Position { get; set; }
        public OutputEdit?[]? Outputs { get; set; }
    }
    private sealed class OutputEdit
    {
        public string? Action { get; set; }
        public int? Index { get; set; }
        public string? Output { get; set; }
        public string? Target { get; set; }
        public string? Input { get; set; }
        public string? Parameter { get; set; }
        public float Delay { get; set; }
        public int TimesToFire { get; set; } = -1;
    }
}
