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
    [Description("Return the real current 3D viewport when safe viewport_capture succeeds; otherwise render the unsaved native scene at the current editor camera pose through scene_render(liveScene=true). Never restores, focuses, switches or moves the editor window/camera, and never substitutes saved VMF geometry. source=auto tries viewport capture once per healthy editor binding and remembers blank/unavailable/time-out failures; subsequent auto calls skip the heavy capture. source=scene always bypasses window capture; source=capture explicitly retries it, still falling back if unavailable. Minimized editors skip capture in every mode. Actual viewport and software fallback are explicitly labeled. Fallback requires a live-scene and camera-readable adapter; it matches camera position/direction at render start, while horizontalFov and width/height come from this request and projection/roll are not verified against the viewport. It is not a screenshot: lighting, sky, transparency and engine effects differ. Software results retain renderId for scene_pick. Optional models/textures load game assets as scene_render does; native scene geometry has no disk fallback.")]
    public async Task<CallToolResult> LiveAsync(string source = "auto", int maxSize = 1280,
        int width = 960, int height = 640, float horizontalFov = 75, bool includeHidden = false,
        bool models = true, bool textures = true, string? configName = null,
        CancellationToken cancellationToken = default)
    {
        if (source is not ("auto" or "capture" or "scene"))
            return Error("source must be auto, capture or scene.");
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
                try { captured = await _viewport.CaptureAsync("3d", maxSize, cancellationToken); }
                catch (Exception e) when (Expected(e)) { captured = Error(e.Message); }
                cancellationToken.ThrowIfCancellationRequested();
                EnsureBinding(binding);
                if (captured.IsError != true && captured.Content.OfType<ImageContentBlock>().Any())
                {
                    _policy.CaptureSucceeded(binding);
                    return Prepend(captured, new
                    {
                        ok = true,
                        source = "viewport_capture",
                        requestedSource = source,
                        fallback = false,
                        attemptedCapture,
                        minimized,
                        actualViewport = true,
                        cameraPose = "actual viewport",
                        projection = "actual viewport",
                        limitations = new[] { "Window capture inherits viewport_capture visibility and blank-surface checks." },
                    });
                }
                fallbackReason = string.Join(" ", captured.Content.OfType<TextContentBlock>().Select(c => c.Text));
                if (string.IsNullOrWhiteSpace(fallbackReason)) fallbackReason = "Viewport capture returned no usable image.";
                _policy.CaptureFailed(binding, fallbackReason);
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
                    "No baked lighting, shaders, sky or transparent material simulation; assets may be unavailable.",
                    "Native scene geometry has no saved-VMF fallback; capture failures are remembered until source=capture retries.",
                },
            });
        }
        catch (Exception e) when (Expected(e)) { return Error(e.Message); }
        finally { _gate.Release(); }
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

    private static bool Expected(Exception e) => e is InvalidOperationException or IOException or TimeoutException or
        ArgumentException or UnauthorizedAccessException or NotSupportedException or FormatException or OverflowException or
        JsonException or ExternalException or System.ComponentModel.Win32Exception;
}
