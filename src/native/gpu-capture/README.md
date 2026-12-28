# Optional HWND GPU viewport capture

`viewport_live(source="gpu")` explicitly opts into **Windows Graphics Capture** for the attached editor's HWND. It does not inject code, capture a monitor/desktop, restore or focus windows, synthesize activation messages, or force Hammer to draw. The normal `auto` / `capture` / `scene` routes do not start this helper.

The helper uses the supported [CreateForWindow HWND API](https://learn.microsoft.com/en-us/windows/win32/api/windows.graphics.capture.interop/nf-windows-graphics-capture-interop-igraphicscaptureiteminterop-createforwindow) and a [CreateFreeThreaded frame pool](https://learn.microsoft.com/en-us/uwp/api/windows.graphics.capture.direct3d11captureframepool.createfreethreaded). It keeps the standard OS capture border/indicator, disables cursor capture where supported, and excludes secondary windows where the OS exposes that property. Minimum runtime is Windows 10 1903; actual support is checked through `GraphicsCaptureSession.IsSupported`.

Only the selected 3D pane's client rectangle is copied from the window GPU texture to a staging texture and read back. Physical screen coordinates, DWM/window bounds, and WGC content dimensions must agree exactly; ambiguous DPI/layout/size changes are rejected. `cameraPane` is a zero-based index of visible 3D panes sorted by HWND. Without that index, exactly one visible camera pane is required.

If WGC initially reports an empty item size, the frame pool can be seeded from bounded, measured HWND dimensions. That seed is only an allocation size: the returned frame's actual `ContentSize` must still match a measured HWND frame before any crop/readback is accepted. A zero-size or unavailable compositor can still time out. Errors include item, pool, frame-content, pane and HWND/DWM dimensions to distinguish this from a crop mismatch or allocation cap.

The short-lived x64 helper accepts `WINDOW_HWND PANE_HWND PID TIMEOUT_MS`, validates window/process/child ownership, and writes one bounded `HGPU0001` cropped BGRA packet to stdout. No image or temporary capture is written to disk. Stderr contains the failure reason. The parent applies the existing blank-surface detector before returning a PNG, terminates a stuck helper after the requested deadline plus at most 2 seconds overhead, and falls back explicitly to the current native scene. The helper has no fallback to PrintWindow, desktop duplication, or a saved VMF.

A newly received WGC frame does not establish that a background or paused editor redrew its content. Minimized windows are skipped. Protected/unsupported/headless or disconnected sessions can fail or return a blank surface. HDR color accuracy and engine render freshness are not guaranteed. A visible OS capture indicator is expected. `cameraPane` controls the GPU crop only: software fallback uses the adapter's current camera, which can differ from another explicitly selected pane.

## Build and package

Run the standalone script from PowerShell, with output outside the checkout:

```powershell
./build.ps1 -OutputDirectory "$env:TEMP/hmcp-gpu-capture-build"
```

It locates MSVC x64 and a Windows SDK containing C++/WinRT, builds the helper with a static CRT and `/W4 /WX`, and runs pure crop tests that do not access a window or start WGC. Alternatively, use the standalone CMake project in this directory with a Visual Studio generator.

Package only `hmcp-gpu-capture.exe` at `native/hmcp-gpu-capture.exe` next to the app/CLI. No NuGet, C# target-framework, adapter, or host-registration change is required. Packaging is deliberately separate from injected-adapter builds. If the optional helper is absent, `source=gpu` reports that reason and uses the live-scene fallback.

The implementation was compiled with MSVC 14.44.35207, Windows SDK 10.0.26100.0, and .NET SDK 10.0.405. Capturing a real Hammer viewport remains a separate integration test.
