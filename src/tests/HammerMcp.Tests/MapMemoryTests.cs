using System.Numerics;
using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public sealed class MapMemoryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("hammermcp-memory-tests-").FullName;
    private string Map => Path.Combine(_root, "map.vmf");
    private string Storage => Path.Combine(_root, "memory");

    private void Write(string name = "first", int x = 10) => File.WriteAllText(Map, $$"""
        world { "id" "1" "classname" "worldspawn" }
        entity { "id" "2" "classname" "info_target" "targetname" "{{name}}" "origin" "{{x}} 20 30" editor { "visgroupid" "7" } }
        entity { "id" "3" "classname" "light" "origin" "500 0 0" }
        """);

    [Fact]
    public void ScanTracksIdDeltasSpatialQueriesLayersAndObjectHistory()
    {
        Write();
        var store = new MapMemoryStore(Storage);
        var first = store.Scan(Map);
        Assert.False(Directory.Exists(Storage));
        Assert.Equal(3, first.Objects.Count);
        Assert.Single(MapMemoryIndex.Query(first.Objects, new Vector3(10, 20, 30), 1));
        Assert.Single(MapMemoryIndex.Query(first.Objects, layer: "visgroup:7"));
        Write("other", 11);
        var second = store.Scan(Map);
        Assert.True(second.ExternalChange);
        Assert.Equal(["entity:2"], second.Changed);
        Assert.Contains(store.History(Map, "entity:2"), h => h.Change == "changed");
    }

    [Fact]
    public void ExplicitPersistenceRestoresIndexRegionsNotesAndIntentionalIntersections()
    {
        Write();
        var store = new MapMemoryStore(Storage);
        var scanned = store.Scan(Map, persist: true);
        store.SetRegion(Map, "Entrance", [0, 0, 0], [100, 100, 100], "keep", scanned.Revision);
        store.SetNote(Map, "Overlap", "intentional", ["entity:2", "entity:3"], null, true, scanned.Revision);
        var restarted = new MapMemoryStore(Storage);
        Assert.Equal(scanned.Revision, restarted.Current(Map).Revision);
        Assert.Equal("Entrance", Assert.Single(restarted.Memory(Map).Regions).Name);
        Assert.True(Assert.Single(restarted.Memory(Map).Notes).IntentionalIntersection);
        Assert.Equal(3, restarted.Current(Map).Objects.Count);
        Assert.False(Directory.Exists(Path.Combine(_root, "generated")));
    }

    [Fact]
    public void RefusesStaleWritesAndDetectsContentChangesWithPreservedFileMetadata()
    {
        Write();
        var store = new MapMemoryStore(Storage);
        var scan = store.Scan(Map, persist: true);
        var written = File.GetLastWriteTimeUtc(Map);
        Write("other");
        File.SetLastWriteTimeUtc(Map, written);
        Assert.True(store.IsStale(Map));
        Assert.Throws<InvalidOperationException>(() => store.SetNote(Map, "note", "text", [], null, false, scan.Revision));
        Assert.Empty(new MapMemoryStore(Storage).Memory(Map).Notes);
    }

    [Fact]
    public void RejectsUnsafeNamesOversizedNotesAndConcurrentMemoryOverwrites()
    {
        Write();
        var store = new MapMemoryStore(Storage);
        var scan = store.Scan(Map, persist: true);
        var other = new MapMemoryStore(Storage);
        other.Current(Map);
        Assert.Throws<ArgumentException>(() => store.SetNote(Map, "../escape", "text", [], null, false, scan.Revision));
        Assert.Throws<ArgumentException>(() => store.SetNote(Map, "note", new string('x', 16385), [], null, false, scan.Revision));
        store.SetNote(Map, "one", "first", [], null, false, scan.Revision);
        Assert.Throws<InvalidOperationException>(() => other.SetNote(Map, "two", "second", [], null, false, scan.Revision));
        Assert.Equal("one", Assert.Single(new MapMemoryStore(Storage).Memory(Map).Notes).Name);
    }

    [Fact]
    public void SpatialTreeKeepsExactSphereBoundaryAndVerticalLayerFilters()
    {
        var objects = Enumerable.Range(1, 10000).Select(i => new MapMemoryObject($"entity:{i}", i, "entity", null,
            "info_target", null, null, false, [i * 10, 0, 20], [i * 10, 0, 20], "digest")).ToArray();
        Assert.Equal(5000, Assert.Single(MapMemoryIndex.Query(objects, new Vector3(50000, 0, 20), 0)).Id);
        Assert.Equal([4999, 5000, 5001], MapMemoryIndex.Query(objects, new Vector3(50000, 0, 20), 10).Select(o => o.Id));
        Assert.Empty(MapMemoryIndex.Query(objects, new Vector3(50000, 0, 20), 10, minZ: 21));
        Assert.Equal(5001, Assert.Single(MapMemoryIndex.Query(objects, new Vector3(50000, 0, 20), 10, id: 5001)).Id);
        Assert.Equal(5000, Assert.Single(MapMemoryIndex.Query(objects, new Vector3(50000, 0, 20), 0)).Id);
    }

    [Fact]
    public void IsolatesDifferentMapsAndRefusesOversizedSourcesAndDamagedMemory()
    {
        Write();
        var store = new MapMemoryStore(Storage);
        store.Scan(Map, persist: true);
        var statePath = Directory.GetFiles(Storage, "state.json", SearchOption.AllDirectories).Single();
        Assert.Equal(64, Path.GetFileName(Path.GetDirectoryName(statePath))!.Length);
        var otherMap = Path.Combine(_root, "other.vmf");
        File.Copy(Map, otherMap);
        new MapMemoryStore(Storage).Scan(otherMap, persist: true);
        Assert.Equal(2, Directory.GetDirectories(Storage).Length);
        File.WriteAllText(statePath, "{broken}");
        Assert.Throws<InvalidDataException>(() => new MapMemoryStore(Storage).Current(Map));
        using (var stream = new FileStream(Map, FileMode.Open, FileAccess.Write)) stream.SetLength(MapMemoryIndex.MaxSourceBytes + 1);
        Assert.Throws<IOException>(() => MapMemoryIndex.Scan(Map));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
