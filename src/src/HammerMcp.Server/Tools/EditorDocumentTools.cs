using System.ComponentModel;
using System.Runtime.Versioning;
using HammerMcp.Shell;
using ModelContextProtocol.Server;

namespace HammerMcp.Server.Tools;

[McpServerToolType]
[SupportedOSPlatform("windows")]
public sealed class EditorDocumentTools(HammerTarget target)
{
    private readonly HammerEditorDocuments _documents = new(() => target.Current());
    private readonly SemaphoreSlim _gate = new(1, 1);

    [McpServerTool(Name = "editor_document", ReadOnly = false, Destructive = false, OpenWorld = false)]
    [Description("Inspect Source 1 Hammer++ MDI tabs (default action=inspect), activate an already-open VMF by exact full path (action=activate), or open one explicit existing .vmf through the normal File Open dialog (action=open). No close/save, global input, clipboard, WM_DROPFILES, restore or SetForeground/SetFocus calls. Requires the currently attached PID; works without an injected adapter or Shell channel. Ambiguous/bare filenames are never guessed. Preexisting user dialogs block mutations and remain untouched. activate verifies the active document and refreshes only its local 3D view context. open activates an existing exact match; otherwise it dispatches File Open ONCE, confirms only its recognized English/Russian normal dialog with the exact path, and verifies a new active tab plus preservation of all original tabs/modified markers. By default open requires Hammer already foreground and non-minimized. allowDialog=true explicitly permits normal File Open while background/minimized; Windows/the editor may activate its dialog, and foregroundChanged reports the observed result. No automatic retries or dismissal of unexpected/load/error dialogs. A timeout or cancellation can leave our dialog/load pending: inspect the editor before any next action. timeoutMs=500..30000. Actual Win32/dialog behavior depends on Hammer++ UI version; no adapter/client ABI dependency.")]
    public async Task<object> DocumentAsync(string action = "inspect", string? path = null, bool allowDialog = false,
        int timeoutMs = 15000, CancellationToken cancellationToken = default)
    {
        if (action is not ("inspect" or "activate" or "open")) return new { ok = false, error = "action must be inspect, activate or open." };
        if (timeoutMs is < 500 or > 30000) return new { ok = false, error = "timeoutMs must be 500..30000." };
        if (!await _gate.WaitAsync(0, cancellationToken)) return new { ok = false, error = "An editor_document request is already in progress." };
        try
        {
            if (target.SavedVmf != null) throw new InvalidOperationException("editor_document requires a selected running editor PID; --vmf has no MDI tabs.");
            cancellationToken.ThrowIfCancellationRequested();
            if (action == "inspect")
                return new { ok = true, action, snapshot = _documents.Inspect(), openCommandPending = _documents.OpenCommandPending,
                    adapterRequired = false, shellChannelRequired = false };
            if (target.Control.Paused) throw new InvalidOperationException("The user paused the agent.");
            if (target.ActiveOperations > 1 || target.Changes.Busy || target.Changes.AskUser) throw new InvalidOperationException("Another editor operation is active; no document command was dispatched.");
            path = EditorDocumentContract.NormalizePath(path ?? throw new ArgumentException("Supply the exact full .vmf path."));
            using var camera = target.TryUseCamera();
            if (camera == null) throw new InvalidOperationException("Another tool is using the editor camera; no document command was dispatched.");
            var result = action == "activate" ? _documents.Activate(path) : await _documents.OpenAsync(path, allowDialog, timeoutMs, cancellationToken);
            return new { ok = true, action = result.Action, path, result.CommandDispatched, result.ForegroundChanged,
                before = result.Before, after = result.After, allowDialog, adapterRequired = false, shellChannelRequired = false };
        }
        catch (Exception e) when (e is ArgumentException or IOException or InvalidOperationException or UnauthorizedAccessException or
            TimeoutException or System.ComponentModel.Win32Exception or OverflowException or NotSupportedException)
        {
            return new { ok = false, error = e.Message, automaticRetry = false, openCommandPending = _documents.OpenCommandPending,
                note = "No close/save/cancel/restore command was sent. A dispatched Open may still be pending; inspect before continuing." };
        }
        finally { _gate.Release(); }
    }
}
