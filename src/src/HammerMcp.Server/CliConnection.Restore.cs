using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using HammerMcp.Core.Config;
using HammerMcp.Core.Connection;
using HammerMcp.Server.Tools;
using HammerMcp.Shell;

namespace HammerMcp.Server;

[SupportedOSPlatform("windows")]
public sealed partial class CliConnection
{
    private string? _startupNote;
    private Task? _startup;

    private (string Profile, string ExeHash) CheckLaunch(ProjectBinding project, string? profile)
    {
        if (!string.Equals(Path.GetFileName(project.Installation), "hammerplusplus.exe", StringComparison.OrdinalIgnoreCase)
            || project.Installation.StartsWith(@"\\", StringComparison.Ordinal) || project.Map.StartsWith(@"\\", StringComparison.Ordinal)
            || !File.Exists(project.Installation) || !File.Exists(project.Map))
            throw new InvalidOperationException("The remembered local Hammer++ installation and VMF must exist.");
        var build = StatusTools.Identify(registry, project.Installation).Build;
        if (build?.Family != "hammerplusplus") throw new InvalidOperationException("Unrecognized Hammer++ build. Start manually and check the profile.");
        var profiles = HammerGameConfig.ForExe(project.Installation).Configs.Select(p => p.Name);
        var selected = ProjectRestore.Profile(profile ?? project.Startup?.Profile, profiles);
        using var exe = File.OpenRead(project.Installation);
        var hash = Convert.ToHexString(SHA256.HashData(exe));
        if (project.Startup is { } enrolled && hash != enrolled.ExeSha256)
            throw new InvalidOperationException("The enrolled editor changed. Verify it and enroll the open project again.");
        return (selected, hash);
    }

    private async Task<object> RestoreAsync(ProjectBinding project, string? profile, bool preview,
        bool? autoStart, CancellationToken cancel)
    {
        var (selected, hash) = CheckLaunch(project, profile);
        var running = Editors();
        var pid = ProjectRestore.Decide(project, running, HammerStartup.RunningOnDesktop(project.Installation));
        bool launch = pid == 0;
        if (preview)
            return new { ok = true, mode = "preview", project.Map, project.Installation, configName = selected,
                wouldLaunch = launch, existingPid = pid, autoStart = autoStart ?? (project.Startup != null) };
        if (target.Control.Paused || target.Changes.Busy || target.Changes.AskUser)
            throw new InvalidOperationException("Resume the idle Auto session before restoring.");
        if (_preference.Load() != project)
            throw new InvalidOperationException("Another client changed the project preference. Reconnect to load the latest settings.");
        var lockFile = Path.Combine(Path.GetDirectoryName(_preference.FilePath)!, "launch-" + hash + ".lock");
        using var exclusive = new FileStream(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        AutoAttachCandidate chosen;
        if (!launch) chosen = running.Single(e => e.Process.ProcessId == pid).Process;
        else
        {
            if (HammerStartup.RunningOnDesktop(project.Installation)) throw new InvalidOperationException("Hammer just started. List editors again.");
            cancel.ThrowIfCancellationRequested();
            var info = new ProcessStartInfo(project.Installation)
            {
                UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(project.Installation)!
            };
            info.ArgumentList.Add(project.Map);
            using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start Hammer++.");
            pid = process.Id;
            var expected = new AutoAttachCandidate(pid, project.Installation, process.StartTime.ToUniversalTime().Ticks, true);
            bool submitted = false;
            long start = Stopwatch.GetTimestamp();
            while (true)
            {
                await Task.Delay(150, cancel);
                if (target.Control.Paused) throw new InvalidOperationException("Paused while waiting for Hammer++.");
                if (Stopwatch.GetElapsedTime(start).TotalSeconds > 60)
                    throw new TimeoutException("Hammer++ may be loading. Inspect editor_session. No second launch will be attempted.");
                submitted = HammerStartup.ChooseProfile(process, selected, submitted);
                var editor = HammerProcess.Refresh(pid);
                if (editor is { HasShellChannel: true, MainWindow: not 0 } && project.Matches(editor.OpenMapPath) &&
                    Candidate(editor, true) is { } current && expected.SameProcess(current))
                {
                    chosen = current;
                    break;
                }
            }
        }
        if (_attached is { } previous && !previous.SameProcess(chosen))
        {
            if (target.Adapter is { } link) await link.ReleaseConnectionAsync();
            target.Detach();
            _attached = _adapterAttempted = _adapterConnected = null;
        }
        target.PinnedProject = project;
        _preferred = chosen;
        await RefreshCoreAsync(cancel, exact: true);
        var attached = target.Current();
        if (attached is not { HasShellChannel: true } || Candidate(attached, true) is not { } check ||
            !chosen.SameProcess(check) || !project.Matches(attached.OpenMapPath))
            throw new InvalidOperationException("The exact project did not attach. Inspect editor_session.");
        if (autoStart is { } enable)
        {
            if (_preference.Load() != project) throw new InvalidOperationException("Startup preference changed before enrollment.");
            var saved = project with { Startup = enable ? new(selected, hash) : null };
            _preference.Save(saved);
            _remembered = target.PinnedProject = saved;
        }
        _startupNote = launch ? "Launched and verified the remembered document." : "Reused the open document.";
        return new { ok = true, mode = launch ? "launched" : "reused", pid, openMap = attached.OpenMapPath,
            configName = selected, autoStart = _remembered?.Startup != null,
            adapterConnected = target.Adapter?.Connected == true, message = _startupNote };
    }

    // One opt-in attempt per CLI start. Never reopen an editor the user closes while this CLI is running.
    private async Task RestoreOnStartAsync(ProjectBinding project, CancellationToken cancel)
    {
        try
        {
            await Task.Yield();
            using var call = target.TryBeginOperation("editor_session");
            if (call == null) { _startupNote = "An operation is already in progress. Use editor_session restore."; return; }
            await _connectionGate.WaitAsync(cancel);
            try { await RestoreAsync(project, null, false, null, cancel); }
            finally { _connectionGate.Release(); }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (Exception ex) when (SessionError(ex))
        {
            _startupNote = ex.Message;
            Status("Project startup stopped. " + ex.Message);
        }
    }
}
