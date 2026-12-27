using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HammerMcp.Core.Maps;

public sealed record MapMemoryChange(string Key, string Change, string Revision, DateTime AtUtc)
{
    public MapMemoryObject? Before { get; init; }
    public MapMemoryObject? After { get; init; }
}
public sealed record MapMemoryRegion(string Name, float[] Min, float[] Max, string Text);
public sealed record MapMemoryNote(string Name, string Text, string[] ObjectKeys, string? Region, bool IntentionalIntersection)
{
    public Dictionary<string, string> ObjectDigests { get; init; } = new(StringComparer.Ordinal);
}
public sealed record MapMemoryData(IReadOnlyList<MapMemoryRegion> Regions, IReadOnlyList<MapMemoryNote> Notes);
public sealed record MapMemoryReport(string Revision, IReadOnlyList<MapMemoryObject> Objects, bool ExternalChange,
    IReadOnlyList<string> Added, IReadOnlyList<string> Changed, IReadOnlyList<string> Removed);

public sealed class MapMemoryStore
{
    private const int MaxStateBytes = 128 * 1024 * 1024;
    private readonly string _root;
    private readonly object _gate = new();
    private State? _current;
    private DateTime _lastContentCheck;
    private static readonly JsonSerializerOptions Json = new() { MaxDepth = 32 };
    private static readonly StringComparer Paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private sealed class State
    {
        public int Schema { get; set; } = 1;
        public string Path { get; set; } = "";
        public string Revision { get; set; } = "";
        public string Etag { get; set; } = "";
        public long Length { get; set; }
        public DateTime WrittenUtc { get; set; }
        public DateTime CreatedUtc { get; set; }
        public List<MapMemoryObject> Objects { get; set; } = [];
        public List<MapMemoryChange> History { get; set; } = [];
        public List<MapMemoryRegion> Regions { get; set; } = [];
        public List<MapMemoryNote> Notes { get; set; } = [];
        private IReadOnlyList<MapMemoryObject>? _view;
        [System.Text.Json.Serialization.JsonIgnore]
        public IReadOnlyList<MapMemoryObject> View => _view ??= Objects.AsReadOnly();
        public State Clone() => new()
        {
            Path = Path,
            Revision = Revision,
            Etag = Etag,
            Length = Length,
            WrittenUtc = WrittenUtc,
            CreatedUtc = CreatedUtc,
            Objects = Objects,
            History = [.. History],
            Regions = [.. Regions],
            Notes = [.. Notes]
        };
    }

