using HammerMcp.Server;

namespace HammerMcp.Tests;

public class PendingChangesTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>Starts a tool call that waits for approval; returns when the change is in the list.</summary>
    private static Task<string> Ask(PendingChanges changes, string text, Func<string> action)
    {
        var before = changes.Count;
        var call = Task.Run(() => changes.Run(text, action, r => (true, r), reason => "refused: " + reason));
        SpinWait.SpinUntil(() => changes.Count > before, Timeout);
        return call;
    }

    [Fact]
    public void RunsRightAwayWhenApprovalIsOff()
    {
        var changes = new PendingChanges();
        Assert.Equal("done", changes.Run("x", () => "done", r => (true, r), reason => reason));
        Assert.Equal(0, changes.Count);
    }

    [Fact]
    public async Task AppliesInOrderOneAtATimeAcrossDecisions()
    {
        var changes = new PendingChanges { AskUser = true };
        var order = new List<string>();
        var running = 0;
        var overlap = false;
        Func<string> Step(string name) => () =>
        {
            if (Interlocked.Increment(ref running) > 1)
                overlap = true;
            Thread.Sleep(100);
            lock (order)
                order.Add(name);
            Interlocked.Decrement(ref running);
            return name;
        };
        var a = Ask(changes, "a", Step("a"));
        var b = Ask(changes, "b", Step("b"));
        var c = Ask(changes, "c", Step("c"));
        var ids = changes.Pending().Select(p => p.Id).ToArray();

        changes.Decide([ids[0]], []);   // two quick decisions: must not run in parallel
        changes.ApplyAll();

        Assert.Equal(["a", "b", "c"], await Task.WhenAll(a, b, c).WaitAsync(Timeout, TestContext.Current.CancellationToken));
        Assert.Equal(["a", "b", "c"], order);
        Assert.False(overlap);
        Assert.All(changes.RecentlyDecided(), d => Assert.Equal(PendingChanges.State.Applied, d.State));
    }

    [Fact]
    public async Task StopRejectsWaitingAndQueuedWithTheReason()
    {
        var changes = new PendingChanges { AskUser = true };
        using var gate = new ManualResetEventSlim(false);
        using var started = new ManualResetEventSlim(false);
        var ranSecond = false;
        var first = Ask(changes, "first", () => { started.Set(); gate.Wait(Timeout); return "first"; });
        var second = Ask(changes, "second", () => { ranSecond = true; return "second"; });
        var third = Ask(changes, "third", () => "third");
        var ids = changes.Pending().Select(p => p.Id).ToArray();

        changes.Decide([ids[0], ids[1]], []);     // first runs (held by the gate), second is queued
        SpinWait.SpinUntil(() => changes.Count == 1, Timeout);
        Assert.True(started.Wait(Timeout, TestContext.Current.CancellationToken));      // first is really running (not just queued) before the stop
        changes.Stop("rejected: paused");
        gate.Set();

        Assert.Equal("first", await first.WaitAsync(Timeout, TestContext.Current.CancellationToken));
        Assert.StartsWith("refused: rejected: paused", await second.WaitAsync(Timeout, TestContext.Current.CancellationToken));
        Assert.StartsWith("refused: rejected: paused", await third.WaitAsync(Timeout, TestContext.Current.CancellationToken));
        Assert.False(ranSecond);
        Assert.Equal(2, changes.RecentlyDecided().Count(d => d.State == PendingChanges.State.Rejected));
    }

    [Fact]
    public async Task BlockedRejectsInsteadOfFailing()
    {
        string? blocked = null;
        var changes = new PendingChanges { AskUser = true, Blocked = () => blocked };
        var call = Ask(changes, "x", () => "ran");
        blocked = "rejected: paused";
        changes.ApplyAll();
        Assert.StartsWith("refused: rejected: paused", await call.WaitAsync(Timeout, TestContext.Current.CancellationToken));
        Assert.Equal(PendingChanges.State.Rejected, changes.RecentlyDecided().Single().State);
    }

    [Fact]
    public async Task RefusesMoreThanMaxWaiting()
    {
        var changes = new PendingChanges { AskUser = true };
        var calls = new List<Task<string>>();
        for (var i = 0; i < PendingChanges.MaxWaiting; i++)
            calls.Add(Ask(changes, $"c{i}", () => "ok"));
        Assert.StartsWith("refused:", changes.Run("one too many", () => "ok", r => (true, r), reason => "refused: " + reason));
        changes.RejectAll();
        await Task.WhenAll(calls).WaitAsync(Timeout, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task BusyBlocksReconnectionAfterTheCallerTimesOutAndApprovalIsTurnedOff()
    {
        var changes = new PendingChanges { AskUser = true };
        using var release = new ManualResetEventSlim(false);
        using var started = new ManualResetEventSlim(false);
        var call = Ask(changes, "long approved edit", () => { started.Set(); release.Wait(Timeout); return "done"; });
        try
        {
            Assert.True(changes.Busy); // pending approval
            changes.ApplyAll();
            Assert.True(started.Wait(Timeout, TestContext.Current.CancellationToken));
            changes.AskUser = false;
            Assert.Equal(0, changes.Count); // UI list is empty; native action is still executing.
            await Assert.ThrowsAsync<TimeoutException>(() => call.WaitAsync(TimeSpan.FromMilliseconds(20), TestContext.Current.CancellationToken));
            Assert.True(changes.Busy); // The caller's deadline and AskUser do not own this worker's lifetime.
        }
        finally { release.Set(); }
        Assert.Equal("done", await call.WaitAsync(Timeout, TestContext.Current.CancellationToken));
        Assert.True(SpinWait.SpinUntil(() => !changes.Busy, Timeout));
    }

    [Fact]
    public async Task BusyRemainsSetWhenStopRejectsQueuedWorkButAnActionIsStillExecuting()
    {
        var changes = new PendingChanges { AskUser = true };
        using var release = new ManualResetEventSlim(false);
        using var started = new ManualResetEventSlim(false);
        bool ranSecond = false;
        var first = Ask(changes, "running", () => { started.Set(); release.Wait(Timeout); return "first"; });
        var second = Ask(changes, "queued", () => { ranSecond = true; return "second"; });
        try
        {
            changes.ApplyAll();
            Assert.True(started.Wait(Timeout, TestContext.Current.CancellationToken));
            Assert.True(changes.Busy);
            Assert.Equal(0, changes.Count);
            changes.Stop("pause");
            Assert.True(changes.Busy);
            Assert.StartsWith("refused:", await second.WaitAsync(Timeout, TestContext.Current.CancellationToken));
            Assert.False(ranSecond);
        }
        finally { release.Set(); }
        await first.WaitAsync(Timeout, TestContext.Current.CancellationToken);
        Assert.True(SpinWait.SpinUntil(() => !changes.Busy, Timeout));
    }

    [Fact]
    public async Task BusyCoversImmediateExecutionAndClearsWhenTheActionThrows()
    {
        var changes = new PendingChanges();
        using var release = new ManualResetEventSlim(false);
        using var started = new ManualResetEventSlim(false);
        var call = Task.Run(() => changes.Run("immediate", () =>
        {
            started.Set(); release.Wait(Timeout); throw new InvalidOperationException("action failed");
        }, (string value) => (true, value), reason => reason), TestContext.Current.CancellationToken);
        try
        {
            Assert.True(started.Wait(Timeout, TestContext.Current.CancellationToken));
            Assert.Equal(0, changes.Count);
            Assert.True(changes.Busy);
        }
        finally { release.Set(); }
        await Assert.ThrowsAsync<InvalidOperationException>(() => call.WaitAsync(Timeout, TestContext.Current.CancellationToken));
        Assert.False(changes.Busy);
    }

    [Fact]
    public async Task WorkerFailureClearsBusyAndDoesNotStrandLaterApprovedWork()
    {
        var changes = new PendingChanges { AskUser = true };
        int decisions = 0;
        changes.Decided += _ =>
        {
            if (Interlocked.Increment(ref decisions) == 1) throw new InvalidOperationException("observer failed");
        };
        var first = Ask(changes, "first", () => "first");
        var second = Ask(changes, "second", () => "second");
        changes.ApplyAll();
        Assert.Equal("first", await first.WaitAsync(Timeout, TestContext.Current.CancellationToken));
        Assert.Equal("second", await second.WaitAsync(Timeout, TestContext.Current.CancellationToken));
        Assert.True(SpinWait.SpinUntil(() => !changes.Busy, Timeout));
        Assert.Equal(0, changes.Count);
        Assert.All(changes.RecentlyDecided(), d => Assert.Equal(PendingChanges.State.Applied, d.State));
    }

    [Fact]
    public async Task BlockedCallbackFailureSettlesItsChangeAndReleasesBusy()
    {
        var changes = new PendingChanges { AskUser = true, Blocked = () => throw new InvalidOperationException("guard failed") };
        var call = Ask(changes, "edit", () => "must not run");
        changes.ApplyAll();
        Assert.Null(await call.WaitAsync(Timeout, TestContext.Current.CancellationToken));
        Assert.True(SpinWait.SpinUntil(() => !changes.Busy, Timeout));
        var failed = Assert.Single(changes.RecentlyDecided());
        Assert.Equal(PendingChanges.State.Failed, failed.State);
        Assert.Equal("guard failed", failed.Result);
    }
}
