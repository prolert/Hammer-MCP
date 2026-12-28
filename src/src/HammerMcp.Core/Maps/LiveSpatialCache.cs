namespace HammerMcp.Core.Maps;

/// <summary>Background BVH preparation and explicitly retained foreground snapshots have independent lifetimes.</summary>
public sealed class LiveSpatialCache
{
    private readonly SpatialSnapshotCache _warm = new();
    private readonly SpatialSnapshotCache _observed = new();

    public SpatialSnapshotCache.Entry Warm(string binding, string sourceRevision, bool includeHidden, Func<SpatialIndex> build,
        bool prepareRays = true)
    {
        var warmed = _warm.Get(binding, sourceRevision, includeHidden, build);
        if (prepareRays) warmed.Index.PrepareRayIndex();
        return warmed;
    }

    public SpatialSnapshotCache.Entry Observe(string binding, string sourceRevision, bool includeHidden, Func<SpatialIndex> build)
    {
        var warmed = Warm(binding, sourceRevision, includeHidden, build, prepareRays: false);
        return _observed.Get(binding, sourceRevision, includeHidden, () => warmed.Index);
    }

    public SpatialSnapshotCache.Entry Reuse(string revision, bool includeHidden) => _observed.Reuse(revision, includeHidden);
    public void Invalidate() { _warm.Invalidate(); _observed.Invalidate(); }
}
