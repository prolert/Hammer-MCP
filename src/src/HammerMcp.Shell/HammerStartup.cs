using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace HammerMcp.Shell;

/// <summary>Handles only the configuration picker created by our new Hammer++ process.</summary>
[SupportedOSPlatform("windows")]
public static partial class HammerStartup
{
    [LibraryImport("user32.dll")] private static partial nint GetThreadDesktop(uint threadId);
    [LibraryImport("kernel32.dll")] private static partial uint GetCurrentThreadId();

    public static bool RunningOnDesktop(string installation)
    {
        var desktop = GetThreadDesktop(GetCurrentThreadId());
        var processes = Process.GetProcessesByName("hammerplusplus");
        try
        {
            foreach (var p in processes)
            {
                try
                {
                    if (!string.Equals(p.MainModule?.FileName, installation, StringComparison.OrdinalIgnoreCase)) continue;
                    if (desktop == 0 || p.Threads.Count == 0) return true;
                    foreach (ProcessThread t in p.Threads)
                    {
                        var other = GetThreadDesktop((uint)t.Id);
                        if (other == desktop) return true;
                    }
                }
                catch (InvalidOperationException) when (p.HasExited) { }
            }
            return false;
        }
        finally { foreach (var p in processes) p.Dispose(); }
    }

    private static unsafe string Read(nint h, bool className = false)
    {
        char* buffer = stackalloc char[256];
        int n = className ? NativeMethods.GetClassName(h, buffer, 256) : NativeMethods.GetWindowText(h, buffer, 256);
        return new string(buffer, 0, n);
    }

    private static nint Send(nint window, uint message, nint w = 0, nint l = 0)
    {
        if (NativeMethods.SendMessageTimeout(window, message, w, l, 0x22, 1500, out nint result) == 0)
            throw new TimeoutException("Hammer++ configuration dialog stopped responding.");
        return result;
    }

    private static bool Owned(nint handle, int pid) =>
        handle != 0 && NativeMethods.GetWindowThreadProcessId(handle, out uint owner) != 0 && owner == pid;

    public static unsafe bool ChooseProfile(Process started, string name, bool submitted)
    {
        if (started.HasExited) throw new InvalidOperationException("Hammer++ exited during startup.");
        var windows = new List<nint>();
        NativeMethods.EnumWindows((h, _) =>
        {
            if (Owned(h, started.Id) && NativeMethods.IsWindowVisible(h) && Read(h, true) == "#32770")
                windows.Add(h);
            return true;
        }, 0);
        foreach (var h in windows)
        {
            if (!Owned(h, started.Id) || !NativeMethods.IsWindowVisible(h)) continue;
            var label = Read(h);
            if (label is "Face Edit Sheet" or "Loading File" or "Загрузка файла" or "") continue;
            var list = NativeMethods.GetDlgItem(h, 1391);
            var ok = NativeMethods.GetDlgItem(h, 1);
            if (label is not ("Select a game configuration to use" or "Выбор конфигурации игры") ||
                !Owned(list, started.Id) || !Owned(ok, started.Id) || Read(list, true) != "ListBox" || Read(ok, true) != "Button")
                throw new InvalidOperationException($"Hammer++ is waiting at '{label}'. Inspect the dialog. No confirmation was sent to it.");
            if (submitted) continue;
            if (!NativeMethods.IsWindowEnabled(h) || Send(list, 0x018b) <= 0) continue;
            nint selected;
            fixed (char* text = name) selected = Send(list, 0x01a2, -1, (nint)text);
            if (selected < 0 || Send(list, 0x0186, selected) != selected)
                throw new InvalidOperationException("The selected game configuration was not found. The dialog remains open.");
            Send(h, 0x0111, 1391 | (1 << 16), list);
            if (started.HasExited || !Owned(h, started.Id) || !Owned(list, started.Id) || Send(list, 0x0188) != selected ||
                !NativeMethods.IsWindowEnabled(ok) || !NativeMethods.PostMessage(ok, 0x00f5, 0, 0))
                throw new InvalidOperationException("Configuration selection changed during startup.");
            submitted = true;
        }
        return submitted;
    }
}
