using HammerMcp.Core.Connection;

namespace HammerMcp.Tests;

public sealed class AdapterRefreshTests
{
    [Fact]
    public async Task RefreshRequiresAnExplicitRequestAndNeverTakesAForeignBusyConnection()
    {
        var owned = new Transport();
        Assert.False((await AdapterRefreshWorkflow.RunAsync(owned, userRequested: false, cancel: TestContext.Current.CancellationToken)).Ok);
        Assert.Equal(1, owned.Generation);
        Assert.True(owned.Owned);
        var foreign = new Transport { Owned = false };
        Assert.False((await AdapterRefreshWorkflow.RunAsync(foreign, userRequested: true, cancel: TestContext.Current.CancellationToken)).Ok);
        Assert.Equal(1, foreign.Generation);
        Assert.False(foreign.Owned);
    }

    [Fact]
    public async Task SameVersionCanReloadAndHelloMustBelongToTheSameEditor()
    {
        var transport = new Transport();
        var result = await AdapterRefreshWorkflow.RunAsync(transport, true, cancel: TestContext.Current.CancellationToken);
        Assert.True(result.Ok);
        Assert.True(result.UnloadAccepted);
        Assert.Equal(2, transport.Generation);
        Assert.Equal(result.Before!.Version, result.After!.Version);
        Assert.Equal(new AdapterRefreshIdentity(42, "C:/editor/hammerplusplus.exe", "C:/maps/map.vmf"), transport.Identity);
    }

    [Fact]
    public async Task MissingByeNeverPermitsReloadEvenWhenTheConnectionCloses()
    {
        var transport = new Transport { AcceptUnload = false };
        var result = await AdapterRefreshWorkflow.RunAsync(transport, true, cancel: TestContext.Current.CancellationToken);
        Assert.False(result.Ok);
        Assert.False(result.UnloadAccepted);
        Assert.Equal("unload", result.Stage);
        Assert.Equal(1, transport.Generation);
    }

    [Fact]
    public async Task BusyNativeRequestsAndModeRestrictionsLeaveTheExistingConnectionUntouched()
    {
        foreach (string reason in new[] { "Auto mode required", "native request is in flight" })
        {
            var transport = new Transport { Refusal = reason };
            var result = await AdapterRefreshWorkflow.RunAsync(transport, true, cancel: TestContext.Current.CancellationToken);
            Assert.False(result.Ok);
            Assert.Equal(reason, result.Message);
            Assert.Equal(1, transport.Generation);
            Assert.True(transport.Owned);
        }
    }

    [Fact]
    public async Task AStuckOldModuleIsReportedWithoutForceOrRetries()
    {
        var transport = new Transport { Load = new(false, false, "old module remains loaded") };
        var result = await AdapterRefreshWorkflow.RunAsync(transport, true, cancel: TestContext.Current.CancellationToken);
        Assert.False(result.Ok);
        Assert.True(result.UnloadAccepted);
        Assert.Equal("load", result.Stage);
        Assert.Equal(1, transport.Generation);
        Assert.False(transport.Owned);
    }

    [Fact]
    public async Task AnotherAdapterAppearingAfterUnloadIsNotConnectedOrUnloaded()
    {
        var transport = new Transport { Load = new(true, true, "another adapter is already present") };
        var result = await AdapterRefreshWorkflow.RunAsync(transport, true, cancel: TestContext.Current.CancellationToken);
        Assert.False(result.Ok);
        Assert.Equal("load", result.Stage);
        Assert.False(transport.Owned);
        Assert.Equal(1, transport.Generation);
    }

    [Fact]
    public async Task AChangedPidOrMapStopsBeforeLoadingTheNewAdapter()
    {
        foreach (var changed in new[] { new AdapterRefreshIdentity(99, "C:/editor/hammerplusplus.exe", "C:/maps/map.vmf"),
            new AdapterRefreshIdentity(42, "C:/editor/hammerplusplus.exe", "C:/maps/other.vmf") })
        {
            var transport = new Transport { AfterUnload = changed };
            var result = await AdapterRefreshWorkflow.RunAsync(transport, true, cancel: TestContext.Current.CancellationToken);
            Assert.False(result.Ok);
            Assert.True(result.UnloadAccepted);
            Assert.Equal(1, transport.Generation);
        }
    }

