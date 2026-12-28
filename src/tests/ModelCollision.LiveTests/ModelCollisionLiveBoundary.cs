using HammerMcp.Core.Assets;
using HammerMcp.Core.Maps;

namespace HammerMcp.Server
{
    // The native editor and saved-file boundary are the only doubles. Geometry and tool code are real.
    public sealed class HammerTarget
    {
        public sealed class AgentControl { public bool Paused { get; set; } }
        public AgentControl Control { get; } = new();
        public string? SavedVmf => throw new InvalidOperationException("Live queries must not resolve a saved VMF.");
        public EditorState? Current() => throw new InvalidOperationException("ReadWorld must bind the native scene directly.");
        public sealed record EditorState(string? OpenMapPath);
    }
    public sealed class GameData
    {
        public sealed record Config;
        public sealed record Selection(Config? Active);
        public Selection Select(string? name) => new(null);
        public AssetResolver? Assets(Config config) => null;
    }
}

namespace HammerMcp.Server.Tools
{
    internal sealed record WorldRead(string Path, int? SavedVersion, string Revision, ModelCollisionScene Scene);
    internal sealed record ModelCollisionScene(IReadOnlyDictionary<int, VmfBrush> Brushes, IReadOnlyDictionary<int, VmfEntity> Entities);
    public sealed class TerrainTools
    {
        internal WorldRead Frame { get; init; } = null!;
        internal int Reads { get; private set; }
        internal WorldRead ReadWorld(string? path = null) { Reads++; return Frame; }
    }
    internal static class WorkshopFile
    {
        internal static object Run(HammerMcp.Server.HammerTarget target, bool preview, string? outputPath,
            Func<string, (string Text, object Report)> transform, string? expectedHash = null) =>
            throw new InvalidOperationException("Saved VMF reading/hashing must not run for native live requests.");
    }
}

namespace ModelContextProtocol.Server
{
    [AttributeUsage(AttributeTargets.Class)]
    internal sealed class McpServerToolTypeAttribute : Attribute;
    [AttributeUsage(AttributeTargets.Method)]
    internal sealed class McpServerToolAttribute : Attribute
    {
        public string Name { get; set; } = "";
        public bool ReadOnly { get; set; }
        public bool Destructive { get; set; }
    }
}
