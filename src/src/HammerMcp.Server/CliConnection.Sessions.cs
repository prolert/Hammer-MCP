using System.Globalization;
using System.Runtime.Versioning;
using HammerMcp.Core.Connection;
using HammerMcp.Shell;

namespace HammerMcp.Server;

[SupportedOSPlatform("windows")]
public sealed partial class CliConnection
{
    private readonly SemaphoreSlim _connectionGate = new(1, 1);
    // AppContext.BaseDirectory is the directory of the CLI, including single-file deployments.
    private readonly ProjectPreference _preference = new(Path.GetFullPath(AppContext.BaseDirectory));
    private ProjectBinding? _remembered;
    private string? _preferenceError;
    private AutoAttachCandidate? _preferred;

    private static bool SessionError(Exception ex) => ex is IOException or InvalidOperationException or
        InvalidDataException or ArgumentException or UnauthorizedAccessException or TimeoutException or
        System.ComponentModel.Win32Exception or NotSupportedException;

    private static EditorInstance[] Editors()
    {
        var result = new List<EditorInstance>();
        foreach (var editor in HammerProcess.List(allProcesses: false))
        {
            if (editor.IsSource2 || editor.MainWindow == 0 || !editor.HasShellChannel ||
                Candidate(editor, true) is not { } identity) continue;
            result.Add(new(identity, editor.OpenMapPath));
        }
        return result.ToArray();
    }

    internal async Task<object> SessionsAsync(string action, int? pid, string? started, string? expectedMap,
        bool remember, string? configName, bool preview, bool? autoStart, CancellationToken cancel)
    {
        await _connectionGate.WaitAsync(cancel);
        try
        {
            if (!ReferenceEquals(target.Sessions, this) || !auto || requestedPid != null || target.Control.Paused)
                return new { ok = false, error = "An active local --auto session is required." };
            if (action == "list")
                return new
                {
                    ok = true, target.AttachedPid, current = target.Current()?.OpenMapPath,
                    pinned = target.PinnedProject, remembered = _remembered, preferenceError = _preferenceError, startupNote = _startupNote,
                    editors = Editors().Select(e => new
                    {
                        pid = e.Process.ProcessId, started = e.Process.StartedUtcTicks.ToString(CultureInfo.InvariantCulture),
                        e.Process.ExePath, openMap = e.ActiveMap
                    })
                };
            if (target.ActiveOperations != 0 || target.Changes.Busy || target.Changes.AskUser)
                return new { ok = false, error = "Session busy or waiting for approval." };
            if (action == "restore")
            {
                if (_remembered is not { } projectToRestore || !projectToRestore.Matches(expectedMap))
                    return new { ok = false, error = "Restore requires the full expectedMap of an already remembered document." };
                return await RestoreAsync(projectToRestore, configName, preview, autoStart, cancel);
            }
            if (action == "forget")
            {
                _preference.Forget();
                _preferenceError = null;
                _remembered = null;
                return new { ok = true, message = "Forgot startup preference. Current session selection is unchanged." };
            }
            bool locating = action == "locate";
            if ((!locating && action != "select") || pid is not > 0 || (!locating && string.IsNullOrEmpty(expectedMap)) ||
                !long.TryParse(started, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks))
                return new { ok = false, error = "Use list, restore, select or locate with pid/started/expectedMap from list, or forget." };
            var editor = Editors().SingleOrDefault(e => e.Process.ProcessId == pid && e.Process.StartedUtcTicks == ticks);
            if (editor == null || !string.Equals(expectedMap, editor.ActiveMap, StringComparison.OrdinalIgnoreCase))
                return new { ok = false, error = "Editor or active map changed. List current sessions again." };
            if (locating && (remember || _remembered?.CanLocate(editor) != true))
                return new { ok = false, error = "Locate requires an existing preference for this installation. Omit remember." };
            var project = locating ? _remembered! : ProjectBinding.Create(editor.Process.ExePath, expectedMap!);
            if (!File.Exists(project.Map)) return new { ok = false, error = "The selected VMF is missing." };
            bool switching = _attached?.SameProcess(editor.Process) != true;
            if (switching)
            {
                if (target.Adapter is { } link) await link.ReleaseConnectionAsync();
                target.Detach();
                _attached = _adapterAttempted = _adapterConnected = null;
            }
            var fresh = Editors().SingleOrDefault(e => editor.Process.SameProcess(e.Process));
            if (fresh == null || !string.Equals(expectedMap, fresh.ActiveMap, StringComparison.OrdinalIgnoreCase))
                return new { ok = false, error = "Editor changed during selection. Inspect editor_session." };
            _preferenceError = null;
            _preferred = editor.Process;
            target.PinnedProject = project;
            if (locating && !project.Matches(fresh.ActiveMap))
            {
                // Bind only the tab controller until the exact project becomes active.
                if (switching || target.AttachedPid == null)
                {
                    target.Attach(editor.Process.ProcessId);
                    _attached = editor.Process;
                }
                return new { ok = true, pid, waitingFor = project.Map, message = "Inspect editor_document and activate the remembered VMF. Map operations remain blocked until it is active." };
            }
            await RefreshCoreAsync(cancel, exact: true);
            var active = target.Current();
            bool matched = active != null && Candidate(active, true) is { } current &&
                editor.Process.SameProcess(current) && project.Matches(active.OpenMapPath);
            if (matched && remember)
            {
                _preference.Save(project);
                _remembered = project;
            }
            return new
            {
                ok = matched, pid = target.AttachedPid, openMap = active?.OpenMapPath,
                adapterConnected = target.Adapter?.Connected == true, remembered = _remembered,
                message = matched ? "Selected the open document. Check hammer_status before editing." :
                    "Waiting for an exact match. Recheck editor_session before editing."
            };
        }
        catch (Exception ex) when (SessionError(ex)) { return new { ok = false, error = ex.Message }; }
        finally { _connectionGate.Release(); }
    }
}
