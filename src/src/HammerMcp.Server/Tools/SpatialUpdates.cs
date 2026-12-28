using System.ComponentModel;
using System.Diagnostics;
using HammerMcp.Core.Maps;
using HammerMcp.Shell;
using ModelContextProtocol.Server;

namespace HammerMcp.Server.Tools;

public sealed partial class SpatialTools
{
    private readonly SemaphoreSlim _updatesGate = new(1, 1);
    private SpatialRefreshMonitor? _updates;

    [McpServerTool(Name = "spatial_updates", Destructive = false, OpenWorld = false)]
    [Description("Manage background native spatial index updates for manual Hammer++ edits. action=status (default) reports the observer; start pins the current PID, process start time, MDI tab and full VMF path; stop awaits the in-flight read and disables polling. intervalMs=100..5000 (default500), includeHidden fixes the warm index policy. While started, the worker observes native scene/terrain deltas and prepares a triangle BVH in advance. It suspends on a different document/process, pause, disconnected adapter or another MCP operation. No VMF exports, map writes, selection, focus or window restore. This can consume CPU on large maps. Normal spatial_query/raycast still synchronize the editor once before responding and adopt the warmed index only for the exact revision and visibility. Explicit reuseRevision=true keeps its original historical snapshot; background updates never silently replace that retained token. The revision in observer status is diagnostic; obtain a queryable revision from spatial_query/raycast or scene_live. A bounded interval is observation latency, not real-time notification. State waiting/error means the last observation is historical. Available only for a live native Hammer++ scene.")]
    public async Task<object> Updates(string action = "status", int intervalMs = 500, bool includeHidden = false)
    {
        await _updatesGate.WaitAsync();
        try
        {
            if (action is not ("status" or "start" or "stop")) throw new ArgumentException("action must be status, start or stop.");
            if (action == "start")
            {
                if (terrain is null || target.SavedVmf is not null || target.Adapter?.CanUseScene != true)
                    throw new InvalidOperationException("Require a matching live native Hammer++ scene adapter.");
                var scope = CurrentUpdateScope() ?? throw new InvalidOperationException("Check the selected editor, saved VMF tab and hammer_status.");
                _updates ??= new(CurrentUpdateScope, ObserveUpdate);
                await _updates.StartAsync(scope, intervalMs, includeHidden);
            }
            else if (action == "stop" && _updates != null) await _updates.StopAsync();
            return new
            {
                ok = true,
                action,
                status = _updates?.Status(),
                enabled = _updates?.Status().Enabled ?? false,
                exports = 0,
                sceneVerifiedAtRequest = false,
                note = "Normal spatial queries synchronize once. reuseRevision=true deliberately reads the retained historical snapshot."
            };
        }
        catch (Exception e) when (Expected(e) || e is ObjectDisposedException) { return new { ok = false, error = e.Message }; }
        finally { _updatesGate.Release(); }
    }

    private SpatialRefreshScope? CurrentUpdateScope()
    {
        if (target.Control.Paused || target.SavedVmf is not null) return null;
        var editor = target.Current();
        if (editor?.OpenMapPath is not { } path || editor.IsSource2 || editor.MainWindow == 0 ||
            !Path.IsPathFullyQualified(path) || !path.EndsWith(".vmf", StringComparison.OrdinalIgnoreCase)) return null;
        using var process = Process.GetProcessById(editor.ProcessId);
        long started = process.StartTime.ToUniversalTime().Ticks;
        nint document = HammerBrushWindow.ActiveDocument(editor.MainWindow);
        return document == 0 ? null : new(editor.ProcessId, started, document.ToInt64(), Path.GetFullPath(path));
    }

    private Task<SpatialRefreshResult> ObserveUpdate(SpatialRefreshScope scope, bool hidden, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (target.ActiveOperations != 0 || target.Changes.Busy || target.ChangingSession)
            throw new SpatialRefreshDeferredException("An editor operation is active. The background read was skipped.");
        using var operation = target.TryBeginOperation(null) ?? throw new SpatialRefreshDeferredException("The editor session is changing.");
        if (!Monitor.TryEnter(_gate)) throw new SpatialRefreshDeferredException("A spatial query is active.");
        try { return Task.FromResult(terrain!.ReadSpatialUpdate(scope, hidden, cancel)); }
        finally { Monitor.Exit(_gate); }
    }

    public async ValueTask DisposeAsync()
    {
        await _updatesGate.WaitAsync();
        try { if (_updates != null) await _updates.DisposeAsync(); } finally { _updatesGate.Release(); }
    }
}

public sealed partial class TerrainTools
{
    internal SpatialRefreshResult ReadSpatialUpdate(SpatialRefreshScope scope, bool hidden, CancellationToken cancel)
    {
        if (!Monitor.TryEnter(Gate)) throw new SpatialRefreshDeferredException("The document is busy; the background read was skipped.");
        try
        {
            // Foreground calls may arrive after the initial idle check. Once the document gate
            // is held, defer if one is already running. A later call can wait for this read normally.
            if (target.ActiveOperations > 1 || target.Changes.Busy || target.Control.Paused)
                throw new SpatialRefreshDeferredException("An editor operation started before the background read.");
            bool Same()
            {
                var process = target.Current();
                if (process?.ProcessId != scope.ProcessId || !string.Equals(process.OpenMapPath, scope.Path, StringComparison.OrdinalIgnoreCase)) return false;
                using var native = Process.GetProcessById(process.ProcessId);
                return native.StartTime.ToUniversalTime().Ticks == scope.StartedUtcTicks &&
                    HammerBrushWindow.ActiveDocument(process.MainWindow).ToInt64() == scope.DocumentWindow;
            }
            cancel.ThrowIfCancellationRequested();
            if (!Same()) throw new InvalidOperationException("The pinned editor or MDI document changed before reading.");
            var frame = ReadWorld(scope.Path);
            cancel.ThrowIfCancellationRequested();
            if (!Same()) throw new InvalidOperationException("The pinned editor or MDI document changed during reading.");
            long start = Stopwatch.GetTimestamp();
            var snapshot = WarmSpatial(frame, hidden, out bool rebuilt);
            double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            return new(scope, frame.Revision, snapshot.Revision, snapshot.Index.Objects.Count, snapshot.Index.TriangleCount,
                rebuilt, frame.ElapsedMs, elapsed);
        }
        finally { Monitor.Exit(Gate); }
    }
}
