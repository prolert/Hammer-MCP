using System.Security.Cryptography;
using System.Text;
using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public sealed class MapWorksetTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("hammermcp-workset-tests-").FullName;
    private string Map => Path.Combine(_root, "map.vmf");
    private string Storage => Path.Combine(_root, "storage");
    private static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static Dictionary<string, string> Items() => new() { ["solid:10"] = Digest("first"), ["entity:20"] = Digest("second") };

    [Fact]
    public void NamedWorkingIdsAndManualNoteSurviveRestartWithoutReadingOrWritingMap()
    {
        var store = new MapWorksetStore(Storage);
        var saved = store.Put(Map, "Вчерашние браши", "Проверить шов у входа", Items());
        Assert.False(File.Exists(Map));
        var restarted = new MapWorksetStore(Storage);
        var loaded = restarted.Get(Map, "вчерашние браши");
        Assert.Equal(saved.Etag, loaded.Etag);
        Assert.Equal(Map, loaded.MapPath);
        Assert.Equal("Проверить шов у входа", loaded.Note);
        Assert.Equal(["entity:20", "solid:10"], loaded.Items.Keys.Order());
        Assert.Equal(2, Assert.Single(restarted.List(Map)).Count);
        var json = File.ReadAllText(Assert.Single(Directory.GetFiles(Storage, "*.json", SearchOption.AllDirectories)));
        Assert.DoesNotContain("first", json);
        Assert.DoesNotContain("second", json);
        Assert.DoesNotContain("KeyValues", json);
    }

    [Fact]
    public void FullPathSeparatesMapsAndNoReadCreatesStorage()
    {
        var store = new MapWorksetStore(Storage);
        Assert.Empty(store.List(Map));
        Assert.False(Directory.Exists(Storage));
        store.Put(Map, "set", "one", Items());
        var other = Path.Combine(_root, "other", "map.vmf");
        Assert.Empty(store.List(other));
        store.Put(other, "set", "two", Items());
        Assert.Equal("one", store.Get(Map, "set").Note);
        Assert.Equal("two", store.Get(other, "set").Note);
    }

    [Fact]
    public void RevalidationDistinguishesMissingChangedAndUnchangedIds()
    {
        var store = new MapWorksetStore(Storage);
        var workset = store.Put(Map, "set", "note", new Dictionary<string, string>(Items()) { ["side:30"] = Digest("third") });
        var current = new Dictionary<string, string> { ["solid:10"] = Digest("modified"), ["side:30"] = Digest("third") };
        var result = MapWorksetStore.Validate(workset, Map, current);
        Assert.Equal((3, 1, 1, 1), (result.Total, result.Missing, result.Changed, result.Unchanged));
        Assert.Equal(new MapWorksetItemStatus("entity:20", true, false), Assert.Single(result.Items, i => i.Key == "entity:20"));
        Assert.Equal(new MapWorksetItemStatus("solid:10", false, true), Assert.Single(result.Items, i => i.Key == "solid:10"));
        Assert.Throws<InvalidOperationException>(() => MapWorksetStore.Validate(workset, Path.Combine(_root, "other.vmf"), current));
    }

    [Fact]
    public void NoteOnlyEditPreservesHistoricalFingerprintsAndChecksEtag()
    {
        var store = new MapWorksetStore(Storage);
        var first = store.Put(Map, "set", "one", Items());
        var changed = new MapWorksetStore(Storage).UpdateNote(Map, "set", "two", first.Etag);
        Assert.Equal("two", changed.Note);
        Assert.Equal(first.CreatedUtc, changed.CreatedUtc);
        Assert.NotEqual(first.Etag, changed.Etag);
        Assert.Equal(first.Items.OrderBy(p => p.Key), changed.Items.OrderBy(p => p.Key));
        Assert.Throws<InvalidOperationException>(() => store.UpdateNote(Map, "set", "stale", first.Etag));
        Assert.Throws<InvalidOperationException>(() => store.Put(Map, "set", "overwrite", Items()));
        Assert.Throws<InvalidOperationException>(() => store.Remove(Map, "set", first.Etag));
        Assert.True(store.Remove(Map, "set", changed.Etag));
        Assert.Empty(store.List(Map));
    }

    [Fact]
    public void IndependentWritersPreserveDifferentNamedSets()
    {
        var first = new MapWorksetStore(Storage);
        var second = new MapWorksetStore(Storage);
        first.Put(Map, "first", "a", Items());
        second.Put(Map, "second", "b", Items());
        Assert.Equal(["second", "first"], first.List(Map).Select(s => s.Name));
    }

    [Fact]
    public void LimitsMalformedStorageAndDetachedInputsProtectWorksetIntegrity()
    {
        var store = new MapWorksetStore(Storage);
        Assert.Throws<ArgumentException>(() => store.Put("relative.vmf", "set", "", Items()));
        Assert.Throws<ArgumentException>(() => store.Put(Map, "../escape", "", Items()));
        Assert.Throws<ArgumentException>(() => store.Put(Map, "set", new string('x', 8193), Items()));
        Assert.Throws<ArgumentException>(() => store.Put(Map, "set", "", new Dictionary<string, string> { ["solid:-1"] = Digest("x") }));
        Assert.Throws<ArgumentException>(() => store.Put(Map, "set", "", new Dictionary<string, string> { ["solid:1"] = "raw data" }));
        var input = Items();
        store.Put(Map, "set", "", input);
        input["solid:10"] = Digest("mutated");
        Assert.Equal(Digest("first"), store.Get(Map, "set").Items["solid:10"]);
        var file = Assert.Single(Directory.GetFiles(Storage, "*.json", SearchOption.AllDirectories));
        File.WriteAllText(file, "{broken");
        Assert.Throws<InvalidDataException>(() => new MapWorksetStore(Storage).Get(Map, "set"));
    }

    public void Dispose() => Directory.Delete(_root, true);
}
