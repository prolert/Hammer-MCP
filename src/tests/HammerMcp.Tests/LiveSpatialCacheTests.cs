using System.Numerics;
using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public sealed class LiveSpatialCacheTests
{
    [Fact]
    public void BackgroundChangesWarmNewGeometryAndKeepExplicitHistoricalReuse()
    {
        var cache = new LiveSpatialCache();
        int builds = 0;
        SpatialIndex Build(Vector3 offset)
        {
            builds++;
            return SpatialIndex.FromPicker(SpatialIndexTests.Picker(SpatialIndexTests.Brush(2, offset)));
        }
        var first = cache.Observe("doc", "1", false, () => Build(Vector3.Zero));
        var warmed = cache.Warm("doc", "2", false, () => Build(new(256, 0, 0)));
        Assert.Equal(2, builds);
        Assert.Same(first, cache.Reuse(first.Revision, false));
        Assert.Single(first.Index.QueryBox(new(8), new(16)).Matches);
        Assert.Empty(warmed.Index.QueryBox(new(8), new(16)).Matches);
        var current = cache.Observe("doc", "2", false, () => throw new Exception("must use the warmed BVH"));
        Assert.Same(warmed.Index, current.Index);
        Assert.NotEqual(first.Revision, current.Revision);
        Assert.Throws<InvalidOperationException>(() => cache.Reuse(first.Revision, false));
        Assert.Equal(2, builds);
    }

    [Fact]
    public void ScopeAndVisibilityChangesNeverAdoptAnotherDocumentsWarmIndex()
    {
        var cache = new LiveSpatialCache();
        SpatialIndex Build() => SpatialIndex.FromPicker(SpatialIndexTests.Picker(SpatialIndexTests.Brush(2, Vector3.Zero)));
        var first = cache.Observe("pid1:doc1", "1", false, Build);
        var other = cache.Warm("pid2:doc1", "1", false, Build);
        var hidden = cache.Observe("pid1:doc1", "1", true, Build);
        Assert.NotSame(other.Index, hidden.Index);
        Assert.Throws<InvalidOperationException>(() => cache.Reuse(first.Revision, false));
        cache.Invalidate();
        Assert.Throws<InvalidOperationException>(() => cache.Reuse(hidden.Revision, true));
    }

    [Fact]
    public void BackgroundBuildFailureKeepsTheExplicitlyRetainedSnapshot()
    {
        var cache = new LiveSpatialCache();
        var first = cache.Observe("doc", "one", false, () => SpatialIndex.FromPicker(SpatialIndexTests.Picker(SpatialIndexTests.Brush(2, Vector3.Zero))));
        Assert.Throws<IOException>(() => cache.Warm("doc", "two", false, () => throw new IOException("native frame failed")));
        Assert.Same(first, cache.Reuse(first.Revision, false));
        Assert.Single(first.Index.QueryRadius(new(16), 1).Matches);
    }
}
