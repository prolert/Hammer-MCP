using HammerMcp.Core.Assets;

namespace HammerMcp.Tests;

public sealed class GameAssetCacheTests
{
    [Fact]
    public void ReusesMountsAndReloadsWhenMountConfigOrMountedDirectoryChanges()
    {
        var root = Directory.CreateTempSubdirectory("hammermcp-mount-cache").FullName;
        try
        {
            var game = Directory.CreateDirectory(Path.Combine(root, "garrysmod")).FullName;
            Directory.CreateDirectory(Path.Combine(game, "cfg"));
            var first = Directory.CreateDirectory(Path.Combine(root, "first")).FullName;
            var second = Directory.CreateDirectory(Path.Combine(root, "second")).FullName;
            var gameinfo = Path.Combine(game, "gameinfo.txt");
            File.WriteAllText(gameinfo, """
                "GameInfo" { "FileSystem" { "SteamAppId" "4000" "SearchPaths" { "game" "|gameinfo_path|." } } }
                """);
            var cfg = Path.Combine(game, "cfg", "mount.cfg");
            File.WriteAllText(cfg, $"\"mountcfg\" {{ \"ep2\" \"{first.Replace('\\', '/')}\" }}");
            var cache = new GameAssetCache();
            var a = cache.Get(gameinfo, root);
            Assert.Same(a, cache.Get(gameinfo, root));
            Assert.Contains(first, a.Folders);

            File.WriteAllText(cfg, $"\"mountcfg\" {{ \"ep2\" \"{second.Replace('\\', '/')}\" }}");
            File.SetLastWriteTimeUtc(cfg, DateTime.UtcNow.AddSeconds(5));
            var b = cache.Get(gameinfo, root);
            Assert.NotSame(a, b);
            Assert.Contains(second, b.Folders);
            Assert.DoesNotContain(first, b.Folders);

            Directory.SetLastWriteTimeUtc(second, DateTime.UtcNow.AddSeconds(10));
            Assert.NotSame(b, cache.Get(gameinfo, root));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
