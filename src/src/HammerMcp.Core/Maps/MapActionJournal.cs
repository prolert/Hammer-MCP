using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HammerMcp.Core.Maps;

/// <summary>Persistent, bounded, per-map metadata journal. Does not read or write VMFs.</summary>
public sealed class MapActionJournal
{
    public const string DisableEnvironmentVariable = "HAMMER_MCP_DISABLE_ACTION_JOURNAL";
    private const int HardMaxBytes = 64 * 1024 * 1024;
    private const int HardMaxEntries = 100000;
    private readonly string _root;
    private readonly int _maxEntries;
    private readonly int _maxBytes;
    private readonly TimeSpan _lockTimeout;
    private static readonly StringComparer Paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly JsonSerializerOptions Json = new()
    { MaxDepth = 16, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    private sealed class State
    {
        public int Schema { get; set; } = 1;
        public string MapPath { get; set; } = "";
        public long NextSequence { get; set; } = 1;
        public List<MapActionEntry> Entries { get; set; } = [];
    }

    /// <summary>Limits apply on every append. Root defaults to LocalApplicationData/Hammer-MCP/MapMemory/Journal/v1.
    /// Existing history can still be read or explicitly cleared when recording is disabled by the environment.</summary>
    public MapActionJournal(string? root = null, int maxEntries = 2048, int maxBytes = 4 * 1024 * 1024,
        TimeSpan? lockTimeout = null)
    {
        if (maxEntries is < 1 or > HardMaxEntries || maxBytes is < 1024 or > HardMaxBytes)
            throw new ArgumentException("Journal limits must be 1..100000 entries and 1024..67108864 bytes.");
        _lockTimeout = lockTimeout ?? TimeSpan.FromSeconds(10);
        if (_lockTimeout <= TimeSpan.Zero || _lockTimeout > TimeSpan.FromSeconds(60))
            throw new ArgumentException("Journal lock timeout must be greater than zero and at most 60 seconds.");
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (root is null && local.Length == 0) throw new IOException("LocalApplicationData is unavailable.");
        _root = Path.GetFullPath(root ?? Path.Combine(local, "Hammer-MCP", "MapMemory", "Journal", "v1"));
        _maxEntries = maxEntries;
        _maxBytes = maxBytes;
    }

    /// <summary>HAMMER_MCP_DISABLE_ACTION_JOURNAL=1, true, on or yes suppresses new recording, without deleting retained history.</summary>
    public bool Enabled => Environment.GetEnvironmentVariable(DisableEnvironmentVariable)?.Trim().ToLowerInvariant() is not ("1" or "true" or "on" or "yes");

    /// <summary>Append a structured event and return its assigned ID/sequence, or null when recording is disabled.
    /// Every successful append reloads the latest disk snapshot while holding a per-map interprocess lease.</summary>
    public MapActionEntry? Append(string vmfPath, MapActionEntry entry)
    {
        if (!Enabled) return null;
        string map = MapPath(vmfPath);
        var normalized = Normalize(entry);
        string directory = DirectoryFor(map);
        using var lease = Lease(directory, create: true);
        string file = Path.Combine(directory, "journal.json");
        var state = Load(file, map);
        if (state.NextSequence == long.MaxValue) throw new IOException("Journal sequence range is exhausted; explicitly clear this map's journal.");
        normalized = normalized with { Sequence = state.NextSequence++, EntryId = Guid.NewGuid() };
        state.Entries.Add(normalized);
        if (state.Entries.Count > _maxEntries) state.Entries.RemoveRange(0, state.Entries.Count - _maxEntries);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(state, Json);
        if (bytes.Length > _maxBytes && state.Entries.Count > 1)
        {
            // Find the smallest oldest prefix to evict without repeatedly serializing every prefix.
            var all = state.Entries;
            int low = 1, high = all.Count - 1;
            while (low < high)
            {
                int middle = low + (high - low) / 2;
                state.Entries = all.GetRange(middle, all.Count - middle);
                if (JsonSerializer.SerializeToUtf8Bytes(state, Json).Length <= _maxBytes) high = middle;
                else low = middle + 1;
            }
            state.Entries = all.GetRange(low, all.Count - low);
            bytes = JsonSerializer.SerializeToUtf8Bytes(state, Json);
        }
        if (bytes.Length > _maxBytes) throw new ArgumentException("The journal entry exceeds this journal's byte limit.");
        Save(file, bytes);
        return normalized;
    }

    /// <summary>Read newest-first retained history. Object filters also include created/deleted IDs, motion targets and supplied owners.
    /// SinceUtc is inclusive; BeforeSequence is exclusive. No map file access or cached state is involved.</summary>
    public MapActionJournalPage Read(string vmfPath, MapActionQuery? query = null)
    {
        string map = MapPath(vmfPath);
        query ??= new();
        Validate(query);
        string directory = DirectoryFor(map);
        using var lease = Lease(directory, create: false);
        if (lease is null) return new(map, Enabled, 0, 0, [], null);
        string file = Path.Combine(directory, "journal.json");
        var state = Load(file, map);
        var selected = state.Entries.AsEnumerable().Reverse().Where(e => Matches(e, query)).Take(query.Limit + 1).ToArray();
        var entries = selected.Take(query.Limit).ToArray();
        return new(map, Enabled, state.Entries.Count, File.Exists(file) ? new FileInfo(file).Length : 0,
            entries, selected.Length > query.Limit ? entries[^1].Sequence : null);
    }

    /// <summary>Prepare confirmation for this exact map and current journal content, including damaged JSON. Does not delete anything.</summary>
    public MapActionClearConfirmation PrepareClear(string vmfPath)
    {
        string map = MapPath(vmfPath);
        string directory = DirectoryFor(map);
        using var lease = Lease(directory, create: false);
        string file = Path.Combine(directory, "journal.json");
        if (lease is null) return new(map, ConfirmationToken(map, "absent"), 0, false);
        return Confirmation(file, map);
    }

    /// <summary>Delete only this map's journal.json after explicit confirmation. Any append since PrepareClear invalidates the token.
    /// The caller is responsible for obtaining the user's confirmation before passing confirmed=true.</summary>
    public MapActionClearResult Clear(string vmfPath, string confirmationToken, bool confirmed = false)
    {
        if (!confirmed) throw new InvalidOperationException("Clearing map action history requires explicit user confirmation.");
        string map = MapPath(vmfPath);
        string directory = DirectoryFor(map);
        using var lease = Lease(directory, create: true);
        string file = Path.Combine(directory, "journal.json");
        var current = Confirmation(file, map);
        if (string.IsNullOrEmpty(confirmationToken) || !string.Equals(current.ConfirmationToken, confirmationToken, StringComparison.Ordinal))
            throw new InvalidOperationException("The confirmation belongs to another map or stale history. Prepare and confirm this map's current journal again.");
        CheckLinks(file);
        if (File.Exists(file)) File.Delete(file);
        return new(map, current.EntryCount, true);
    }

    private State Load(string file, string map)
    {
        CheckLinks(file);
        if (!File.Exists(file)) return new() { MapPath = map };
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > HardMaxBytes) throw new InvalidDataException("Journal exceeds the 64 MiB safety limit.");
        State state;
        try { state = JsonSerializer.Deserialize<State>(stream, Json) ?? throw new InvalidDataException("Empty map action journal."); }
        catch (JsonException e) { throw new InvalidDataException("Invalid map action journal JSON.", e); }
        if (state.Schema != 1 || !Paths.Equals(state.MapPath, map) || state.Entries is null || state.Entries.Count > HardMaxEntries || state.NextSequence < 1)
            throw new InvalidDataException("Map action journal schema, identity or bounds do not match.");
        long sequence = 0;
        var ids = new HashSet<Guid>();
        foreach (var entry in state.Entries)
        {
            try { _ = Normalize(entry); }
            catch (ArgumentException e) { throw new InvalidDataException("Map action journal entry is invalid.", e); }
            if (entry.Sequence <= sequence || entry.Sequence >= state.NextSequence || entry.EntryId == Guid.Empty || !ids.Add(entry.EntryId) || entry.AtUtc.Offset != TimeSpan.Zero)
                throw new InvalidDataException("Map action journal sequence, identity or UTC timestamp is invalid.");
            sequence = entry.Sequence;
        }
        return state;
    }

