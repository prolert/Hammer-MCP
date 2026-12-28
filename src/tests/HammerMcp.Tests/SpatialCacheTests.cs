using System.Numerics;
using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public sealed class SpatialCacheTests
{
    [Fact]
    public void ReuseIsExplicitAndChecksTokenAndVisibilityWithoutCallingLoader()
    {
        var cache = new SpatialSnapshotCache();
        var first = cache.Get("doc1", "native1", false, Build);
        Assert.Same(first, cache.Get("doc1", "native1", false, () => throw new Exception("must use revision cache")));
        Assert.Same(first, cache.Reuse(first.Revision, false));
        Assert.Throws<InvalidOperationException>(() => cache.Reuse(first.Revision, true));
        var second = cache.Get("doc2", "native1", false, Build);
        Assert.NotEqual(first.Revision, second.Revision);
        Assert.Throws<InvalidOperationException>(() => cache.Reuse(first.Revision, false));
        var third = cache.Get("doc2", "native2", false, Build);
        Assert.NotSame(second.Index, third.Index);
        Assert.Throws<InvalidOperationException>(() => cache.Reuse(second.Revision, false));
    }

    [Fact]
    public void FailedRebuildCannotReturnPreviouslyVerifiedGeometry()
    {
        var cache = new SpatialSnapshotCache(); var before = cache.Get("doc1", "1", false, Build);
        Assert.Throws<IOException>(() => cache.Get("doc1", "2", false, () => throw new IOException("changed")));
        Assert.Throws<InvalidOperationException>(() => cache.Reuse(before.Revision, false));
    }

    private static SpatialIndex Build() => SpatialIndex.FromPicker(SpatialIndexTests.Picker(SpatialIndexTests.Brush(2, Vector3.Zero)));
}
