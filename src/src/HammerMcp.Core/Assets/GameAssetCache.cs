namespace HammerMcp.Core.Assets;

/// <summary>One game's resolver, reused until configuration, mount folders or directory VPKs change.</summary>
public sealed class GameAssetCache
{
    private readonly Lock _gate = new();
    private string? _identity;
    private AssetResolver? _resolver;
    private Dictionary<string, Stamp> _dependencies = new(StringComparer.OrdinalIgnoreCase);

    private readonly record struct Stamp(bool Exists, bool Directory, long Length, DateTime Written)
    {
        public static Stamp Read(string path)
        {
            if (System.IO.Directory.Exists(path))
                return new(true, true, 0, System.IO.Directory.GetLastWriteTimeUtc(path));
            var file = new FileInfo(path);
            return file.Exists ? new(true, false, file.Length, file.LastWriteTimeUtc) : default;
        }
    }

    /// <summary>Only metadata is checked on cache hits. The loader (including Steam discovery) runs only on rebuild.</summary>
    public AssetResolver Get(string gameinfo, string? engineRoot = null, Func<GameInfo>? load = null)
    {
        var full = Path.GetFullPath(gameinfo);
        var gameDir = Path.GetDirectoryName(full)!;
        var root = engineRoot ?? Path.GetDirectoryName(gameDir) ?? gameDir;
        var identity = $"{full}|{Path.GetFullPath(root)}";
        lock (_gate)
        {
            if (_resolver is not null && _identity == identity && _dependencies.All(d => Stamp.Read(d.Key) == d.Value))
                return _resolver;
            var info = load is null ? GameInfo.Load(full, root) : load();
            var resolver = new AssetResolver(info);
            var watch = new List<string> { full, Path.Combine(gameDir, "cfg", "mount.cfg") };
            watch.AddRange(info.SearchPaths.Where(s => s.IsGame).SelectMany(s => s.Locations));
            watch.AddRange(info.ConfiguredMounts);
            watch.AddRange(resolver.Folders);
            watch.AddRange(resolver.Vpks); // x.vpk search paths can resolve to the actual x_dir.vpk file.
            // A new child of custom/* or a new *_dir.vpk must invalidate the resolver without enumerating each request.
            foreach (var search in info.SearchPaths.Where(s => s.IsGame && s.Value.TrimEnd().EndsWith('*')))
            {
                watch.AddRange(GameInfo.Resolve(search.Value.TrimEnd()[..^1], gameDir, root));
                watch.AddRange(search.Locations.Select(Path.GetDirectoryName).OfType<string>());
            }
            _dependencies = watch.Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(p => p, Stamp.Read, StringComparer.OrdinalIgnoreCase);
            _identity = identity;
            _resolver = resolver;
            return resolver;
        }
    }
}
