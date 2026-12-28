using System.ComponentModel;
using System.Runtime.Versioning;
using ModelContextProtocol.Server;

namespace HammerMcp.Server.Tools;

[McpServerToolType]
[SupportedOSPlatform("windows")]
public sealed class EditorSessionTools(CliConnection connection)
{
    [McpServerTool(Name = "editor_session", Destructive = false, Idempotent = false)]
    [Description("Local CLI --stdio --auto only. List running Source 1 editors. To select an already open VMF pass action=select with pid, exact started string and full expectedMap from list. This switches the MCP target without closing or restoring windows. With explicit user permission, remember=true stores this installation and VMF path for future --auto starts from this CLI folder. A missing or ambiguous map will wait. For an inactive remembered tab use action=locate with pid, started and expectedMap as listed (omit a null map), then editor_document to inspect/activate the remembered path. Locate neither loads a file nor changes the preference. action=forget removes the startup preference, preserving the current session. Recheck hammer_status before editing. No launch, save or file reopening.")]
    public Task<object> Session(string action = "list", int? pid = null, string? started = null,
        string? expectedMap = null, bool remember = false, CancellationToken cancellationToken = default) =>
        connection.SessionsAsync(action, pid, started, expectedMap, remember, cancellationToken);
}
