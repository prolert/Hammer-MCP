using System.Diagnostics;
using System.Runtime.Versioning;
using HammerMcp.Core.Connection;
using HammerMcp.Core.Registry;
using HammerMcp.Server.Adapter;
using HammerMcp.Server.Tools;
using HammerMcp.Shell;

namespace HammerMcp.Server;

/// <summary>CLI lifetime attachment. No adapter is created or loaded without the explicit --adapter switch.</summary>
[SupportedOSPlatform("windows")]
public sealed class CliConnection(HammerTarget target, ActivityLog log, HammerRegistry registry,
    McpMode mode, bool auto, bool adapter, int? requestedPid) : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly AutoAttachSelection _selection = new();
    private Task? _polling;
    private AutoAttachCandidate? _attached;
    private AutoAttachCandidate? _adapterAttempted;
    private AutoAttachCandidate? _adapterConnected;
    private string? _lastStatus;

    public async Task StartAsync()
    {
        if (!OperatingSystem.IsWindows())
            return;
        if (adapter)
            target.Adapter = new AdapterLink(target, log, registry) { Mode = mode };
        await RefreshAsync(_stop.Token);
        _polling = PollAsync();
    }

    private async Task PollAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            while (await timer.WaitForNextTickAsync(_stop.Token))
                await RefreshAsync(_stop.Token);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private async Task RefreshAsync(CancellationToken cancel)
    {
        try
        {
            var running = HammerProcess.List(allProcesses: false);
            // A selected process may temporarily lose its windows or editor name. Keep observing it until it exits.
            if (_attached is { } prior && running.All(p => p.ProcessId != prior.ProcessId)
                && HammerProcess.Refresh(prior.ProcessId) is { } current)
                running.Add(current);
            var candidates = running.Select(p => Candidate(p, p.HasShellChannel || AdapterBuild(p) is not null))
                .OfType<AutoAttachCandidate>().ToArray();
            AutoAttachCandidate? chosen;
            if (requestedPid is { } pid)
            {
                var process = running.FirstOrDefault(p => p.ProcessId == pid) ?? HammerProcess.Refresh(pid);
                chosen = process is null ? null : Candidate(process, true);
                // --pid never follows a recycled PID into another process incarnation.
                if (_attached is { } pinned && chosen is { } next && !pinned.SameProcess(next))
                    chosen = null;
            }
            else
                chosen = auto ? _selection.Select(candidates) : null;

            if (chosen is null)
            {
                if (target.AttachedPid is not null)
                {
                    target.Detach();
                    target.Changes.Stop("rejected: the attached Hammer exited; reissue this change after checking the new editor");
                }
                Status(auto ? "waiting for one unambiguous Hammer with a shell channel (or known Hammer++ with --adapter); no editor is attached"
                    : requestedPid is { } missing ? $"waiting for requested Hammer pid {missing}; PID reuse is not followed" : "no Hammer attached (use --pid N or --auto)");
                return;
            }

            if (_attached is null || !_attached.SameProcess(chosen) || target.AttachedPid is null)
            {
                if (target.ActiveOperations != 0)
                {
                    Status("replacement Hammer found; waiting for in-flight tool calls to finish before reconnecting");
                    return;
                }
                // Refuse pending old-document work before publishing a replacement target.
                target.Changes.Stop("rejected: Hammer connection changed; reissue this change after checking the new editor");
                if (target.Adapter is { Connected: true } stale)
                    try { await stale.DisconnectAsync(); } catch (Exception e) when (e is IOException or ObjectDisposedException) { }
                target.Attach(chosen.ProcessId);
                _attached = chosen;
                Status($"attached to pid {chosen.ProcessId} {chosen.ExePath}");
            }

            if (adapter && target.Adapter is { Connected: false } link
                && HammerProcess.Refresh(chosen.ProcessId) is { } attachedProcess)
            {
                // Honor MCP > Disconnect for the remainder of this editor process's lifetime.
                if (_adapterConnected?.SameProcess(chosen) == true)
                    return;
                var build = AdapterBuild(attachedProcess);
                if (build is null)
                {
                    Status($"attached to pid {chosen.ProcessId}; --adapter requires a known standalone Hammer++ build with an adapter profile");
                    return;
                }
                if (_adapterAttempted is null || !_adapterAttempted.SameProcess(chosen))
                {
                    _adapterAttempted = chosen;
                    log.Write(await link.ConnectAsync(build, cancel));
                    if (link.Connected)
                        _adapterConnected = chosen;
                }
                else
                {
                    // Retry a pipe that was slow to appear, but never repeatedly reinject after a user unloads it.
                    var message = await link.ConnectExistingAsync(cancel);
                    if (message is not null)
                    {
                        log.Write(message);
                        if (link.Connected)
                            _adapterConnected = chosen;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException
                                   or System.ComponentModel.Win32Exception or TimeoutException)
        {
            Status($"connection waiting: {e.Message}");
        }
    }

    private HammerBuild? AdapterBuild(HammerProcess process)
    {
        // A matching executable on another Win32 desktop is not an attachable editor.
        // Wait for this desktop's editor window before attempting an adapter connection.
        if (!adapter || process.MainWindow == 0 || process.IsSource2)
            return null;
        var build = StatusTools.Identify(registry, process.ExePath).Build;
        return CliAdapterPolicy.Allows(adapter, process.ExePath, build) ? build : null;
    }

    private static AutoAttachCandidate? Candidate(HammerProcess process, bool eligible)
    {
        try
        {
            using var native = Process.GetProcessById(process.ProcessId);
            return new(process.ProcessId, process.ExePath, native.StartTime.ToUniversalTime().Ticks, eligible);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private void Status(string value)
    {
        if (_lastStatus == value)
            return;
        _lastStatus = value;
        log.Write(value);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        if (_polling is not null)
            await _polling;
        _stop.Dispose();
    }
}
