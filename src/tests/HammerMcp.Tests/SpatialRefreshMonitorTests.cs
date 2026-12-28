using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public sealed class SpatialRefreshMonitorTests
{
    private static readonly SpatialRefreshScope Scope = new(101, 102, 103, Path.GetFullPath("room.vmf"));
    private static SpatialRefreshResult Frame(SpatialRefreshScope scope, string revision = "one") =>
        new(scope, revision, "spatial-" + revision, 5, 12, true, 1, 2);

    [Fact]
    public async Task DetectsManualChangeAndStopsNativeReadsWhenDisabled()
    {
        string revision = "one";
        int reads = 0;
        await using var monitor = new SpatialRefreshMonitor(() => Scope, (scope, hidden, ct) =>
        { Interlocked.Increment(ref reads); return Task.FromResult(Frame(scope, Volatile.Read(ref revision))); });
        await monitor.StartAsync(Scope, 100, false);
        await Until(() => monitor.Status().SourceRevision == "one");
        Volatile.Write(ref revision, "two");
        await Until(() => monitor.Status().SourceRevision == "two");
        Assert.Equal(1, monitor.Status().Changes);
        await monitor.StopAsync();
        var stopped = reads;
        await Task.Delay(160, TestContext.Current.CancellationToken);
        Assert.Equal(stopped, reads);
        Assert.False(monitor.Status().Enabled);
    }

    [Fact]
    public async Task ChangedPidTabOrProcessIncarnationSuspendsAndCanResumeOriginalScope()
    {
        SpatialRefreshScope? current = Scope;
        int reads = 0;
        await using var monitor = new SpatialRefreshMonitor(() => Volatile.Read(ref current), (scope, hidden, ct) =>
        { Interlocked.Increment(ref reads); return Task.FromResult(Frame(scope)); });
        await monitor.StartAsync(Scope, 100, false);
        await Until(() => monitor.Status().Observations > 0);
        foreach (var changed in new[] { Scope with { ProcessId = 201 }, Scope with { StartedUtcTicks = 202 }, Scope with { DocumentWindow = 203 }, Scope with { Path = Scope.Path + ".other" } })
        {
            Volatile.Write(ref current, changed);
            await Until(() => monitor.Status().State == "waiting-for-document");
            int before = reads;
            await Task.Delay(120, TestContext.Current.CancellationToken);
            Assert.Equal(before, reads);
            Volatile.Write(ref current, Scope);
            await Until(() => monitor.Status().State == "watching");
        }
    }

    [Fact]
    public async Task MidReadScopeChangeCannotPublishItsObservationAndErrorsRecover()
    {
        SpatialRefreshScope? current = Scope;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempt = 0;
        await using var monitor = new SpatialRefreshMonitor(() => Volatile.Read(ref current), async (scope, hidden, ct) =>
        {
            int n = Interlocked.Increment(ref attempt);
            if (n == 1) { started.SetResult(); await finish.Task; }
            if (n == 2) throw new IOException("lost pipe");
            return Frame(scope);
        });
        await monitor.StartAsync(Scope, 100, false);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Volatile.Write(ref current, Scope with { DocumentWindow = 99 });
        finish.SetResult();
        await Until(() => monitor.Status().State == "waiting-for-document");
        Assert.Equal(0, monitor.Status().Observations);
        Volatile.Write(ref current, Scope);
        await Until(() => monitor.Status().Failures == 1);
        await Until(() => monitor.Status().Observations == 1);
        Assert.Null(monitor.Status().Error);
    }

    [Fact]
    public async Task InvalidIntervalsRefuseBeforeStartingAndStoppingWaitsForInFlightRead()
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var end = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var monitor = new SpatialRefreshMonitor(() => Scope, async (scope, hidden, ct) =>
        { start.SetResult(); await end.Task; return Frame(scope); });
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => monitor.StartAsync(Scope, 99, false));
        Assert.False(monitor.Status().Enabled);
        await monitor.StartAsync(Scope, 100, false);
        await start.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        var stopping = monitor.StopAsync();
        Assert.False(stopping.IsCompleted);
        end.SetResult();
        await stopping.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Equal(0, monitor.Status().Observations);
        Assert.Equal("stopped", monitor.Status().State);
    }

    [Fact]
    public async Task ForegroundDeferralDoesNotCountAsFailureAndRequestContextDoesNotLeakIntoWorker()
    {
        var context = new AsyncLocal<string?> { Value = "request-epoch" };
        int reads = 0;
        string? inherited = "unset";
        await using var monitor = new SpatialRefreshMonitor(() => Scope, (scope, hidden, ct) =>
        {
            inherited = context.Value;
            if (Interlocked.Increment(ref reads) == 1) throw new SpatialRefreshDeferredException("foreground tool");
            return Task.FromResult(Frame(scope));
        });
        await monitor.StartAsync(Scope, 100, false);
        await Until(() => monitor.Status().State == "waiting-for-operation");
        Assert.Equal(0, monitor.Status().Failures);
        await Until(() => monitor.Status().Observations == 1);
        Assert.Null(inherited);
        Assert.Equal("request-epoch", context.Value);
    }

    private static async Task Until(Func<bool> ready)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (!ready()) await Task.Delay(5, limit.Token);
    }
}
