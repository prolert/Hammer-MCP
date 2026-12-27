using System.Collections.ObjectModel;

namespace HammerMcp.Core.Maps;

/// <summary>Bounded cache for read-only queries of saved VMF files.</summary>
public sealed class SavedMapReadCache
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly int _maxEntries;
    private readonly long _maxSourceBytes;
    private long _clock;

    private readonly record struct Stamp(long Length, DateTime Written, DateTime Created)
    {
        public static Stamp Read(string path)
        {
            var file = new FileInfo(path);
            if (!file.Exists)
                throw new FileNotFoundException("Saved map not found.", path);
            return new(file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc);
        }
    }

    private sealed class Entry(Stamp stamp)
    {
        public Stamp Stamp { get; } = stamp;
        public long Used { get; set; }
        public VmfSummary? Summary { get; set; }
        public IReadOnlyList<VmfEntity>? Entities { get; set; }
    }

    public SavedMapReadCache(int maxEntries = 4, long maxSourceBytes = 256L * 1024 * 1024)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEntries, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSourceBytes, 1);
        _maxEntries = maxEntries;
        _maxSourceBytes = maxSourceBytes;
    }

    public static SavedMapReadCache Shared { get; } = new();

    /// <summary>Only saved .vmf reads are retained. Pass false for autosaves and live/export snapshots.</summary>
    public VmfSummary GetSummary(string path, bool cache = true) => Get(path, cache,
        e => e.Summary, (e, value) => e.Summary = value,
        p => { var s = VmfSummary.Read(p); return s with { Classes = Array.AsReadOnly(s.Classes.ToArray()) }; });

    /// <summary>Read-only entity data shared by list/get/find queries; other formats keep their existing readers.</summary>
    public IReadOnlyList<VmfEntity> GetEntities(string path, bool cache = true) => Get(path, cache,
        e => e.Entities, (e, value) => e.Entities = value,
        p => (IReadOnlyList<VmfEntity>)Array.AsReadOnly(MapEntities.Read(p).Select(e => e with
        {
            KeyValues = new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(e.KeyValues, StringComparer.OrdinalIgnoreCase)),
            Connections = Array.AsReadOnly(e.Connections.ToArray()),
            BrokenLines = Array.AsReadOnly(e.BrokenLines.ToArray()),
        }).ToArray()));

    private T Get<T>(string path, bool cache, Func<Entry, T?> select, Action<Entry, T> assign, Func<string, T> read) where T : class
    {
        if (!cache || !Path.GetExtension(path).Equals(".vmf", StringComparison.OrdinalIgnoreCase))
            return read(path);
        var full = Path.GetFullPath(path);
        lock (_gate)
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                Stamp before;
                try { before = Stamp.Read(full); }
                catch { _entries.Remove(full); throw; }
                if (_entries.TryGetValue(full, out var entry) && entry.Stamp == before)
                {
                    entry.Used = ++_clock;
                    if (select(entry) is { } hit)
                        return hit;
                }
                else
                {
                    _entries.Remove(full);
                    entry = new Entry(before);
                }
                var result = read(full);
                var after = Stamp.Read(full);
                if (before != after)
                {
                    _entries.Remove(full);
                    continue;
                }
                if (before.Length <= _maxSourceBytes)
                {
                    // Bound retained source sizes as well as entry count; oversized maps still read normally.
                    while (!_entries.ContainsKey(full) && _entries.Count > 0 &&
                           (_entries.Count >= _maxEntries || _entries.Values.Sum(e => e.Stamp.Length) > _maxSourceBytes - before.Length))
                        _entries.Remove(_entries.MinBy(e => e.Value.Used).Key);
                    assign(entry, result);
                    entry.Used = ++_clock;
                    _entries[full] = entry;
                }
                return result;
            }
            throw new IOException("Saved map changed while it was being read; retry the query after saving finishes.");
        }
    }
}
