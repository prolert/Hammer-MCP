using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using HammerMcp.Core.Images;

namespace HammerMcp.Shell;

public sealed record HammerGpuViewport(HammerViewportImage Image, int PaneIndex, int PaneCount,
    int RawWidth, int RawHeight, long FrameTime100ns);

[SupportedOSPlatform("windows")]
public static partial class HammerViewportCapture
{
    private static int _gpuCaptureInProgress;

    /// <summary>Explicit HWND-only WGC capture through a bounded local process; no PrintWindow, desktop or redraw fallback.</summary>
    public static async Task<HammerGpuViewport> CaptureGpuAsync(HammerProcess editor, int maxSize = 1280,
        int? cameraPane = null, int timeoutMs = 1500, CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18362))
            throw new NotSupportedException("HWND Windows Graphics Capture requires Windows 10 version 1903 or later.");
        if (maxSize is < 128 or > 2048 || timeoutMs is < 250 or > 5000 || cameraPane is < 0 or > 31)
            throw new ArgumentException("Use maxSize 128..2048, timeoutMs 250..5000 and cameraPane 0..31 or null.");
        if (Interlocked.CompareExchange(ref _gpuCaptureInProgress, 1, 0) != 0)
            throw new InvalidOperationException("A GPU viewport capture is already in progress.");
        Process? helper = null;
        bool releaseGate = true;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var window = editor.MainWindow;
            if (window == 0 || !editor.TryGetStandaloneSource1(out _))
                throw new InvalidOperationException("GPU viewport capture requires standalone Source 1 Hammer/Hammer++.");
            if (IsIconic(window))
                throw new InvalidOperationException("GPU viewport capture skipped: the editor is minimized; it was not restored.");
            var document = HammerBrushWindow.ActiveDocument(window);
            if (document == 0 || IsIconic(document) || !NativeMethods.IsWindowVisible(document))
                throw new InvalidOperationException("GPU capture needs a visible map document; no window was restored.");
            var panes = new List<nint>();
            EnumChildWindows(document, (pane, _) =>
            {
                if (NativeMethods.IsWindowVisible(pane) && ViewKind(pane) == HammerViewportKind.Camera) panes.Add(pane);
                return true;
            }, 0);
            panes.Sort();
            if (panes.Count == 0 || cameraPane == null && panes.Count != 1)
                throw new InvalidOperationException($"GPU capture found {panes.Count} visible 3D panes; supply cameraPane to select one when multiple are open.");
            int paneIndex = cameraPane ?? 0;
            if (paneIndex >= panes.Count)
                throw new ArgumentException($"cameraPane {paneIndex} is absent; {panes.Count} visible 3D panes are available.");
            var selected = panes[paneIndex];
            var executable = Path.Combine(AppContext.BaseDirectory, "native", "hmcp-gpu-capture.exe");
            if (!File.Exists(executable))
                throw new FileNotFoundException("Optional WGC helper is not installed at native/hmcp-gpu-capture.exe; no WGC session was started.", executable);
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardErrorEncoding = System.Text.Encoding.UTF8,
                WorkingDirectory = Path.GetDirectoryName(executable)!,
            };
            static string Handle(nint value) => unchecked((ulong)(nuint)value).ToString(CultureInfo.InvariantCulture);
            start.ArgumentList.Add(Handle(window)); start.ArgumentList.Add(Handle(selected));
            start.ArgumentList.Add(editor.ProcessId.ToString(CultureInfo.InvariantCulture));
            start.ArgumentList.Add(timeoutMs.ToString(CultureInfo.InvariantCulture));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            // The helper has its own deadline; this also bounds startup, driver hangs and process cleanup.
            timeout.CancelAfter(timeoutMs + 1500);
            helper = Process.Start(start) ?? throw new InvalidOperationException("The local GPU capture helper did not start.");
            var pixels = GpuCaptureFrame.ReadAsync(helper.StandardOutput.BaseStream,
                unchecked((ulong)(nuint)window), unchecked((ulong)(nuint)selected), timeout.Token);
            var errors = ReadGpuErrors(helper.StandardError, timeout.Token);
            ObserveGpuTask(pixels);
            ObserveGpuTask(errors);
            GpuCaptureFrame frame;
            try
            {
                await helper.WaitForExitAsync(timeout.Token);
                string problem = await errors;
                if (helper.ExitCode != 0)
                {
                    // A refusing helper emits no pixels; observe that reader before reporting its useful reason.
                    try { await pixels; } catch (IOException) { }
                    throw new InvalidOperationException("Windows Graphics Capture unavailable: " + problem.Trim());
                }
                frame = await pixels;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("GPU viewport capture exceeded its deadline; the local helper was stopped.");
            }
            finally
            {
                timeout.Cancel();
                // Close a stuck WGC/D3D process rather than leaving an uncancellable host capture thread.
                try { if (!helper.HasExited) helper.Kill(entireProcessTree: true); }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                using var cleanup = new CancellationTokenSource(500);
                try { await helper.WaitForExitAsync(cleanup.Token); }
                catch (Exception e) when (e is OperationCanceledException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // Fail closed if this process cannot be stopped: later calls must not accumulate GPU workers.
                    releaseGate = false;
                    throw new InvalidOperationException($"GPU helper {helper.Id} did not confirm termination; GPU capture is disabled until this server restarts.", e);
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (HammerBrushWindow.ActiveDocument(window) != document || IsIconic(window) ||
                !NativeMethods.IsWindowVisible(selected) || ViewKind(selected) != HammerViewportKind.Camera)
                throw new InvalidOperationException("The active map or selected 3D pane changed during GPU capture; frame discarded.");
            var image = EncodeGpu(frame, maxSize, "3D GPU (WGC)");
            return new(image, paneIndex, panes.Count, frame.Width, frame.Height, frame.FrameTime100ns);
        }
        finally
        {
            helper?.Dispose();
            if (releaseGate) Volatile.Write(ref _gpuCaptureInProgress, 0);
        }
    }

    private static async Task<string> ReadGpuErrors(StreamReader reader, CancellationToken cancellationToken)
    {
        var buffer = new char[1024];
        var text = new System.Text.StringBuilder();
        int count;
        while ((count = await reader.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (text.Length + count > 8192) throw new InvalidDataException("GPU helper error response exceeded its limit.");
            text.Append(buffer, 0, count);
        }
        return text.ToString();
    }

    private static void ObserveGpuTask(Task task) => _ = task.ContinueWith(
        completed => _ = completed.Exception, CancellationToken.None,
        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    public static HammerViewportImage EncodeGpu(GpuCaptureFrame frame, int maxSize, string label)
    {
        if (frame.Width is < 1 or > 8192 || frame.Height is < 1 or > 8192 ||
            (long)frame.Width * frame.Height > GpuCaptureFrame.MaxPixels ||
            frame.Bgra.Length != frame.Width * frame.Height * 4 || maxSize is < 128 or > 2048)
            throw new InvalidDataException("Invalid GPU frame dimensions or payload.");
        if (frame.IsBlank())
            throw new InvalidOperationException("GPU capture returned a blank or near-empty 3D surface; no GPU image was returned.");
        using var bitmap = new Bitmap(frame.Width, frame.Height, PixelFormat.Format32bppRgb);
        var locked = bitmap.LockBits(new Rectangle(0, 0, frame.Width, frame.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        try
        {
            for (int row = 0; row < frame.Height; row++)
                Marshal.Copy(frame.Bgra, row * frame.Width * 4, locked.Scan0 + row * locked.Stride, frame.Width * 4);
        }
        finally { bitmap.UnlockBits(locked); }
        HammerViewportImage image;
        if (Math.Max(frame.Width, frame.Height) <= maxSize) image = Encode(bitmap, label);
        else
        {
            double ratio = maxSize / (double)Math.Max(frame.Width, frame.Height);
            using var scaled = new Bitmap(Math.Max(1, (int)Math.Round(frame.Width * ratio)), Math.Max(1, (int)Math.Round(frame.Height * ratio)), PixelFormat.Format32bppRgb);
            using (var graphics = Graphics.FromImage(scaled))
            {
                graphics.InterpolationMode = InterpolationMode.HighQualityBilinear;
                graphics.DrawImage(bitmap, 0, 0, scaled.Width, scaled.Height);
            }
            image = Encode(scaled, label);
        }
        return image;
    }
}
