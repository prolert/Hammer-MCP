using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HammerMcp.Core.Maps;

public sealed record MapWorkset(string MapPath, string Name, string Note, DateTime CreatedUtc, DateTime UpdatedUtc,
    string Etag, IReadOnlyDictionary<string, string> Items);
public sealed record MapWorksetSummary(string Name, string Note, DateTime CreatedUtc, DateTime UpdatedUtc, string Etag, int Count);
public sealed record MapWorksetItemStatus(string Key, bool Missing, bool Changed);
public sealed record MapWorksetValidation(int Total, int Missing, int Changed, int Unchanged, IReadOnlyList<MapWorksetItemStatus> Items);

public sealed class MapWorksetStore
{
    private const int MaxStateBytes = 32 * 1024 * 1024;
    private readonly string _root;
    private readonly object _gate = new();
    private static readonly JsonSerializerOptions Json = new() { MaxDepth = 16 };
    private static readonly StringComparer Paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public MapWorksetStore(string? root = null)
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (root is null && local.Length == 0) throw new IOException("LocalApplicationData is unavailable.");
        _root = Path.GetFullPath(root ?? Path.Combine(local, "Hammer-MCP", "MapWorksets", "v1"));
    }

    public MapWorkset Put(string mapPath, string name, string note, IReadOnlyDictionary<string, string> items, string? expectedEtag = null)
    {
        mapPath = FullPath(mapPath); name = Name(name); Note(note); CheckItems(items);
        return Mutate(mapPath, state =>
        {
            var old = Find(state, name);
            if (old is not null) CheckEtag(old, expectedEtag);
            else if (expectedEtag is not null) throw new InvalidOperationException("The named workset no longer exists.");
            if (old is null && state.Worksets.Count >= 256) throw new InvalidOperationException("A map supports at most 256 named worksets.");
            var now = DateTime.UtcNow;
            var next = new Entry { Name = name, Note = note, CreatedUtc = old?.CreatedUtc ?? now, UpdatedUtc = now,
                Etag = Guid.NewGuid().ToString("N"), Items = new(items, StringComparer.Ordinal) };
            if (old is not null) state.Worksets.Remove(old);
            state.Worksets.Add(next);
            return View(mapPath, next);
        });
    }

    public MapWorkset UpdateNote(string mapPath, string name, string note, string expectedEtag)
    {
        mapPath = FullPath(mapPath); name = Name(name); Note(note);
        return Mutate(mapPath, state =>
        {
            var entry = Find(state, name) ?? throw new KeyNotFoundException("The named workset does not exist.");
            CheckEtag(entry, expectedEtag);
            entry.Note = note;
            entry.UpdatedUtc = DateTime.UtcNow;
            entry.Etag = Guid.NewGuid().ToString("N");
            return View(mapPath, entry);
        });
    }

    public MapWorkset Get(string mapPath, string name)
    {
        mapPath = FullPath(mapPath); name = Name(name);
        lock (_gate) return View(mapPath, Find(Read(mapPath), name) ?? throw new KeyNotFoundException("The named workset does not exist."));
    }

    public IReadOnlyList<MapWorksetSummary> List(string mapPath, int offset = 0, int limit = 100)
    {
        mapPath = FullPath(mapPath);
        if (offset < 0 || limit is < 1 or > 256) throw new ArgumentOutOfRangeException(nameof(limit), "offset must be non-negative and limit 1..256.");
        lock (_gate) return Read(mapPath).Worksets.OrderByDescending(e => e.UpdatedUtc).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .Skip(offset).Take(limit).Select(e => new MapWorksetSummary(e.Name, e.Note, e.CreatedUtc, e.UpdatedUtc, e.Etag, e.Items.Count)).ToArray();
    }

    public bool Remove(string mapPath, string name, string expectedEtag)
    {
        mapPath = FullPath(mapPath); name = Name(name);
        return Mutate(mapPath, state =>
        {
            var entry = Find(state, name);
            if (entry is null) return false;
            CheckEtag(entry, expectedEtag);
            state.Worksets.Remove(entry);
            return true;
        });
    }

    public static MapWorksetValidation Validate(MapWorkset workset, string currentMapPath, IReadOnlyDictionary<string, string> items)
    {
        ArgumentNullException.ThrowIfNull(workset);
        ArgumentNullException.ThrowIfNull(items);
        if (!Paths.Equals(FullPath(workset.MapPath), FullPath(currentMapPath))) throw new InvalidOperationException("Workset belongs to another full map path; matching numeric IDs are not transferable.");
        var statuses = workset.Items.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p =>
        {
            bool exists = items.TryGetValue(p.Key, out string? digest);
            return new MapWorksetItemStatus(p.Key, !exists, exists && !string.Equals(p.Value, digest, StringComparison.OrdinalIgnoreCase));
        }).ToArray();
        int missing = statuses.Count(i => i.Missing), changed = statuses.Count(i => i.Changed);
        return new(statuses.Length, missing, changed, statuses.Length - missing - changed, statuses);
    }

    public static string FullPath(string mapPath)
    {
        if (string.IsNullOrWhiteSpace(mapPath) || !Path.IsPathFullyQualified(mapPath) || !Path.GetExtension(mapPath).Equals(".vmf", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Supply a fully qualified Source 1 .vmf path.", nameof(mapPath));
        return Path.GetFullPath(mapPath);
    }

    public static string ObjectKey(string key)
    {
        if (key is null || key.Length > 40) throw new ArgumentException("Workset IDs use solid:ID, side:ID or entity:ID.");
        var parts = key.Split(':');
        if (parts.Length != 2 || parts[0] is not ("solid" or "side" or "entity") ||
            !int.TryParse(parts[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int id) || id <= 0 ||
            key != parts[0] + ":" + id.ToString(System.Globalization.CultureInfo.InvariantCulture))
            throw new ArgumentException("Workset IDs use canonical solid:ID, side:ID or entity:ID with a positive integer.");
        return key;
    }

    private T Mutate<T>(string mapPath, Func<State, T> mutate)
    {
        lock (_gate)
        {
            string directory = DirectoryFor(mapPath);
            CheckLinks(directory);
            Directory.CreateDirectory(directory);
            CheckLinks(directory);
            string lockPath = Path.Combine(directory, ".write.lock");
            CheckLinks(lockPath);
            using var lease = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var state = Read(mapPath);
            var result = mutate(state);
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(state, Json);
            if (bytes.Length > MaxStateBytes) throw new IOException("Workset storage exceeds 32 MiB for this map.");
            string destination = Path.Combine(directory, "worksets.json");
            string temporary = Path.Combine(directory, "worksets-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                { stream.Write(bytes); stream.Flush(flushToDisk: true); }
                CheckLinks(destination);
                File.Move(temporary, destination, overwrite: true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
            return result;
        }
    }

    private State Read(string mapPath)
    {
        string file = Path.Combine(DirectoryFor(mapPath), "worksets.json");
        CheckLinks(file);
        if (!File.Exists(file)) return new() { MapPath = mapPath };
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length > MaxStateBytes) throw new InvalidDataException("Workset storage exceeds 32 MiB.");
        State state;
        try { state = JsonSerializer.Deserialize<State>(stream, Json) ?? throw new InvalidDataException("Empty workset storage."); }
        catch (JsonException ex) { throw new InvalidDataException("Invalid workset storage JSON.", ex); }
        if (state.Schema != 1 || !Paths.Equals(state.MapPath, mapPath) || state.Worksets is null || state.Worksets.Count > 256)
            throw new InvalidDataException("Workset storage schema, map identity or entry limit does not match.");
        try
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in state.Worksets)
            {
                if (entry is null || Name(entry.Name) != entry.Name || !names.Add(entry.Name) || !Guid.TryParseExact(entry.Etag, "N", out _) ||
                    entry.CreatedUtc.Kind != DateTimeKind.Utc || entry.UpdatedUtc.Kind != DateTimeKind.Utc || entry.CreatedUtc > entry.UpdatedUtc)
                    throw new InvalidDataException("Invalid workset name, timestamps or version.");
                Note(entry.Note);
                CheckItems(entry.Items);
            }
        }
        catch (ArgumentException ex) { throw new InvalidDataException("Invalid workset storage values.", ex); }
        return state;
    }

    private string DirectoryFor(string path)
    {
        string normalized = OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;
        return Path.Combine(_root, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))));
    }
    private void CheckLinks(string path)
    {
        string full = Path.GetFullPath(path);
        if (!Paths.Equals(full, _root) && !full.StartsWith(_root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) throw new IOException("Workset path escaped local storage.");
        for (string? current = full; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            if (Path.Exists(current) && File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Worksets cannot traverse redirected storage files/directories.");
    }
    private static Entry? Find(State state, string name) => state.Worksets.FirstOrDefault(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    private static MapWorkset View(string path, Entry entry) => new(path, entry.Name, entry.Note, entry.CreatedUtc, entry.UpdatedUtc, entry.Etag,
        new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(entry.Items, StringComparer.Ordinal)));
    private static void CheckEtag(Entry entry, string? expected)
    {
        if (string.IsNullOrEmpty(expected) || entry.Etag != expected) throw new InvalidOperationException("Workset changed or expectedEtag is missing; get/list the current version before replacing, editing or removing it.");
    }
    private static string Name(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 80 || name.Any(char.IsControl) || name.IndexOfAny(['/', '\\']) >= 0)
            throw new ArgumentException("Use a nonempty workset name up to 80 characters without controls or path separators.");
        return name.Trim();
    }
    private static void Note(string note)
    {
        if (note is null || note.Length > 8192 || note.Contains('\0')) throw new ArgumentException("Manual note is limited to 8192 characters without NUL.");
    }
    private static void CheckItems(IReadOnlyDictionary<string, string> items)
    {
        if (items is null || items.Count is < 1 or > 4096) throw new ArgumentException("A workset needs 1..4096 object IDs.");
        foreach (var pair in items)
            if (ObjectKey(pair.Key) != pair.Key || pair.Value is null || pair.Value.Length != 64 || pair.Value.Any(c => !Uri.IsHexDigit(c)))
                throw new ArgumentException("Only canonical object IDs and 64-character SHA256 fingerprints are stored.");
    }
    private sealed class State
    {
        public int Schema { get; set; } = 1;
        public string MapPath { get; set; } = "";
        public List<Entry> Worksets { get; set; } = [];
    }
    private sealed class Entry
    {
        public string Name { get; set; } = "";
        public string Note { get; set; } = "";
        public DateTime CreatedUtc { get; set; }
        public DateTime UpdatedUtc { get; set; }
        public string Etag { get; set; } = "";
        public Dictionary<string, string> Items { get; set; } = [];
    }
}