    private void Save(string file, byte[] bytes)
    {
        string directory = Path.GetDirectoryName(file)!;
        string temp = Path.Combine(directory, $".journal-{Guid.NewGuid():N}.tmp");
        try
        {
            CheckLinks(directory);
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { stream.Write(bytes); stream.Flush(flushToDisk: true); }
            CheckLinks(file);
            File.Move(temp, file, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private FileStream? Lease(string directory, bool create)
    {
        CheckLinks(directory);
        if (!Directory.Exists(directory))
        {
            if (!create) return null;
            Directory.CreateDirectory(directory);
            CheckLinks(directory);
        }
        string file = Path.Combine(directory, ".journal.lock");
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            CheckLinks(file);
            try { return new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException e) when (elapsed.Elapsed < _lockTimeout)
            {
                if (!Directory.Exists(directory)) throw new IOException("Journal directory disappeared while waiting for the lock.", e);
                Thread.Sleep(10);
            }
        }
    }

    private MapActionClearConfirmation Confirmation(string file, string map)
    {
        CheckLinks(file);
        string content = "absent";
        if (File.Exists(file))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            content = Convert.ToHexString(SHA256.HashData(stream));
        }
        string token = ConfirmationToken(map, content);
        int? count = 0;
        bool corrupt = false;
        try { count = Load(file, map).Entries.Count; }
        catch (InvalidDataException) { count = null; corrupt = true; }
        return new(map, token, count, corrupt);
    }

    private static string ConfirmationToken(string map, string content) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Identity(map) + "\n" + content)));

    private static string MapPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) throw new ArgumentException("Journal identity requires an absolute saved .vmf path.");
        return MapMemoryIndex.FullPath(path);
    }
    private static string Identity(string map) => OperatingSystem.IsWindows() ? map.ToUpperInvariant() : map;
    private string DirectoryFor(string map) => Path.Combine(_root, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Identity(map)))));
    private void CheckLinks(string path)
    {
        string full = Path.GetFullPath(path);
        string prefix = _root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!Paths.Equals(full, _root) && !full.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new IOException("Journal path escaped its storage root.");
        for (string? current = full; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            // GetAttributes also sees dangling reparse points, unlike File.Exists/Path.Exists.
            try
            {
                if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("Journal storage cannot traverse redirected files or directories.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private static bool Token(string? value, int max = 128) => !string.IsNullOrEmpty(value) && value.Length <= max &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or ':');
    private static bool RevisionToken(string value)
    {
        if (Token(value)) return true;
        if (value.Length is < 8 or > 128 || value[0] != 's') return false;
        var sides = value[1..].Split('/');
        return sides.Length == 2 && sides.All(side =>
        {
            var pair = side.Split('-');
            return pair.Length == 2 && pair.All(id => id.Length > 0 && id.All(char.IsAsciiDigit));
        });
    }
    private static string Status(string value) => value?.ToLowerInvariant() is "verified" or "posted" or "observed" or "inspect"
        ? value.ToLowerInvariant() : throw new ArgumentException("Journal status must be verified, posted, observed or inspect.");
    private static void Id(int? id) { if (id is <= 0) throw new ArgumentException("Object IDs must be positive."); }
    private static MapActionObject Object(MapActionObject value)
    {
        ArgumentNullException.ThrowIfNull(value);
        string? kind = value.Kind?.ToLowerInvariant();
        if (kind == "solid") kind = "brush";
        if (kind is not ("brush" or "entity" or "side")) throw new ArgumentException("Journal object kind must be brush, entity or side.");
        Id(value.Id); Id(value.BrushId); Id(value.EntityId);
        return new(kind, value.Id) { BrushId = value.BrushId, EntityId = value.EntityId };
    }
    private static void Point(MapActionPoint? point)
    {
        if (point is not { } p) return;
        if (!double.IsFinite(p.X) || !double.IsFinite(p.Y) || !double.IsFinite(p.Z) ||
            Math.Max(Math.Abs(p.X), Math.Max(Math.Abs(p.Y), Math.Abs(p.Z))) > 1e8)
            throw new ArgumentException("Journal coordinates must be finite and within 100000000 HU.");
    }
    private static MapActionEntry Normalize(MapActionEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!Token(entry.Operation) || entry.MapVersionBefore is < 0 || entry.MapVersionAfter is < 0 ||
            entry.RevisionBefore is not null && !RevisionToken(entry.RevisionBefore) || entry.RevisionAfter is not null && !RevisionToken(entry.RevisionAfter))
            throw new ArgumentException("Use a short operation/revision token and nonnegative map versions, without raw map text or keyvalues.");
        if (entry.Objects is null || entry.Created is null || entry.Deleted is null || entry.Motions is null ||
            entry.Objects.Count + entry.Created.Count + entry.Deleted.Count > 16384 || entry.Motions.Count > 4096)
            throw new ArgumentException("Journal entries support at most 16384 object references and 4096 motions.");
        var motions = entry.Motions.Select(m =>
        {
            ArgumentNullException.ThrowIfNull(m);
            if (m.Before is null && m.After is null && m.Delta is null || m.VertexIndex is < 0 || m.EdgeIndex is < 0 || m.VertexIndex is not null && m.EdgeIndex is not null)
                throw new ArgumentException("Motions require coordinates and at most one nonnegative vertex/edge index.");
            Point(m.Before); Point(m.After); Point(m.Delta);
            return m with { Object = Object(m.Object) };
        }).ToArray();
        return entry with
        {
            Status = Status(entry.Status), AtUtc = entry.AtUtc.ToUniversalTime(),
            Objects = entry.Objects.Select(Object).Distinct().ToArray(), Created = entry.Created.Select(Object).Distinct().ToArray(),
            Deleted = entry.Deleted.Select(Object).Distinct().ToArray(), Motions = motions
        };
    }
    private static void Validate(MapActionQuery query)
    {
        Id(query.BrushId); Id(query.EntityId); Id(query.SideId);
        if (query.Limit is < 1 or > 1000 || query.BeforeSequence is <= 0 || query.Operation is not null && !Token(query.Operation))
            throw new ArgumentException("Journal query requires limit 1..1000, positive sequence and a short operation token.");
        if (query.Status is not null) _ = Status(query.Status);
    }
    private static bool Matches(MapActionEntry entry, MapActionQuery query)
    {
        if (query.Operation is not null && !entry.Operation.Equals(query.Operation, StringComparison.OrdinalIgnoreCase) ||
            query.Status is not null && !entry.Status.Equals(query.Status, StringComparison.OrdinalIgnoreCase) ||
            query.SinceUtc is { } since && entry.AtUtc < since || query.BeforeSequence is { } before && entry.Sequence >= before) return false;
        var objects = entry.Objects.Concat(entry.Created).Concat(entry.Deleted).Concat(entry.Motions.Select(m => m.Object)).ToArray();
        return (query.BrushId is not { } brush || objects.Any(o => o.Kind == "brush" && o.Id == brush || o.BrushId == brush)) &&
            (query.EntityId is not { } entity || objects.Any(o => o.Kind == "entity" && o.Id == entity || o.EntityId == entity)) &&
            (query.SideId is not { } side || objects.Any(o => o.Kind == "side" && o.Id == side));
    }
}
