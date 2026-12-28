using HammerMcp.Core.Assets;
using HammerMcp.Core.Maps;

namespace HammerMcp.Server
{
    // The native editor and saved-file boundary are the only doubles. Geometry and tool code are real.
    public sealed class HammerTarget
    {
        public sealed class AgentControl { public bool Paused { get; set; } }
        public AgentControl Control { get; } = new();
        public EditorState? Editor { get; set; }
        public sealed class AdapterState { public bool Connected { get; init; } = true; public bool CanUseScene { get; init; } = true; }
        public AdapterState? Adapter { get; init; }
        internal HammerMcp.Server.Tools.ModelPickProjections Projections { get; } = new();
        public string? SavedVmf => throw new InvalidOperationException("Live queries must not resolve a saved VMF.");
        public EditorState? Current() => Editor ?? throw new InvalidOperationException("ReadWorld must bind the native scene directly.");
        public sealed record EditorState(int ProcessId, string? OpenMapPath, nint Document);
    }
    public sealed class GameData
    {
        public sealed record Config;
        public sealed record Selection(Config? Active);
        public AssetResolver? Resolver { get; init; }
        public Selection Select(string? name) => new(Resolver == null ? null : new Config());
        public AssetResolver? Assets(Config config) => Resolver;
    }
}

namespace HammerMcp.Server.Tools
{
    internal sealed record WorldRead(string Path, int? SavedVersion, string Revision, ModelCollisionScene Scene);
    internal sealed record ModelCollisionScene(IReadOnlyDictionary<int, VmfBrush> Brushes, IReadOnlyDictionary<int, VmfEntity> Entities);
    internal sealed class ModelPickProjections
    {
        internal string Id { get; init; } = "projection-r1";
        internal HammerMcp.Server.HammerTarget.EditorState Editor { get; set; } = null!;
        internal EditorProjection Value { get; set; } = null!;
        internal EditorProjection Resolve(string id, int pid, long started, nint document, string path)
        {
            using var process = System.Diagnostics.Process.GetProcessById(Editor.ProcessId);
            if (id != Id || pid != Editor.ProcessId || document != Editor.Document ||
                started != process.StartTime.ToUniversalTime().Ticks || !string.Equals(path, Editor.OpenMapPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Unknown projection or another document.");
            return Value;
        }
    }
    public sealed record WorkshopResult(bool Ok, string Mode, string Message, string? Revision = null,
        int[]? EditedBrushes = null, int[]? RemovedBrushes = null, int[]? EditedEntities = null,
        int NewBrushCount = 0, int[]? CreatedBrushIds = null, int UndoSteps = 0, bool? Minimized = null,
        double? UiMs = null, int? PayloadBytes = null, string? Warning = null);
    public sealed class TerrainTools
    {
        internal WorldRead Frame { get; init; } = null!;
        internal WorldRead? NextFrame { get; init; }
        internal int Reads { get; private set; }
        internal VmfBrush[]? AppliedSolids { get; private set; }
        internal int ApplyCalls { get; private set; }
        internal WorkshopResult? ApplyResult { get; init; }
        internal WorldRead ReadWorld(string? path = null) { Reads++; return Reads > 1 ? NextFrame ?? Frame : Frame; }
        internal MapPicking LivePicker(WorldRead frame, bool includeHidden) =>
            MapPicking.Create(new VmfBrushSnapshot(1, frame.Scene.Brushes.Values.ToArray()), includeHidden);
        internal WorkshopResult ApplySolids(string revision, IReadOnlyList<VmfBrush> solids, bool preview, string operation)
        {
            ApplyCalls++;
            if (revision != Frame.Revision || string.IsNullOrWhiteSpace(operation))
                throw new InvalidOperationException("Wrong native workshop revision or operation.");
            if (solids.Any(b => b.EntityId != null || b.Hidden || b.Faces.Any(f => f.HasDisplacement)))
                throw new InvalidOperationException("Only generated ordinary world solids are supported.");
            foreach (var solid in solids) _ = ModelCollisionGeometry.FromBrush(solid);
            AppliedSolids = solids.ToArray();
            return ApplyResult ?? new(true, preview ? "preview" : "native", preview ? "Planned, no changes." : "Applied and verified.",
                preview ? revision : "native-r2", NewBrushCount: solids.Count,
                CreatedBrushIds: preview ? null : Enumerable.Range(10000, solids.Count).ToArray(), UndoSteps: preview ? 0 : 1);
        }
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
        public bool Idempotent { get; set; }
        public bool OpenWorld { get; set; }
    }
}

namespace HammerMcp.Shell
{
    public sealed class HammerBrushWindow(HammerMcp.Server.HammerTarget.EditorState editor)
    {
        public nint Document => editor.Document;
    }
}
