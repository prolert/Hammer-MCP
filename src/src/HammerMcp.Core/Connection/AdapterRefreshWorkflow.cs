namespace HammerMcp.Core.Connection;

public sealed record AdapterRefreshIdentity(int Pid, string ExePath, string? MapPath, long Document = 0);
public sealed record AdapterRefreshHello(int Pid, string Version, string Build, string EditorSha256);
public sealed record AdapterRefreshLoad(bool Ok, bool AlreadyLoaded, string Message);
public sealed record AdapterRefreshResult(bool Ok, string Stage, string Message, bool UnloadAccepted,
    AdapterRefreshHello? Before = null, AdapterRefreshHello? After = null);

/// <summary>Existing native lifecycle only. Implementations must not forcibly disconnect another client's pipe or force-unload modules.</summary>
public interface IAdapterRefreshTransport
{
    AdapterRefreshHello? Hello { get; }
    string? CannotRefresh { get; }
    AdapterRefreshIdentity CaptureIdentity();
    IDisposable? TryReserve();
    Task UnloadWithByeAsync(CancellationToken cancel);
    Task WaitForPipeGoneAsync(CancellationToken cancel);
    Task<AdapterRefreshLoad> LoadInstalledAsync(CancellationToken cancel);
    Task<AdapterRefreshHello> ReconnectAsync(CancellationToken cancel);
    Task DropConnectionAsync();
}

/// <summary>Coordinates a user-requested unload/bye/reload/hello without editing or reopening a map.</summary>
public static class AdapterRefreshWorkflow
{
    public static async Task<AdapterRefreshResult> RunAsync(IAdapterRefreshTransport transport, bool userRequested,
        string? expectedVersion = null, CancellationToken cancel = default)
    {
        if (!userRequested) return new(false, "preflight", "Adapter refresh requires an explicit user request (userRequested=true).", false);
        ArgumentNullException.ThrowIfNull(transport);
        if (expectedVersion is not null && (string.IsNullOrWhiteSpace(expectedVersion) || expectedVersion.Length > 128 || expectedVersion.Any(char.IsControl)))
            return new(false, "preflight", "Expected adapter version must be a nonempty version string up to 128 characters.", false);
        AdapterRefreshHello? before = null, after = null;
        bool accepted = false, opened = false;
        string stage = "preflight";
        try
        {
            cancel.ThrowIfCancellationRequested();
            before = transport.Hello;
            if (before is null) return new(false, stage, "This server does not own a live adapter connection; no other connection was touched.", false);
            if (transport.CannotRefresh is { } refusal) return new(false, stage, refusal, false, before);
            using var reservation = transport.TryReserve();
            if (reservation is null) return new(false, stage, "The owned adapter is busy or its connection changed; wait for its current request to finish.", false, before);
            var identity = transport.CaptureIdentity();
            if (before.Pid != identity.Pid || identity.Pid <= 0 || string.IsNullOrEmpty(identity.ExePath))
                throw new InvalidOperationException("The adapter Hello does not match the selected editor.");
            void Check()
            {
                cancel.ThrowIfCancellationRequested();
                var now = transport.CaptureIdentity();
                if (now.Pid != identity.Pid || now.Document != identity.Document || !string.Equals(now.ExePath, identity.ExePath, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(now.MapPath, identity.MapPath, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The selected editor or open map changed during adapter refresh; no new target will be followed.");
            }
            stage = "unload";
            Check();
            await transport.UnloadWithByeAsync(cancel);
            accepted = true;
            stage = "wait";
            Check();
            await transport.WaitForPipeGoneAsync(cancel);
            stage = "load";
            Check();
            var loaded = await transport.LoadInstalledAsync(cancel);
            if (!loaded.Ok || loaded.AlreadyLoaded)
                return new(false, stage, loaded.AlreadyLoaded
                    ? "An adapter is already present after unload. It was not connected or disconnected; refresh stopped. " + loaded.Message
                    : loaded.Message, accepted, before);
            stage = "hello";
            Check();
            after = await transport.ReconnectAsync(cancel);
            opened = true;
            stage = "verify";
            Check();
            if (after.Pid != identity.Pid || !string.Equals(after.Build, before.Build, StringComparison.Ordinal) ||
                !string.Equals(after.EditorSha256, before.EditorSha256, StringComparison.OrdinalIgnoreCase) ||
                expectedVersion is not null && !string.Equals(after.Version, expectedVersion, StringComparison.Ordinal))
                throw new InvalidOperationException("The new Hello does not match the original editor or requested adapter version.");
            return new(true, "verified", "Adapter refreshed in the same editor through unload/bye and a new Hello. The map was not reopened or edited.", accepted, before, after);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException or TimeoutException
            or OperationCanceledException or System.ComponentModel.Win32Exception or ArgumentException)
        {
            if (opened)
            {
                try { await transport.DropConnectionAsync(); }
                catch (Exception close) when (close is IOException or ObjectDisposedException) { }
            }
            return new(false, stage, e is OperationCanceledException ? "Adapter refresh was cancelled. No automatic retry or force-unload was attempted." : e.Message,
                accepted, before, after);
        }
    }
}
