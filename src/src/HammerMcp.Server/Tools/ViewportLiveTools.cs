using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using HammerMcp.Core.Images;
using HammerMcp.Shell;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HammerMcp.Server.Tools;

/// <summary>One read-only live view: actual viewport when available, otherwise software geometry from the live camera.</summary>
[McpServerToolType]
[SupportedOSPlatform("windows")]
public sealed class ViewportLiveTools(HammerTarget target, SceneTools scene)
{
    private readonly ViewportTools _viewport = new(target);
    private readonly ViewportLivePolicy _policy = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    [McpServerTool(Name = "viewport_live", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Return the real current 3D viewport when safe viewport_capture succeeds; otherwise render the unsaved native scene at the current editor camera pose through scene_render(liveScene=true). Never restores, focuses, switches or moves the editor window/camera, and never substitutes saved VMF geometry. source=auto tries PrintWindow capture and remembers failures; source=capture explicitly retries it; source=scene bypasses capture. source=gpu explicitly opts into supported HWND-only Windows Graphics Capture through a local helper (Windows 10 1903+): captures the editor HWND and copies only the selected 3D pane to CPU, without injection or desktop/monitor capture. GPU is never automatic; it retains the OS capture indicator and falls back on blank/unavailable/timeout. cameraPane selects a zero-based 3D pane ordered by HWND; omit it only when exactly one 3D pane is visible. gpuTimeoutMs=250..5000 bounds native capture plus at most 2 seconds process overhead. source=editor requests one direct D3D9 frame from the verified native editor adapter in Auto mode (one 3D pane). Only this explicit mode may render a minimized editor. Pass optional projectionId to hammer_pick(liveScene=true) with normalized screen coordinates. Sources and fallback reasons are explicitly labeled. Software fallback requires a live-scene and camera-readable adapter, matches camera pose at render start, and uses request FOV/size without verified viewport projection/roll. GPU cannot force a paused editor to redraw or guarantee freshness of its rendered content; HDR color matching is not provided. Software results retain renderId for scene_pick. Native scene geometry has no saved-VMF fallback.")]
    public async Task<CallToolResult> LiveAsync(string source = "auto", int maxSize = 1280,
        int width = 960, int height = 640, float horizontalFov = 75, bool includeHidden = false,
        bool models = true, bool textures = true, string? configName = null, int? cameraPane = null, int gpuTimeoutMs = 1500,
        CancellationToken cancellationToken = default)
    {
        if (source is not ("auto" or "capture" or "scene" or "gpu" or "editor"))
            return Error("source must be auto, capture, scene, gpu or editor.");
        if (cameraPane is < 0 or > 31 || gpuTimeoutMs is < 250 or > 5000)
            return Error("Use cameraPane 0..31 or null and gpuTimeoutMs 250..5000.");
        if (maxSize is < 128 or > 2048 || width is < 128 or > 2048 || height is < 128 or > 2048 ||
            (long)width * height > 2_100_000 || !float.IsFinite(horizontalFov) || horizontalFov is <= 1 or >= 179)
            return Error("Use maxSize/width/height 128..2048, at most 2.1M fallback pixels and horizontalFov >1..<179 degrees.");
        if (!await _gate.WaitAsync(0, cancellationToken))
            return Error("A viewport_live request is already in progress.");
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (target.SavedVmf != null)
                return Error("viewport_live requires an attached live editor; --vmf has no live camera or unsaved scene.");
            using var cameraLease = target.TryUseCamera();
            if (cameraLease == null)
                return Error("Another tool is using the editor camera; retry when it finishes.");
            var editor = target.Current() ?? throw new InvalidOperationException("No Hammer is attached.");
            string binding = Bind(editor);
            bool minimized = OperatingSystem.IsWindows() && HammerViewportCapture.IsMinimized(editor);
            var choice = _policy.Choose(binding, source, minimized);
            string? fallbackReason = choice.Reason;
            bool attemptedCapture = false;
            if (choice.AttemptCapture)
            {
                attemptedCapture = true;
                CallToolResult captured;
                try
                {
                    if (source == "editor")
                    {
                        if (cameraPane is > 0) return Error("Direct render requires a single 3D pane.");
                        captured = await EditorFrameAsync(target, editor, maxSize, cancellationToken);
                    }
                    else if (source == "gpu")
                    {
                        var gpu = await HammerViewportCapture.CaptureGpuAsync(editor, maxSize, cameraPane, gpuTimeoutMs, cancellationToken);
                        captured = new()
                        {
                            Content =
                            [
                                new TextContentBlock { Text = JsonSerializer.Serialize(new
                                {
                                    captureBackend = "Windows.Graphics.Capture.CreateForWindow", gpu.PaneIndex, gpu.PaneCount,
                                    gpu.RawWidth, gpu.RawHeight, gpu.FrameTime100ns, width = gpu.Image.Width, height = gpu.Image.Height,
                                    crop = "selected 3D pane client area", osCaptureIndicator = "retained",
                                }) },
                                ImageContentBlock.FromBytes(gpu.Image.Png, "image/png"),
                            ],
                        };
                    }
                    else captured = await _viewport.CaptureAsync("3d", maxSize, cancellationToken);
                }
                catch (Exception e) when (Expected(e)) { captured = Error(e.Message); }
                cancellationToken.ThrowIfCancellationRequested();
                EnsureBinding(binding);
                if (captured.IsError != true && captured.Content.OfType<ImageContentBlock>().Any())
                {
                    if (source is "auto" or "capture") _policy.CaptureSucceeded(binding);
                    return Prepend(captured, new
                    {
                        ok = true,
                        source = source == "editor" ? "editor_d3d9" : source == "gpu" ? "windows_graphics_capture" : "viewport_capture",
                        requestedSource = source,
                        fallback = false,
                        attemptedCapture,
                        minimized,
                        actualViewport = true,
                        cameraPose = "actual viewport",
                        projection = "actual viewport",
                        limitations = source == "editor" ? new[] { "Single 3D pane. GPU back-buffer availability depends on the editor build and driver." } : source == "gpu"
                            ? new[] { "HWND-only WGC crop; no injection or desktop/monitor readback.", "The OS capture indicator remains enabled; HDR color accuracy is not guaranteed.", "A newly received WGC frame does not prove that a paused/background editor redrew its content." }
                            : new[] { "Window capture inherits viewport_capture visibility and blank-surface checks." },
                    });
                }
                fallbackReason = string.Join(" ", captured.Content.OfType<TextContentBlock>().Select(c => c.Text));
                if (string.IsNullOrWhiteSpace(fallbackReason)) fallbackReason = "Viewport capture returned no usable image.";
                if (source is "auto" or "capture") _policy.CaptureFailed(binding, fallbackReason);
            }
            cancellationToken.ThrowIfCancellationRequested();
            // eye/target intentionally omitted: SceneTools reads the native current camera.
            // liveScene=true is mandatory here; failures remain failures without saved geometry fallback.
            var rendered = scene.Render(width: width, height: height, fov: horizontalFov,
                includeHidden: includeHidden, configName: configName, models: models, textures: textures,
                liveScene: true, cancellationToken: cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            EnsureBinding(binding);
            bool success = rendered.IsError != true && rendered.Content.OfType<ImageContentBlock>().Any();
            return Prepend(rendered, new
            {
                ok = success,
                source = "scene_render",
                geometrySource = "unsaved native scene",
                requestedSource = source,
                fallback = true,
                fallbackReason,
                attemptedCapture,
                minimized,
                actualViewport = false,
                cameraPose = "native position and forward at render start",
                projectionMatched = false,
                horizontalFov,
                width,
                height,
                limitations = new[]
                {
                    "Software scene preview, not a captured viewport or direct Hammer render.",
                    "Camera pose is matched; FOV, aspect and roll are not verified against the viewport.",
                    "cameraPane selects only the GPU crop; fallback uses the adapter's current camera, which can differ from another selected pane.",
                    "No baked lighting, shaders, sky or transparent material simulation; assets may be unavailable.",
                    "Native scene geometry has no saved-VMF fallback; capture failures are remembered until source=capture retries.",
                },
            });
        }
        catch (Exception e) when (Expected(e)) { return Error(e.Message); }
        finally { _gate.Release(); }
    }

    // Caller owns the shared camera lease for the complete view or tour.
    internal static async Task<CallToolResult> EditorFrameAsync(HammerTarget target, HammerProcess editor,
        int maxSize, CancellationToken cancellationToken)
    {
        if (target.Adapter is not { CanRenderFrame: true } adapter)
            throw new InvalidOperationException("Require hammer_status.adapter.editorFrame.");
        var document = new HammerBrushWindow(editor).Document;
        var result = await adapter.EditorFrameAsync(document, maxSize, cancellationToken);
        if ((string?)result["type"] != "editor_frame")
            throw new InvalidOperationException((string?)result["message"] ?? "Editor rendering was refused.");
        int w = (int?)result["width"] ?? 0, h = (int?)result["height"] ?? 0;
        if (w is < 1 or > 8192 || h is < 1 or > 8192 || (long)w * h > GpuCaptureFrame.MaxPixels ||
            (string?)result["bgra"] is not { } pixels || pixels.Length != w * h * 8)
            throw new InvalidOperationException("Invalid direct render dimensions.");
        if (new HammerBrushWindow(editor).Document != document || !ReferenceEquals(target.Adapter, adapter) || target.Control.Paused)
            throw new InvalidOperationException("Document or adapter changed during direct rendering.");
        var image = HammerViewportCapture.EncodeGpu(new(w, h, Convert.FromHexString(pixels), 0), maxSize, "Editor D3D9");
        return new()
        {
            Content =
            [
                new TextContentBlock { Text = JsonSerializer.Serialize(new
                {
                    projectionId = target.Projections.Remember(editor, document, (string?)result["projection"]),
                    captureBackend = "Hammer++ Direct3D9", rawWidth = (int?)result["rawWidth"] ?? w,
                    rawHeight = (int?)result["rawHeight"] ?? h, width = image.Width, height = image.Height
                }) },
                ImageContentBlock.FromBytes(image.Png, "image/png"),
            ],
        };
    }

    private static string Bind(HammerProcess editor)
    {
        using var process = Process.GetProcessById(editor.ProcessId);
        return FormattableString.Invariant($"{editor.ProcessId}:{process.StartTime.ToUniversalTime().Ticks}:{editor.MainWindow}:{editor.OpenMapPath}");
    }

    private void EnsureBinding(string before)
    {
        var editor = target.Current() ?? throw new InvalidOperationException("The attached editor disappeared during the live view.");
        if (Bind(editor) != before)
            throw new InvalidOperationException("The attached process or active map changed during the live view; frame discarded.");
    }

    private static CallToolResult Prepend(CallToolResult result, object metadata) => new()
    {
        IsError = result.IsError,
        Content = [new TextContentBlock { Text = JsonSerializer.Serialize(metadata) }, .. result.Content],
    };

    private static CallToolResult Error(string message) => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = message }],
    };

    private static bool Expected(Exception e) => e is InvalidOperationException or InvalidDataException or IOException or TimeoutException or
        ArgumentException or UnauthorizedAccessException or NotSupportedException or FormatException or OverflowException or
        JsonException or ExternalException or System.ComponentModel.Win32Exception;
}
