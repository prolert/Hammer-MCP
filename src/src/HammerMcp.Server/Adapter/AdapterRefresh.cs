using System.Diagnostics;
using System.Runtime.Versioning;
using HammerMcp.Core.Connection;
using HammerMcp.Core.Registry;
using HammerMcp.Shell;

namespace HammerMcp.Server.Adapter;

[SupportedOSPlatform("windows")]
public sealed partial class AdapterLink
{
    private volatile bool _refreshActive;

    /// <summary>Explicit Auto-mode refresh of this server's owned adapter, using only existing unload/bye, injector policy and Hello.
    /// Equal version strings are allowed: success requires a genuinely new injection, never an AlreadyLoaded result.</summary>
    public async Task<AdapterRefreshResult> RefreshAsync(bool userRequested, string? expectedVersion = null, CancellationToken cancel = default)
    {
        if (!userRequested) return new(false, "preflight", "Adapter refresh requires an explicit user request (userRequested=true).", false);
        if (!await _lifecycleGate.WaitAsync(0, cancel)) return new(false, "preflight", "Another adapter lifecycle operation is in progress.", false);
        try
        {
            _refreshActive = true;
            var result = await AdapterRefreshWorkflow.RunAsync(new RefreshTransport(this), userRequested, expectedVersion, cancel);
            log.Write($"adapter refresh: {result.Stage}: {result.Message}");
            return result;
        }
        finally { _refreshActive = false; _lifecycleGate.Release(); }
    }

    private sealed class RefreshTransport(AdapterLink owner) : IAdapterRefreshTransport
    {
        private readonly AdapterClient? _original = owner._client;
        private HammerBuild? _build;
        private AdapterRefreshIdentity? _identity;
        public AdapterRefreshHello? Hello => _original is { Connected: true } c ? Summary(c.Hello) : null;
        public string? CannotRefresh
        {
            get
            {
                if (owner.Mode != McpMode.Auto) return "Adapter refresh is available only in Auto mode.";
                if (owner.target.SavedVmf is not null) return "File mode has no editor adapter to refresh.";
                if (owner.target.Control.Paused) return "The agent is paused; resume before refreshing the adapter.";
                if (owner.target.ActiveOperations > 1 || owner.target.Changes.Busy) return "Finish other active tools and pending approvals before refreshing the adapter.";
                var process = owner.target.Current();
                if (process is null || process.IsSource2 || process.MainWindow == 0) return "A running attached standalone Hammer++ editor is required.";
                var hello = _original?.Hello;
                _build = owner.registry.Builds.FirstOrDefault(b => b.Id == hello?.Build);
                if (_build is not { Family: "hammerplusplus" } || hello is null || hello.Pid != process.ProcessId ||
                    !string.Equals(_build.Match.Sha256, hello.EditorSha256, StringComparison.OrdinalIgnoreCase))
                    return "The connected Hello must match this known Hammer++ process and editor hash.";
                return AdapterInjector.CannotInject(process.ExePath, _build);
            }
        }
        public AdapterRefreshIdentity CaptureIdentity()
        {
            if (owner.Mode != McpMode.Auto || owner.target.Control.Paused || owner.target.Changes.Busy || owner.target.ActiveOperations > 1)
                throw new InvalidOperationException("Auto mode, an unpaused session and exclusive tool access are required throughout adapter refresh.");
            var process = owner.target.Current() ?? throw new InvalidOperationException("The original editor exited or attachment changed.");
            var current = new AdapterRefreshIdentity(process.ProcessId, process.ExePath, process.OpenMapPath,
                HammerBrushWindow.ActiveDocument(process.MainWindow).ToInt64());
            _identity ??= current;
            return current;
        }
        public IDisposable? TryReserve() => ReferenceEquals(owner._client, _original) ? _original?.TryReserveRefresh() : null;
        public Task UnloadWithByeAsync(CancellationToken cancel) => (_original ?? throw new InvalidOperationException("No owned adapter connection.")).UnloadWithByeAsync(TimeSpan.FromSeconds(5), cancel);
        public async Task WaitForPipeGoneAsync(CancellationToken cancel)
        {
            var identity = _identity ?? throw new InvalidOperationException("Editor identity was not captured.");
            var elapsed = Stopwatch.StartNew();
            while (File.Exists($@"\\.\pipe\{AdapterClient.PipeName(identity.Pid)}"))
            {
                cancel.ThrowIfCancellationRequested();
                if (elapsed.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("The old adapter pipe did not disappear; no force-unload or replacement was attempted.");
                await Task.Delay(50, cancel);
            }
        }
        public async Task<AdapterRefreshLoad> LoadInstalledAsync(CancellationToken cancel)
        {
            var identity = _identity ?? throw new InvalidOperationException("Editor identity was not captured.");
            var result = await AdapterInjector.InjectAsync(identity.Pid, identity.ExePath, _build, cancel);
            return new(result.Ok, result.AlreadyLoaded, result.Message);
        }
        public async Task<AdapterRefreshHello> ReconnectAsync(CancellationToken cancel)
        {
            var identity = _identity ?? throw new InvalidOperationException("Editor identity was not captured.");
            try { await owner.OpenAsync(identity.Pid, TimeSpan.FromSeconds(10), cancel, _original?.Hello); }
            catch { await DropConnectionAsync(); throw; }
            owner.SentSelection = null;
            return Summary(owner.Hello ?? throw new IOException("The new adapter did not remain connected after Hello."));
        }
        public async Task DropConnectionAsync()
        {
            var client = owner._client;
            owner._client = null;
            owner._logLive = false;
            owner.SentSelection = null;
            if (client is not null) await client.DisposeAsync(); // never send unload on failed identity/version verification
        }
        private static AdapterRefreshHello Summary(AdapterHello hello) => new(hello.Pid, hello.Version, hello.Build, hello.EditorSha256);
    }
}
