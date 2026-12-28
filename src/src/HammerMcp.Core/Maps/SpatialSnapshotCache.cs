namespace HammerMcp.Core.Maps;

/// <summary>One immutable BVH snapshot. Reuse never implies that the editor or saved file was checked.</summary>
public sealed class SpatialSnapshotCache
{
    public sealed record Entry(string Revision, string Binding, string SourceRevision, bool IncludeHidden, SpatialIndex Index);
    private readonly Lock _gate = new();
    private Entry? _entry;

    public Entry Get(string binding, string sourceRevision, bool includeHidden, Func<SpatialIndex> build)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(binding);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceRevision);
        ArgumentNullException.ThrowIfNull(build);
        lock (_gate)
        {
            if (_entry is { } current && current.Binding == binding && current.SourceRevision == sourceRevision && current.IncludeHidden == includeHidden)
                return current;
            _entry = null;
            var index = build();
            return _entry = new(Guid.NewGuid().ToString("N"), binding, sourceRevision, includeHidden, index);
        }
    }

    /// <summary>Caller explicitly opts into querying this retained historical snapshot without source synchronization.</summary>
    public Entry Reuse(string revision, bool includeHidden)
    {
        lock (_gate)
            return _entry is { } current && current.Revision == revision && current.IncludeHidden == includeHidden ? current :
                throw new InvalidOperationException("Spatial revision is absent, replaced or has a different includeHidden policy; synchronize a new query.");
    }

    public void Invalidate() { lock (_gate) _entry = null; }
}
