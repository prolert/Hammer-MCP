using System.ComponentModel;
using System.Runtime.Versioning;
using ModelContextProtocol.Server;

namespace HammerMcp.Server.Tools;

[McpServerToolType]
[SupportedOSPlatform("windows")]
public sealed class AdapterRefreshTools(HammerTarget target)
{
    [McpServerTool(Name = "adapter_refresh", Destructive = false)]
    [Description("Only on the user's explicit request, refresh this server's currently owned Hammer++ adapter in the SAME editor without reopening or saving its map. Requires Auto mode, userRequested=true, no pending approvals or other active tools. Uses native unload -> explicit bye -> pipe disappearance -> existing policy-checked loader -> new Hello with matching PID/build/editor SHA. Never takes or disconnects another server's busy connection, force-unloads a stuck module, changes process policy, or follows a replacement PID. expectedVersion optionally requires an exact new Hello version; equal old/new versions are permitted only after a genuinely new load. Deploy the new native adapter beside the running server first. Returns the failed stage if safe refresh cannot complete. Refreshing adapter code does not replace the running MCP server executable.")]
    public async Task<object> Refresh(bool userRequested = false, string? expectedVersion = null, CancellationToken cancellationToken = default)
    {
        if (target.Adapter is not { } link) return new { ok = false, stage = "preflight", message = "This host has no adapter link." };
        var result = await link.RefreshAsync(userRequested, expectedVersion, cancellationToken);
        return new { result.Ok, result.Stage, result.Message, result.UnloadAccepted, result.Before, result.After,
            hello = link.Hello, mapReopened = false, serverRestarted = false };
    }
}
