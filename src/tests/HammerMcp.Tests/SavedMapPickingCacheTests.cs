using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public sealed class SavedMapPickingCacheTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("hammermcp-picking-cache").FullName;

    [Fact]
    public void ReusesOnlyTheLatestExactBindingPathAndHiddenPolicy()
    {
        var path = Map("a");
        var cache = new SavedMapPickingCache();
        var first = cache.Get(path, "editor1", false);
        Assert.Same(first, cache.Get(path, "editor1", false));
        Assert.Same(first.Picker, cache.Get(path, "editor1", false).Picker);
        var hidden = cache.Get(path, "editor1", true);
        Assert.NotSame(first, hidden);
        Assert.True(hidden.IncludeHidden);
        var rebound = cache.Get(path, "editor2", true);
        Assert.NotSame(hidden, rebound);
        cache.Get(Map("b"), "editor2", true);
        Assert.NotSame(rebound, cache.Get(path, "editor2", true));
    }

    [Fact]
    public void EqualLengthSaveAndSizeChangesInvalidateTheParsedGeometry()
    {
        var path = Map("a");
        var cache = new SavedMapPickingCache();
        var original = cache.Get(path, "editor1");
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"mapversion\" \"1\"", "\"mapversion\" \"2\""));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(5));
        var saved = cache.Get(path, "editor1");
        Assert.NotSame(original, saved);
        Assert.Equal(2, saved.MapVersion);
        Assert.Equal(original.Length, saved.Length);
        File.AppendAllText(path, "\n// appended\n");
        Assert.NotSame(saved, cache.Get(path, "editor1"));
    }

    [Fact]
    public void QueryFreshnessChecksRejectAnEntryChangedOrDeletedAfterAcquisition()
    {
        var path = Map("a");
        var cache = new SavedMapPickingCache();
        var original = cache.Get(path, "editor1");
        cache.EnsureCurrent(original);
        File.AppendAllText(path, "\n// external save\n");
        Assert.Throws<IOException>(() => cache.EnsureCurrent(original));
        var saved = cache.Get(path, "editor1");
        Assert.NotSame(original, saved);
        File.Delete(path);
        Assert.Throws<FileNotFoundException>(() => cache.Get(path, "editor1"));
        Assert.Throws<FileNotFoundException>(() => cache.EnsureCurrent(saved));
        Map("a");
        Assert.NotSame(saved, cache.Get(path, "editor1"));
    }

    [Fact]
    public void SourceAndGeometryCapsRefuseBeforeBuildingAnUnboundedPicker()
    {
        var path = Map("a");
        Assert.Throws<IOException>(() => new SavedMapPickingCache(maxSourceBytes: 1).Get(path, "editor1"));
        Assert.Throws<IOException>(() => new SavedMapPickingCache(maxTriangles: 1).Get(path, "editor1"));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SavedMapPickingCache(maxSourceBytes: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SavedMapPickingCache(maxTriangles: 0));
    }

    [Fact]
    public void InvalidSavedDataNeverFallsBackToThePreviousPicker()
    {
        var path = Map("a");
        var cache = new SavedMapPickingCache();
        var original = cache.Get(path, "editor1");
        File.WriteAllText(path, "world\n{\n");
        Assert.Throws<InvalidDataException>(() => cache.Get(path, "editor1"));
        Map("a");
        Assert.NotSame(original, cache.Get(path, "editor1"));
    }

    private string Map(string name)
    {
        string[] planes =
        [
            "(0 64 64) (64 64 64) (64 0 64)", "(0 0 0) (64 0 0) (64 64 0)",
            "(0 64 64) (0 0 64) (0 0 0)", "(64 64 0) (64 0 0) (64 0 64)",
            "(64 64 64) (0 64 64) (0 64 0)", "(64 0 0) (0 0 0) (0 0 64)",
        ];
        var path = Path.Combine(_root, name + ".vmf");
        File.WriteAllText(path, "versioninfo\n{\n\"mapversion\" \"1\"\n}\nworld\n{\n\"id\" \"1\"\n\"classname\" \"worldspawn\"\nsolid\n{\n\"id\" \"2\"\n" +
            string.Concat(planes.Select((p, i) => $"side\n{{\n\"id\" \"{20 + i}\"\n\"plane\" \"{p}\"\n\"material\" \"brick/wall\"\n}}\n")) + "}\n}\n");
        return path;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
