using HammerMcp.Core.Maps;

namespace HammerMcp.Server.Tools;

// Only the native read boundary is simulated. The production SpatialLive partial and BVHs run unchanged.
internal sealed record WorldRead(string Path, int? SavedVersion, NativeTerrain Grids, LiveScene Scene)
{
    internal string Revision => Scene.Revision + "/" + Grids.Revision;
}

public sealed partial class TerrainTools
{
    private sealed record Binding(int Pid, long Started, nint Window, string Path);
    private readonly object Gate = new();
    private (Binding Bound, WorldRead Read)? _world;
    internal int PickerBuilds { get; private set; }
    internal void NativeFrame(WorldRead frame, int pid=1, long started=2, nint document=3) =>
        _world=(new(pid,started,document,frame.Path),frame);
    internal MapPicking LivePicker(WorldRead frame, bool includeHidden)
    {
        PickerBuilds++;
        return MapPicking.FromLive(frame.Scene,frame.Grids,includeHidden);
    }
}
