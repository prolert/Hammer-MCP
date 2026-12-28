using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace HammerMcp.Shell;

public sealed record EditorDocumentChange(string Action, bool CommandDispatched, EditorDocumentSnapshot Before,
    EditorDocumentSnapshot After, bool ForegroundChanged);

/// <summary>Source 1 Hammer++ MDI commands scoped to a freshly selected process; never closes/saves, restores or focuses a window.</summary>
[SupportedOSPlatform("windows")]
public sealed partial class HammerEditorDocuments(Func<HammerProcess?> current)
{
    private const uint AbortIfHung = 0x0002, ErrorOnExit = 0x0020;
    private const uint WmMdiGetActive = 0x0229, WmMdiActivate = 0x0222, WmCommand = 0x0111;
    private Task<bool>? _pendingOpen;
    public bool OpenCommandPending => _pendingOpen is { IsCompleted: false };

    public EditorDocumentSnapshot Inspect()
    {
        var editor = Selected();
        long started = Started(editor.ProcessId);
        var frame = editor.MainWindow;
        var mdi = NativeMethods.FindWindowEx(frame, 0, "MDIClient", null);
        if (mdi == 0) throw new InvalidOperationException("The selected Hammer++ frame exposes no Source 1 MDI client.");
        long active = Send(mdi, WmMdiGetActive).ToInt64();
        var tabs = new List<EditorDocumentTab>();
        var seen = new HashSet<nint>();
        for (var child = NativeMethods.GetWindow(mdi, 5); child != 0; child = NativeMethods.GetWindow(child, 2))
        {
            if (!seen.Add(child)) throw new EditorDocumentReadChangedException("The MDI child list changed while reading it.");
            if (seen.Count > 512) throw new InvalidOperationException("The MDI child list exceeds its inspection limit.");
            long style = IntPtr.Size == 8 ? GetWindowLongPtr(child, -20).ToInt64() : GetWindowLong(child, -20);
            if ((style & 0x40) == 0 || GetParent(child) != mdi) continue; // WS_EX_MDICHILD; skip icon/helper windows.
            RequireOwner(child, editor.ProcessId);
            tabs.Add(EditorDocumentContract.FromTitle(child.ToInt64(), Text(child), child.ToInt64() == active));
        }
        var dialogs = Dialogs(frame, editor.ProcessId);
        var after = Selected();
        if (after.ProcessId != editor.ProcessId || after.MainWindow != frame || Started(after.ProcessId) != started ||
            NativeMethods.FindWindowEx(frame, 0, "MDIClient", null) != mdi)
            throw new InvalidOperationException("The selected process or MDI frame changed during inspection.");
        if (Send(mdi, WmMdiGetActive).ToInt64() != active)
            throw new EditorDocumentReadChangedException("The active MDI tab changed during inspection.");
        return new(editor.ProcessId, started, frame.ToInt64(), mdi.ToInt64(), active,
            !NativeMethods.IsWindowEnabled(frame) || dialogs.Count != 0,
            dialogs.Count == 0 ? null : dialogs[0].ToInt64(), dialogs.Count == 0 ? null : Text(dialogs[0]), tabs);
    }

    public EditorDocumentChange Activate(string path)
    {
        if (OpenCommandPending) throw new InvalidOperationException("A previous File Open command is still in flight; no new command will be dispatched.");
        var before = Inspect();
        var target = EditorDocumentContract.FindUnique(before.Tabs, path) ?? throw new InvalidOperationException("No open tab exposes that exact full .vmf path.");
        EditorDocumentContract.RequireSameObservation(before, Inspect());
        nint foreground = GetForegroundWindow();
        if (before.ActiveWindow == target.Window)
            return new("already-active", false, before, before, false);
        var pane = HammerViewportCapture.CameraPane((nint)target.Window);
        if (pane == 0) throw new InvalidOperationException("The target tab exposes no 3D camera pane to confirm Hammer++'s current-map context.");
        Send((nint)before.MdiWindow, WmMdiActivate, (nint)target.Window);
        var activated = Inspect();
        RequireActivated(before, activated, target.Window, path);
        // Same targeted view notification used by section paste: WM_MDIACTIVATE alone leaves 8873's current-map allocator stale.
        // This is a window-local message; it does not move the cursor, send global input, or set focus.
        RequireOwner(pane, before.ProcessId);
        if (HammerViewportCapture.CameraPane((nint)target.Window) != pane)
            throw new InvalidOperationException("The selected camera pane changed after tab activation; no refresh was sent.");
        Send(pane, 0x0200, 0, (48 << 16) | 48);
        var after = Inspect();
        RequireActivated(before, after, target.Window, path);
        return new("activated", true, before, after, GetForegroundWindow() != foreground);
    }

