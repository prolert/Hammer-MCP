using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace HammerMcp.Shell;

/// <summary>Normal child-process creation, optionally on an owned non-input Windows desktop. Never terminates a process.</summary>
[SupportedOSPlatform("windows")]
public static class DesktopProcessLauncher
{
    public static DesktopProcessLease Start(string executable, IReadOnlyList<string> arguments, bool hiddenDesktop = false,
        string? desktopName = null, string? workingDirectory = null)
    {
        if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable)) throw new ArgumentException("Supply an existing executable by full path.");
        if (arguments.Any(a => a.Contains('\0'))) throw new ArgumentException("Process arguments cannot contain NUL.");
        string command = Quote(executable) + string.Concat(arguments.Select(a => " " + Quote(a)));
        if (command.Length > 30000) throw new ArgumentException("The command line exceeds its budget.");
        DesktopHandle? desktop = null;
        if (hiddenDesktop)
        {
            if (desktopName is null)
            {
                desktopName = "HammerMcp_Playtest_" + Guid.NewGuid().ToString("N");
                desktop = CreateDesktopW(desktopName, null, 0, 0, 0x1ff, 0);
            }
            else
            {
                if (!desktopName.StartsWith("HammerMcp_", StringComparison.Ordinal) || desktopName.Length > 100 ||
                    desktopName.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_')) throw new ArgumentException("Use an owned HammerMcp desktop name.");
                desktop = OpenDesktopW(desktopName, 0, false, 0x1ff);
            }
            if (desktop.IsInvalid) { int error = Marshal.GetLastWin32Error(); desktop.Dispose(); throw new Win32Exception(error, "Could not open an isolated desktop."); }
        }
        else if (desktopName is not null) throw new ArgumentException("A desktop name requires hiddenDesktop=true.");
        try
        {
            var start = new StartupInfo { cb = Marshal.SizeOf<StartupInfo>(), lpDesktop = hiddenDesktop ? "winsta0\\" + desktopName : null };
            if (!CreateProcessW(executable, new StringBuilder(command), 0, 0, false, 0x400, 0,
                workingDirectory ?? Path.GetDirectoryName(executable), ref start, out var created))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not launch the selected application.");
            using var thread = new KernelHandle(created.hThread, true);
            var process = new KernelHandle(created.hProcess, true);
            if (!GetProcessTimes(process, out long started, out _, out _, out _))
            { int error = Marshal.GetLastWin32Error(); process.Dispose(); throw new Win32Exception(error, "Cannot identify the newly launched process."); }
            return new(process, desktop, checked((int)created.dwProcessId), DateTime.FromFileTimeUtc(started).Ticks, desktopName);
        }
        catch { desktop?.Dispose(); throw; }
    }

    /// <summary>Windows CRT argument quoting, including empty strings and trailing slashes.</summary>
    public static string Quote(string value)
    {
        if (value.Contains('\0')) throw new ArgumentException("Arguments cannot contain NUL.");
        if (value.Length > 0 && !value.Any(c => char.IsWhiteSpace(c) || c == '"')) return value;
        var result = new StringBuilder("\"");
        int slashes = 0;
        foreach (char c in value)
        {
            if (c == '\\') { slashes++; continue; }
            result.Append('\\', c == '"' ? 2 * slashes + 1 : slashes).Append(c);
            slashes = 0;
        }
        return result.Append('\\', 2 * slashes).Append('"').ToString();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        internal int cb;
        internal string? lpReserved, lpDesktop, lpTitle;
        internal uint dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        internal ushort wShowWindow, cbReserved2;
        internal nint lpReserved2, hStdInput, hStdOutput, hStdError;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation { internal nint hProcess, hThread; internal uint dwProcessId, dwThreadId; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(string application, StringBuilder command, nint processAttributes, nint threadAttributes,
        bool inheritHandles, uint flags, nint environment, string? currentDirectory, ref StartupInfo startup, out ProcessInformation info);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(KernelHandle process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern DesktopHandle CreateDesktopW(string name, string? device, nint mode, uint flags, uint access, nint attributes);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern DesktopHandle OpenDesktopW(string name, uint flags, bool inherit, uint access);
}

[SupportedOSPlatform("windows")]
public sealed class DesktopProcessLease : IDisposable
{
    private readonly KernelHandle _process;
    private readonly DesktopHandle? _desktop;
    internal DesktopProcessLease(KernelHandle process, DesktopHandle? desktop, int pid, long ticks, string? desktopName)
        => (_process, _desktop, ProcessId, ProcessStartedUtcTicks, DesktopName) = (process, desktop, pid, ticks, desktopName);
    public int ProcessId { get; }
    public long ProcessStartedUtcTicks { get; }
    public string? DesktopName { get; }
    public bool HiddenDesktop => DesktopName is not null;
    public bool HasExited => ExitCode is not null;
    public int? ExitCode
    {
        get
        {
            if (_process.IsClosed) throw new ObjectDisposedException(nameof(DesktopProcessLease));
            if (!GetExitCodeProcess(_process, out uint code)) throw new Win32Exception(Marshal.GetLastWin32Error());
            return code == 259 ? null : unchecked((int)code);
        }
    }
    /// <summary>Release owned handles only. The launched application keeps running.</summary>
    public void Dispose() { _process.Dispose(); _desktop?.Dispose(); }
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(KernelHandle process, out uint code);
}

[SupportedOSPlatform("windows")]
internal sealed class KernelHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    internal KernelHandle(nint value, bool owns) : base(owns) => SetHandle(value);
    protected override bool ReleaseHandle() => CloseHandle(handle);
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);
}
[SupportedOSPlatform("windows")]
internal sealed class DesktopHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public DesktopHandle() : base(true) { }
    protected override bool ReleaseHandle() => CloseDesktop(handle);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseDesktop(nint desktop);
}
