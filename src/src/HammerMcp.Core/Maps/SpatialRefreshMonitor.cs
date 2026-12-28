namespace HammerMcp.Core.Maps;

public sealed record SpatialRefreshScope(int ProcessId, long StartedUtcTicks, long DocumentWindow, string Path);
public sealed record SpatialRefreshResult(SpatialRefreshScope Scope, string SourceRevision, string SpatialRevision,
    int Objects, int Triangles, bool Rebuilt, double ReadMs, double BuildMs);
public sealed record SpatialRefreshStatus(bool Enabled, string State, int IntervalMs, bool IncludeHidden,
    SpatialRefreshScope? Scope, long Observations, long Rebuilds, long Changes, long Failures,
    DateTimeOffset? ObservedAtUtc, DateTimeOffset? ChangedAtUtc, string? SourceRevision, string? SpatialRevision,
    int? Objects, int? Triangles, double? ReadMs, double? BuildMs, string? Error);

/// <summary>Skip one background read while an interactive operation owns the editor.</summary>
public sealed class SpatialRefreshDeferredException(string message) : InvalidOperationException(message);

/// <summary>One opt-in, bounded-rate native observer. A different process incarnation or MDI document suspends reads.</summary>
public sealed class SpatialRefreshMonitor(
    Func<SpatialRefreshScope?> current,
    Func<SpatialRefreshScope, bool, CancellationToken, Task<SpatialRefreshResult>> observe) : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _control = new(1, 1);
    private CancellationTokenSource? _stop;
    private Task? _worker;
    private bool _disposed;
    private SpatialRefreshStatus _status = new(false, "stopped", 500, false, null, 0, 0, 0, 0, null, null, null, null, null, null, null, null, null);

    public SpatialRefreshStatus Status() { lock (_gate) return _status; }

    public async Task StartAsync(SpatialRefreshScope scope, int intervalMs, bool includeHidden)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (intervalMs is < 100 or > 5000) throw new ArgumentOutOfRangeException(nameof(intervalMs), "Use 100..5000 ms.");
        if (scope.ProcessId <= 0 || scope.StartedUtcTicks <= 0 || scope.DocumentWindow == 0 ||
            !System.IO.Path.IsPathFullyQualified(scope.Path) || !scope.Path.EndsWith(".vmf", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Require an exact process incarnation, MDI document and full VMF path.");
        await _control.WaitAsync();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            await StopCore();
            lock (_gate) _status = new(true, "starting", intervalMs, includeHidden, scope, 0, 0, 0, 0, null, null, null, null, null, null, null, null, null);
            _stop = new();
            // A request's connection epoch and cancellation scope must not leak into the lifetime worker.
            using (ExecutionContext.SuppressFlow()) _worker = Task.Run(() => Loop(scope, intervalMs, includeHidden, _stop.Token));
        }
        finally { _control.Release(); }
    }

    public async Task StopAsync()
    {
        await _control.WaitAsync();
        try { await StopCore(); } finally { _control.Release(); }
    }

    private async Task StopCore()
    {
        if (_stop is { } stop)
        {
            await stop.CancelAsync();
            if (_worker != null) await _worker;
            stop.Dispose(); _stop = null; _worker = null;
        }
        lock (_gate) _status = _status with { Enabled = false, State = "stopped", Error = null };
    }

    private async Task Loop(SpatialRefreshScope scope, int intervalMs, bool hidden, CancellationToken cancel)
    {
        while (!cancel.IsCancellationRequested)
        {
            try
            {
                if (!SameScope(scope, current())) Waiting();
                else
                {
                    var read = await observe(scope, hidden, cancel);
                    cancel.ThrowIfCancellationRequested();
                    if (!SameScope(scope, read.Scope) || !SameScope(scope, current())) Waiting();
                    else lock (_gate)
                    {
                        bool changed = _status.SourceRevision != null && _status.SourceRevision != read.SourceRevision;
                        var now = DateTimeOffset.UtcNow;
                        _status = _status with
                        {
                            State = "watching",
                            Observations = _status.Observations + 1,
                            Rebuilds = _status.Rebuilds + (read.Rebuilt ? 1 : 0),
                            Changes = _status.Changes + (changed ? 1 : 0),
                            ObservedAtUtc = now,
                            ChangedAtUtc = changed ? now : _status.ChangedAtUtc,
                            SourceRevision = read.SourceRevision,
                            SpatialRevision = read.SpatialRevision,
                            Objects = read.Objects,
                            Triangles = read.Triangles,
                            ReadMs = read.ReadMs,
                            BuildMs = read.BuildMs,
                            Error = null
                        };
                    }
                }
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { break; }
            catch (SpatialRefreshDeferredException e)
            {
                lock (_gate) _status = _status with { State = "waiting-for-operation", Error = e.Message };
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                lock (_gate) _status = _status with { State = "waiting-for-adapter", Failures = _status.Failures + 1, Error = e.Message };
            }
            try { await Task.Delay(intervalMs, cancel); } catch (OperationCanceledException) when (cancel.IsCancellationRequested) { break; }
        }
        void Waiting() { lock (_gate) _status = _status with { State = "waiting-for-document", Error = "The selected process, tab or map is unavailable. No native read was sent." }; }
    }

    public static bool SameScope(SpatialRefreshScope expected, SpatialRefreshScope? actual) => actual is not null &&
        expected.ProcessId == actual.ProcessId && expected.StartedUtcTicks == actual.StartedUtcTicks &&
        expected.DocumentWindow == actual.DocumentWindow && string.Equals(expected.Path, actual.Path, StringComparison.OrdinalIgnoreCase);

    public async ValueTask DisposeAsync()
    {
        await _control.WaitAsync();
        try { if (_disposed) return; _disposed = true; await StopCore(); } finally { _control.Release(); }
    }
}