    public async Task<EditorDocumentChange> OpenAsync(string path, bool allowDialog, int timeoutMs, CancellationToken cancellationToken)
    {
        path = EditorDocumentContract.NormalizePath(path);
        if (timeoutMs is < 500 or > 30000) throw new ArgumentException("timeoutMs must be 500..30000.");
        if (OpenCommandPending) throw new InvalidOperationException("A previous File Open command is still in flight; inspect the editor before any retry.");
        var before = Inspect();
        if (EditorDocumentContract.FindUnique(before.Tabs, path) != null) return Activate(path);
        if (!File.Exists(path)) throw new FileNotFoundException("The explicit VMF to open does not exist.", path);
        EditorDocumentContract.RequireSameObservation(before, Inspect());
        nint foreground = GetForegroundWindow();
        if (!allowDialog && (foreground != (nint)before.FrameWindow || IsIconic((nint)before.FrameWindow)))
            throw new InvalidOperationException("File Open may activate its normal dialog. For a background/minimized editor, explicitly set allowDialog=true; no restore/focus call will be made.");
        cancellationToken.ThrowIfCancellationRequested();
        var watch = Stopwatch.StartNew();
        // One dispatch only. A timeout does not cause resubmission; a still-running command blocks later mutation attempts.
        _pendingOpen = Task.Run(() =>
        {
            EditorDocumentContract.RequireSameObservation(before, Inspect());
            return NativeMethods.SendMessageTimeout((nint)before.FrameWindow, WmCommand, 0xe101, 0,
                AbortIfHung | ErrorOnExit, (uint)timeoutMs, out _) != 0;
        }, CancellationToken.None);
        _ = _pendingOpen.ContinueWith(task => _ = task.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        nint ownDialog = 0;
        bool submitted = false;
        var finalReader = new EditorDocumentOpenReader();
        while (watch.ElapsedMilliseconds < timeoutMs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (submitted)
            {
                // Loading mutates the MDI Z-order. Do not enumerate/send MDI queries while File Open is in flight.
                var selected = Selected();
                if (selected.ProcessId != before.ProcessId || selected.MainWindow.ToInt64() != before.FrameWindow ||
                    Started(selected.ProcessId) != before.ProcessStartedUtcTicks ||
                    NativeMethods.FindWindowEx(selected.MainWindow, 0, "MDIClient", null).ToInt64() != before.MdiWindow)
                    throw new InvalidOperationException("The selected process or MDI frame changed while loading.");
                var loadingDialogs = Dialogs((nint)before.FrameWindow, before.ProcessId)
                    .Select(d => new EditorDocumentDialog(d.ToInt64(), Text(d))).ToArray();
                bool completed = _pendingOpen.IsCompleted;
                var final = finalReader.Read(completed, loadingDialogs, ownDialog.ToInt64(), Inspect);
                if (final != null && EditorDocumentContract.IsOpenComplete(before, final, path, ownDialog.ToInt64(), loadingDialogs,
                    completed, await _pendingOpen))
                    return new("opened", true, before, final, GetForegroundWindow() != foreground);
                await Task.Delay(50, cancellationToken);
                continue;
            }
            if (!submitted && _pendingOpen.IsCompleted)
            {
                if (!await _pendingOpen) throw new InvalidOperationException("File Open dispatch failed or timed out before filename confirmation; no retry will be made.");
                throw new InvalidOperationException("File Open dispatch ended before filename confirmation; any current dialog was left untouched.");
            }
            var observed = Inspect();
            EditorDocumentContract.RequireSameProcess(before, observed);
            EditorDocumentContract.RequirePreserved(before.Tabs, observed.Tabs);
            if (!submitted)
            {
                if (observed.ActiveWindow != before.ActiveWindow || observed.Tabs.Count != before.Tabs.Count)
                    throw new InvalidOperationException("The active map/tab set changed before File Open confirmation; no filename was confirmed.");
                var dialogs = Dialogs((nint)before.FrameWindow, before.ProcessId);
                if (dialogs.Count > 1) throw new InvalidOperationException("Several editor dialogs appeared; none was confirmed.");
                if (dialogs.Count == 1)
                {
                    ownDialog = dialogs[0];
                    string title = Text(ownDialog);
                    if (title is not ("Open" or "Открытие"))
                        throw new InvalidOperationException($"File Open produced an unrecognized dialog '{title}'; it was left untouched.");
                    nint edit = FindFilename(ownDialog);
                    if (edit != 0)
                    {
                        RequireOpenDialog(before, ownDialog);
                        SetFilename(edit, path);
                        RequireOpenDialog(before, ownDialog);
                        if (!ReadControl(edit).Equals(path, StringComparison.Ordinal))
                            throw new InvalidOperationException("File Open did not retain the exact requested path; nothing was confirmed.");
                        var accept = NativeMethods.GetDlgItem(ownDialog, 1);
                        if (accept == 0 || !ClassIs(accept, "Button") || !NativeMethods.IsWindowEnabled(accept))
                            throw new InvalidOperationException("The normal File Open confirmation control is unavailable.");
                        if (!NativeMethods.PostMessage(ownDialog, WmCommand, 1, 0))
                            throw new InvalidOperationException("File Open confirmation was not posted; no retry will be made.");
                        submitted = true;
                    }
                }
                else if (_pendingOpen.IsCompleted)
                {
                    if (!await _pendingOpen) throw new InvalidOperationException("The editor did not acknowledge File Open; its outcome is unknown. Do not retry automatically.");
                    throw new InvalidOperationException("File Open completed without an identifiable normal dialog; no filename was confirmed.");
                }
            }
            await Task.Delay(50, cancellationToken);
        }
        throw new TimeoutException("File Open was dispatched once but its final tab was not verified. A dialog/load may still be active; nothing was closed, saved, dismissed or retried. Inspect before any next action.");
    }

    private void RequireOpenDialog(EditorDocumentSnapshot before, nint dialog)
    {
        var now = Inspect();
        EditorDocumentContract.RequireOpenDialogState(before, now, dialog.ToInt64(), _pendingOpen is { IsCompleted: false });
        if (Dialogs((nint)before.FrameWindow, before.ProcessId).Count != 1 ||
            !NativeMethods.IsWindowVisible(dialog) || !NativeMethods.IsWindowEnabled(dialog))
            throw new InvalidOperationException("The editor/tab/dialog changed before filename confirmation; it was left untouched.");
    }

    private static void RequireActivated(EditorDocumentSnapshot before, EditorDocumentSnapshot after, long window, string path)
    {
        EditorDocumentContract.RequireSameProcess(before, after);
        EditorDocumentContract.RequirePreserved(before.Tabs, after.Tabs);
        var tab = EditorDocumentContract.FindUnique(after.Tabs, path);
        if (after.DialogBlocked || after.Tabs.Count != before.Tabs.Count || tab?.Window != window || after.ActiveWindow != window)
            throw new InvalidOperationException("MDI activation did not verify the exact requested document. No command will be retried.");
    }

    private HammerProcess Selected()
    {
        var editor = current() ?? throw new InvalidOperationException("No current attached editor is available.");
        RequireOwner(editor.MainWindow, editor.ProcessId);
        if (!editor.TryGetStandaloneSource1(out bool plusPlus) || !plusPlus)
            throw new InvalidOperationException("editor_document requires standalone Source 1 Hammer++ MDI windows.");
        return editor;
    }
    private static long Started(int pid) { using var process = Process.GetProcessById(pid); return process.StartTime.ToUniversalTime().Ticks; }
    private static void RequireOwner(nint window, int pid)
    {
        if (window == 0 || NativeMethods.GetWindowThreadProcessId(window, out uint owner) == 0 || owner != pid)
            throw new InvalidOperationException("A document/control window no longer belongs to the selected editor process.");
    }
    private static List<nint> Dialogs(nint frame, int pid)
    {
        var result = new List<nint>();
        NativeMethods.EnumWindows((window, _) =>
        {
            NativeMethods.GetWindowThreadProcessId(window, out uint ownerPid);
            if (ownerPid != pid || !NativeMethods.IsWindowVisible(window) || !ClassIs(window, "#32770")) return true;
            var owner = NativeMethods.GetWindow(window, 4);
            for (int depth = 0; owner != 0 && depth < 16; depth++, owner = NativeMethods.GetWindow(owner, 4))
                if (owner == frame) { result.Add(window); break; }
            return true;
        }, 0);
        return result;
    }
    private static nint FindFilename(nint dialog)
    {
        foreach (int id in new[] { 1148, 1001, 1152 })
            if (Find(dialog, id, 0) is var edit && edit != 0) return edit;
        return 0;
        static nint Find(nint parent, int id, int depth)
        {
            if (depth > 12) return 0;
            var direct = NativeMethods.GetDlgItem(parent, id);
            if (direct != 0 && ClassIs(direct, "Edit") && NativeMethods.IsWindowEnabled(direct)) return direct;
            for (var child = NativeMethods.GetWindow(parent, 5); child != 0; child = NativeMethods.GetWindow(child, 2))
                if (Find(child, id, depth + 1) is var found && found != 0) return found;
            return 0;
        }
    }
    private static unsafe void SetFilename(nint edit, string path)
    {
        // WM_SETTEXT is a system message (<WM_USER): Windows marshals this string across processes.
        // No local pointer is used with WM_DROPFILES/custom messages or clipboard ownership.
        fixed (char* text = path)
            if (Send(edit, 0x000c, 0, (nint)text) == 0) throw new InvalidOperationException("The Open dialog refused its filename.");
    }
    private static unsafe string ReadControl(nint edit)
    {
        var buffer = new char[32768];
        fixed (char* pointer = buffer)
        {
            int count = checked((int)Send(edit, 0x000d, buffer.Length, (nint)pointer));
            if (count < 0 || count >= buffer.Length - 1) throw new InvalidOperationException("The Open filename is truncated or invalid.");
            return new string(pointer, 0, count);
        }
    }
    private static unsafe string Text(nint window)
    {
        int length = NativeMethods.GetWindowTextLength(window);
        if (length is < 0 or > 32767) throw new InvalidOperationException("A document/dialog title exceeds its safe read limit.");
        var buffer = new char[length + 1];
        fixed (char* pointer = buffer)
        {
            int count = NativeMethods.GetWindowText(window, pointer, buffer.Length);
            if (count != length || NativeMethods.GetWindowTextLength(window) != length) throw new EditorDocumentReadChangedException("A document/dialog title changed while reading it.");
            return new string(pointer, 0, count);
        }
    }
    private static unsafe bool ClassIs(nint window, string name)
    {
        char* buffer = stackalloc char[128];
        int count = NativeMethods.GetClassName(window, buffer, 128);
        return new ReadOnlySpan<char>(buffer, count).Equals(name, StringComparison.OrdinalIgnoreCase);
    }
    private static nint Send(nint window, uint message, nint w = 0, nint l = 0)
    {
        if (NativeMethods.SendMessageTimeout(window, message, w, l, AbortIfHung | ErrorOnExit, 1000, out nint result) == 0)
            throw new TimeoutException("The editor did not acknowledge its window message; its outcome is unknown and will not be retried.");
        return result;
    }

    [LibraryImport("user32.dll")] private static partial nint GetForegroundWindow();
    [LibraryImport("user32.dll")] private static partial nint GetParent(nint window);
    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static partial nint GetWindowLongPtr(nint window, int index);
    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongW")] private static partial int GetWindowLong(nint window, int index);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool IsIconic(nint window);
}
