using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using HammerMcp.Core.Maps;
using HammerMcp.Shell;

namespace HammerMcp.Server.Tools;

[SupportedOSPlatform("windows")]
internal sealed class FrameProjections
{
    private sealed record Entry(string Id, int Pid, long Start, nint Document, string? Path, EditorProjection Value);
    private readonly Queue<Entry> _entries = new();

    internal string? Remember(HammerProcess editor, nint document, string? hex)
    {
        if (hex is not { Length: 152 }) return null;
        EditorProjection projection;
        try { projection = EditorProjection.Parse(MemoryMarshal.Cast<byte, float>(Convert.FromHexString(hex).AsSpan())); }
        catch (Exception ex) when (ex is InvalidDataException or FormatException) { return null; }
        using var process = Process.GetProcessById(editor.ProcessId);
        string id = Guid.NewGuid().ToString("N");
        lock (_entries)
        {
            if (_entries.Count == 32) _entries.Dequeue();
            _entries.Enqueue(new(id, editor.ProcessId, process.StartTime.ToUniversalTime().Ticks, document,
                editor.OpenMapPath, projection));
        }
        return id;
    }

    internal EditorProjection Resolve(string id, int pid, long started, nint document, string path)
    {
        lock (_entries)
            return _entries.FirstOrDefault(e => e.Id == id && e.Pid == pid && e.Start == started &&
                e.Document == document && string.Equals(path, e.Path, StringComparison.OrdinalIgnoreCase))?.Value ??
                throw new InvalidOperationException("Unknown projection or another document. Capture a new editor frame.");
    }
}
