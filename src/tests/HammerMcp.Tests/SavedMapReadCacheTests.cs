using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public sealed class SavedMapReadCacheTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("hammermcp-read-cache").FullName;

    private string Map(string name, string target = "first")
    {
        var path = Path.Combine(_root, name + ".vmf");
        File.WriteAllText(path, $$"""
            versioninfo
            {
                "mapversion" "1"
            }
            world
            {
                "id" "1"
                "classname" "worldspawn"
            }
            entity
            {
                "id" "2"
                "classname" "info_target"
                "targetname" "{{target}}"
                "origin" "1 2 3"
            }
            """);
        return path;
    }

    [Fact]
    public void ReusesSavedReadsAndInvalidatesAfterAnEqualSizeSave()
    {
        var path = Map("map");
        var cache = new SavedMapReadCache();
        var summary = cache.GetSummary(path);
        var entities = cache.GetEntities(path);
        Assert.Same(summary, cache.GetSummary(path));
        Assert.Same(entities, cache.GetEntities(path));

        File.WriteAllText(path, File.ReadAllText(path).Replace("first", "other"));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(5));
        Assert.NotSame(summary, cache.GetSummary(path));
        Assert.Equal("other", Assert.Single(cache.GetEntities(path)).TargetName);
    }

    [Fact]
    public void BypassesSnapshotsAndNeverReturnsADeletedFileFromCache()
    {
        var path = Map("map");
        var cache = new SavedMapReadCache();
        Assert.NotSame(cache.GetEntities(path, cache: false), cache.GetEntities(path, cache: false));
        cache.GetSummary(path);
        File.Delete(path);
        Assert.Throws<FileNotFoundException>(() => cache.GetSummary(path));
    }

    [Fact]
    public void EvictsLeastRecentlyUsedMapsAndDoesNotRetainOversizedMaps()
    {
        var a = Map("a");
        var b = Map("b");
        var c = Map("c");
        var cache = new SavedMapReadCache(maxEntries: 2);
        var first = cache.GetEntities(a);
        var second = cache.GetEntities(b);
        Assert.Same(first, cache.GetEntities(a));
        cache.GetEntities(c);
        Assert.NotSame(second, cache.GetEntities(b));

        var tiny = new SavedMapReadCache(maxSourceBytes: 1);
        Assert.NotSame(tiny.GetEntities(a), tiny.GetEntities(a));
    }

    [Fact]
    public void BatchPreservesOrderReportsMissingIdsAndFiltersKeysCaseInsensitively()
    {
        var entities = new SavedMapReadCache().GetEntities(Map("map"));
        var batch = MapEntityBatch.Find(entities, [99, 2, 2], ["TARGETNAME", "absent"]);
        Assert.Equal([99], batch.MissingIds);
        var entity = Assert.Single(batch.Entities);
        Assert.Equal(2, entity.Id);
        Assert.Equal("first", Assert.Single(entity.KeyValues).Value);
        Assert.Equal(4, Assert.Single(entities).KeyValues.Count);
        Assert.Throws<ArgumentException>(() => MapEntityBatch.Find(entities, []));
        Assert.Throws<ArgumentException>(() => MapEntityBatch.Find(entities, Enumerable.Range(1, 1001).ToArray()));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
