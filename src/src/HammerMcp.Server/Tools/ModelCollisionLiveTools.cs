using System.ComponentModel;
using System.Runtime.Versioning;
using ModelContextProtocol.Server;

namespace HammerMcp.Server.Tools;

/// <summary>Registered only for an attached native editor, never for a saved-file-only host.</summary>
[McpServerToolType]
[SupportedOSPlatform("windows")]
public sealed class AutoClipLiveTools(ModelCollisionTools tools)
{
    [McpServerTool(Name = "autoclip_live", Destructive = true, Idempotent = false)]
    [Description("Propose or add ordinary world PLAYERCLIP solids around explicit live propIds/brushIds in unsaved Hammer++. Require hammer_status.adapter.nativeWorkshop and a current scene_live revision. Uses real transformed .phy convex parts; geometry=mesh or fallback=mesh explicitly uses posed LOD0 contours. sliceHeight controls height bands, precision controls mesh welding, padding offsets side planes, maxBrushes is 1..256. Preview=true defaults to native workshop validation with no changes. Preview=false adds only the generated clips through the verified native workshop in one Undo group; source objects remain. Proposal IDs are provisional: use createdBrushIds after a native commit. No full VMF read, hash, export or disk copy/write; document checks can read saved header metadata. On mode=inspect stop and inspect the map; never repeat blindly.")]
    public object Generate(string revision, int[]? propIds = null, int[]? brushIds = null,
        string geometry = "physics", string fallback = "none", float sliceHeight = 32, float padding = 0,
        float precision = .01f, int maxBrushes = 256, bool preview = true, bool includeHidden = false,
        string? configName = null) =>
        tools.GenerateLive(revision, propIds, brushIds, geometry, fallback, sliceHeight, padding, precision,
            maxBrushes, preview, includeHidden, configName);
}