    public MapMemoryStore(string? root = null)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (root is null && local.Length == 0) throw new IOException("LocalApplicationData is unavailable.");
        _root = System.IO.Path.GetFullPath(root ?? System.IO.Path.Combine(local, "Hammer-MCP", "MapMemory", "v1"));
    }

    public MapMemoryReport Scan(string path, bool persist = false)
    {
        lock (_gate)
        {
            var old = Load(path);
            var scan = MapMemoryIndex.Scan(path);
            var before = old.Objects.ToDictionary(o => o.Key, StringComparer.Ordinal);
            var now = scan.Objects.ToDictionary(o => o.Key, StringComparer.Ordinal);
            var added = now.Keys.Where(k => !before.ContainsKey(k)).ToArray();
            var changed = now.Keys.Where(k => before.TryGetValue(k, out var item) && item.Digest != now[k].Digest).ToArray();
            var removed = before.Keys.Where(k => !now.ContainsKey(k)).ToArray();
            var next = old.Clone();
            next.Revision = scan.Revision;
            next.Objects = scan.Objects.ToList();
            next.Length = scan.Length;
            next.WrittenUtc = scan.WrittenUtc;
            next.CreatedUtc = File.GetCreationTimeUtc(scan.Path);
            foreach (var (items, kind) in new[] { (added, "added"), (changed, "changed"), (removed, "removed") })
                next.History.AddRange(items.Select(k => new MapMemoryChange(k, kind, scan.Revision, DateTime.UtcNow)
                { Before = before.GetValueOrDefault(k), After = now.GetValueOrDefault(k) }));
            if (next.History.Count > 8192) next.History.RemoveRange(0, next.History.Count - 8192);
            if (persist) Save(next);
            _current = next;
            _lastContentCheck = DateTime.UtcNow;
            return new(scan.Revision, next.View, old.Revision.Length > 0 && old.Revision != scan.Revision, added, changed, removed);
        }
    }

    public MapMemoryReport Current(string path)
    {
        lock (_gate)
        {
            var state = Load(path);
            if (state.Revision.Length == 0) return Scan(path);
            return new(state.Revision, state.View, false, [], [], []);
        }
    }

    /// <summary>Strong checks hash all content. Query checks use metadata plus a periodic three-second content check; writes always hash.</summary>
    public bool IsStale(string path, bool verifyContent = true)
    {
        lock (_gate)
        {
            var state = Load(path);
            var file = new FileInfo(path);
            if (!file.Exists || state.Length != file.Length || state.WrittenUtc != file.LastWriteTimeUtc || state.CreatedUtc != file.CreationTimeUtc) return true;
            if (!verifyContent && DateTime.UtcNow - _lastContentCheck < TimeSpan.FromSeconds(3)) return false;
            bool stale = state.Revision != MapMemoryIndex.Revision(path);
            if (!stale) _lastContentCheck = DateTime.UtcNow;
            return stale;
        }
    }
    public MapMemoryData Memory(string path) { lock (_gate) { var s = Load(path); return new(s.Regions.AsReadOnly(), s.Notes.AsReadOnly()); } }
    public IReadOnlyList<MapMemoryChange> History(string path, string key)
    { lock (_gate) return Load(path).History.Where(h => h.Key == key).Reverse().ToArray(); }
    public void Refresh() { lock (_gate) { _current = null; _lastContentCheck = default; } }

    public void SetRegion(string path, string name, float[] min, float[] max, string text, string expectedRevision)
    {
        Name(name); Text(text, 4096);
        if (min is not { Length: 3 } || max is not { Length: 3 } || !min.Concat(max).All(float.IsFinite) ||
            Enumerable.Range(0, 3).Any(i => min[i] > max[i])) throw new ArgumentException("Expected ordered finite min/max XYZ arrays.");
        Mutate(path, expectedRevision, s =>
        {
            s.Regions.RemoveAll(r => r.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (s.Regions.Count >= 256) throw new InvalidOperationException("Map memory is limited to 256 named regions.");
            s.Regions.Add(new(name, (float[])min.Clone(), (float[])max.Clone(), text));
        });
    }

    public void SetNote(string path, string name, string text, string[] objectKeys, string? region, bool intentional, string expectedRevision)
    {
        Name(name); Text(text, 16384);
        if (objectKeys is null || objectKeys.Length > 64 || objectKeys.Any(k => k is null || k.Length > 80))
            throw new ArgumentException("Supply at most 64 object keys.");
        var keys = objectKeys.Distinct(StringComparer.Ordinal).ToArray();
        if (intentional && keys.Length < 2) throw new ArgumentException("An intentional intersection needs at least two distinct object keys.");
        Mutate(path, expectedRevision, s =>
        {
            var existing = s.Objects.Select(o => o.Key).ToHashSet(StringComparer.Ordinal);
            if (keys.Any(k => !existing.Contains(k))) throw new ArgumentException("A referenced object key does not exist in this scan.");
            if (region is not null && !s.Regions.Any(r => r.Name.Equals(region, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("The named region does not exist.");
            s.Notes.RemoveAll(n => n.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (s.Notes.Count >= 1024) throw new InvalidOperationException("Map memory is limited to 1024 notes.");
            s.Notes.Add(new(name, text, keys, region, intentional)
            { ObjectDigests = s.Objects.Where(o => keys.Contains(o.Key, StringComparer.Ordinal)).ToDictionary(o => o.Key, o => o.Digest, StringComparer.Ordinal) });
        });
    }

    public void Remove(string path, string name, bool region, string expectedRevision)
    {
        Name(name);
        Mutate(path, expectedRevision, s =>
        {
            if (region) s.Regions.RemoveAll(r => r.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            else s.Notes.RemoveAll(n => n.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        });
    }

    private void Mutate(string path, string revision, Action<State> change)
    {
        lock (_gate)
        {
            var state = Load(path);
            if (string.IsNullOrEmpty(revision) || state.Revision != revision || MapMemoryIndex.Revision(path) != revision)
                throw new InvalidOperationException("Stale source revision. Run map_index scan before updating memory.");
            var next = state.Clone();
            change(next);
            Save(next);
            _current = next;
        }
    }

    private State Load(string path)
    {
        var full = MapMemoryIndex.FullPath(path);
        if (_current is { } hit && Paths.Equals(hit.Path, full)) return hit;
        _current = ReadDisk(full) ?? new State { Path = full };
        _lastContentCheck = default;
        return _current;
    }

    private string DirectoryFor(string path)
    {
        var normalized = OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;
        return System.IO.Path.Combine(_root, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))));
    }

    private State? ReadDisk(string path)
    {
        var file = System.IO.Path.Combine(DirectoryFor(path), "state.json");
        CheckLinks(file);
        if (!File.Exists(file)) return null;
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > MaxStateBytes) throw new IOException("Map memory state exceeds 128 MiB.");
        State state;
        try { state = JsonSerializer.Deserialize<State>(stream, Json) ?? throw new InvalidDataException("Empty map memory state."); }
        catch (JsonException e) { throw new InvalidDataException("Invalid map memory JSON.", e); }
        if (state.Schema != 1 || !Paths.Equals(state.Path, path) || state.Objects is null || state.Objects.Count > 250000 ||
            state.History is null || state.History.Count > 8192 || state.Regions is null || state.Regions.Count > 256 ||
            state.Notes is null || state.Notes.Count > 1024 || state.Objects.Any(o => o is null || o.Key != $"{o.Kind}:{o.Id}" || o.Id <= 0 || o.Visgroups is null ||
                o.Min is not null && (o.Min.Length != 3 || !o.Min.All(float.IsFinite)) || o.Max is not null && (o.Max.Length != 3 || !o.Max.All(float.IsFinite)) ||
                o.Min is not null && o.Max is not null && Enumerable.Range(0, 3).Any(i => o.Min[i] > o.Max[i])) ||
            state.Notes.Any(n => n is null || n.Name is null || n.Text is null || n.Text.Length > 16384 || n.ObjectKeys is null || n.ObjectKeys.Length > 64 || n.ObjectDigests is null) ||
            state.Regions.Any(r => r is null || r.Min is not { Length: 3 } || r.Max is not { Length: 3 } || !r.Min.Concat(r.Max).All(float.IsFinite)) ||
            state.History.Any(h => h is null) || state.Objects.Select(o => o.Key).Distinct().Count() != state.Objects.Count)
            throw new InvalidDataException("Map memory schema, map identity or limits do not match.");
        return state;
    }

    private void Save(State state)
    {
        var dir = DirectoryFor(state.Path);
        CheckLinks(dir);
        Directory.CreateDirectory(dir);
        CheckLinks(dir);
        var lockPath = System.IO.Path.Combine(dir, ".write.lock");
        CheckLinks(lockPath);
        using var lease = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var disk = ReadDisk(state.Path);
        if ((disk?.Etag ?? "") != state.Etag)
            throw new InvalidOperationException("Another process changed this map's memory. Refresh before writing.");
        state.Etag = Guid.NewGuid().ToString("N");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(state, Json);
        if (bytes.Length > MaxStateBytes) throw new IOException("Map memory state exceeds 128 MiB.");
        var temp = System.IO.Path.Combine(dir, $"state-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { stream.Write(bytes); stream.Flush(flushToDisk: true); }
            if (MapMemoryIndex.Revision(state.Path) != state.Revision)
                throw new InvalidOperationException("VMF changed before memory was saved. Rescan first.");
            CheckLinks(dir);
            CheckLinks(System.IO.Path.Combine(dir, "state.json"));
            File.Move(temp, System.IO.Path.Combine(dir, "state.json"), overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private void CheckLinks(string path)
    {
        var full = System.IO.Path.GetFullPath(path);
        var prefix = _root.TrimEnd(System.IO.Path.DirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar;
        if (!Paths.Equals(full, _root) && !full.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new IOException("Memory path escaped its storage root.");
        for (var current = full; !string.IsNullOrEmpty(current); current = System.IO.Path.GetDirectoryName(current))
            if (System.IO.Path.Exists(current) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Map memory cannot traverse redirected files or directories.");
    }

    private static void Name(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 80 || name.IndexOfAny(['/', '\\']) >= 0 || name.Any(char.IsControl))
            throw new ArgumentException("Use a nonempty name up to 80 characters without path separators or controls.");
    }
    private static void Text(string text, int limit)
    { if (text is null || text.Length > limit || text.Contains('\0')) throw new ArgumentException($"Text is limited to {limit} characters without NUL."); }
}