    [Theory]
    [InlineData(43, "hpp", "sha", "1.0.0")]
    [InlineData(42, "other", "sha", "1.0.0")]
    [InlineData(42, "hpp", "different-sha", "1.0.0")]
    [InlineData(42, "hpp", "sha", "old-version")]
    public async Task AMismatchedNewHelloIsRejectedAndOnlyTheNewClientIsDropped(int pid, string build, string sha, string version)
    {
        var transport = new Transport { NewHello = new(pid, version, build, sha) };
        var result = await AdapterRefreshWorkflow.RunAsync(transport, true, expectedVersion: "1.0.0", cancel: TestContext.Current.CancellationToken);
        Assert.False(result.Ok);
        Assert.Equal("verify", result.Stage);
        Assert.True(result.UnloadAccepted);
        Assert.Equal(2, transport.Generation);
        Assert.False(transport.Owned);
    }

    [Fact]
    public async Task CancellationAfterByeCannotLoadAnything()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var transport = new Transport { OnUnload = cancel.Cancel };
        var result = await AdapterRefreshWorkflow.RunAsync(transport, true, cancel: cancel.Token);
        Assert.False(result.Ok);
        Assert.True(result.UnloadAccepted);
        Assert.Equal(1, transport.Generation);
    }

    [Fact]
    public async Task AReplacedDocumentWindowWithTheSamePathCannotBeFollowed()
    {
        var transport = new Transport
        { AfterUnload = new(42, "C:/editor/hammerplusplus.exe", "C:/maps/map.vmf", Document: 99) };
        var result = await AdapterRefreshWorkflow.RunAsync(transport, true, cancel: TestContext.Current.CancellationToken);
        Assert.False(result.Ok);
        Assert.True(result.UnloadAccepted);
        Assert.Equal(1, transport.Generation);
    }

    private sealed class Transport : IAdapterRefreshTransport
    {
        public AdapterRefreshIdentity Identity { get; set; } = new(42, "C:/editor/hammerplusplus.exe", "C:/maps/map.vmf");
        public AdapterRefreshIdentity? AfterUnload { get; init; }
        public AdapterRefreshHello NewHello { get; init; } = new(42, "1.0.0", "hpp", "sha");
        public bool Owned { get; set; } = true;
        public int Generation { get; private set; } = 1;
        public bool AcceptUnload { get; init; } = true;
        public string? Refusal { get; init; }
        public Action? OnUnload { get; init; }
        public AdapterRefreshLoad Load { get; init; } = new(true, false, "loaded");
        public AdapterRefreshHello? Hello => Owned ? new(42, "1.0.0", "hpp", "sha") : null;
        public string? CannotRefresh => Refusal;
        public AdapterRefreshIdentity CaptureIdentity() => Identity;
        public IDisposable? TryReserve() => Owned ? new Lease() : null;
        public Task UnloadWithByeAsync(CancellationToken cancel)
        {
            Owned = false;
            if (!AcceptUnload) throw new IOException("connection closed without bye");
            if (AfterUnload is { } identity) Identity = identity;
            OnUnload?.Invoke();
            return Task.CompletedTask;
        }
        public Task WaitForPipeGoneAsync(CancellationToken cancel) => Task.CompletedTask;
        public Task<AdapterRefreshLoad> LoadInstalledAsync(CancellationToken cancel)
        {
            if (Load.Ok && !Load.AlreadyLoaded) Generation++;
            return Task.FromResult(Load);
        }
        public Task<AdapterRefreshHello> ReconnectAsync(CancellationToken cancel)
        { Owned = true; return Task.FromResult(NewHello); }
        public Task DropConnectionAsync() { Owned = false; return Task.CompletedTask; }
        private sealed class Lease : IDisposable { public void Dispose() { } }
    }
}
