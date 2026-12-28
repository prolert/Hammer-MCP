using HammerMcp.Core.Maps;

namespace HammerMcp.Server.Tools;

public sealed partial class TerrainTools
{
    private readonly LiveSpatialCache _spatialCache = new();
    private WorldRead? _spatialObservation;
    private (Binding Bound, LiveScene Scene, NativeTerrain Grids, string Key)? _spatialIdentity;

    internal SpatialSnapshotCache.Entry LiveSpatial(WorldRead frame, bool includeHidden)
    {
        lock (Gate)
        {
            var binding = SpatialBinding(frame);
            var snapshot = _spatialCache.Observe(binding, frame.Revision, includeHidden,
                () => SpatialIndex.FromPicker(LivePicker(frame, includeHidden), frame.Scene.Entities.Values.ToArray(), includeHidden));
            _spatialObservation = frame;
            return snapshot;
        }
    }

    internal SpatialSnapshotCache.Entry WarmSpatial(WorldRead frame, bool includeHidden, out bool rebuilt)
    {
        lock (Gate)
        {
            var binding = SpatialBinding(frame);
            bool built = false;
            var snapshot = _spatialCache.Warm(binding, frame.Revision, includeHidden, () =>
            {
                built = true;
                return SpatialIndex.FromPicker(LivePicker(frame, includeHidden), frame.Scene.Entities.Values.ToArray(), includeHidden);
            });
            rebuilt = built;
            return snapshot;
        }
    }

    private string SpatialBinding(WorldRead frame)
    {
        if (_world is not { } current || !ReferenceEquals(current.Read, frame))
            throw new InvalidOperationException("The live scene observation was replaced; synchronize a new spatial query.");
        var bound = current.Bound;
        if (_spatialIdentity is not { } identity || identity.Bound != bound || !ReferenceEquals(identity.Scene, frame.Scene) ||
            !ReferenceEquals(identity.Grids.Faces, frame.Grids.Faces))
            _spatialIdentity = (bound, frame.Scene, frame.Grids, Guid.NewGuid().ToString("N"));
        return _spatialIdentity.Value.Key;
    }

    internal (SpatialSnapshotCache.Entry Snapshot, WorldRead Frame) ReuseSpatial(string revision, bool includeHidden)
    {
        lock (Gate)
            return (_spatialCache.Reuse(revision, includeHidden), _spatialObservation ?? throw new InvalidOperationException("No retained live spatial observation."));
    }
    internal void InvalidateSpatial() { lock (Gate) { _spatialCache.Invalidate(); _spatialObservation = null; _spatialIdentity = null; } }
}
