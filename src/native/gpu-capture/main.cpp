// HWND-only Windows Graphics Capture. No injection, desktop duplication, monitor capture or file output.
#include <windows.h>
#include <dwmapi.h>
#include <d3d11.h>
#include <dxgi.h>
#include <windows.graphics.capture.interop.h>
#include <windows.graphics.directx.direct3d11.interop.h>
#include <winrt/Windows.Foundation.Metadata.h>
#include <winrt/Windows.Graphics.Capture.h>
#include <winrt/Windows.Graphics.DirectX.Direct3D11.h>
#include <winrt/Windows.Graphics.DirectX.h>
#include <cerrno>
#include <cwchar>
#include <iostream>
#include <limits>
#include <string>
#include <vector>
#include "capture_crop.h"

using namespace winrt;
using namespace winrt::Windows::Graphics;
using namespace winrt::Windows::Graphics::Capture;
using namespace winrt::Windows::Graphics::DirectX;
using namespace winrt::Windows::Graphics::DirectX::Direct3D11;

namespace {
template<class F> struct ScopeExit {
    F action;
    ~ScopeExit() { action(); }
};
template<class F> ScopeExit(F) -> ScopeExit<F>;
struct Geometry {
    hmcp::gpu::Rect window, pane, crop;
    bool operator==(const Geometry&) const = default;
};
struct Layout {
    std::vector<hmcp::gpu::Rect> frames;
    hmcp::gpu::Rect pane;
    bool operator==(const Layout&) const = default;
};

void require_window(HWND window, HWND pane, DWORD pid) {
    DWORD owner = 0, paneOwner = 0;
    GetWindowThreadProcessId(window, &owner);
    GetWindowThreadProcessId(pane, &paneOwner);
    if (!pid || owner != pid || paneOwner != pid || !IsWindow(window) || !IsWindow(pane) || !IsChild(window, pane))
        throw std::invalid_argument("Capture HWND and camera pane no longer belong to the requested editor.");
    if (IsIconic(window) || !IsWindowVisible(window) || !IsWindowVisible(pane))
        throw std::invalid_argument("GPU capture unavailable: editor/pane is minimized or not visible; no window was restored.");
}

hmcp::gpu::Rect rect(RECT value) { return {value.left, value.top, value.right, value.bottom}; }

Layout layout(HWND window, HWND pane) {
    RECT visible{}, outer{}, client{};
    std::vector<hmcp::gpu::Rect> candidates;
    if (SUCCEEDED(DwmGetWindowAttribute(window, DWMWA_EXTENDED_FRAME_BOUNDS, &visible, sizeof(visible))))
        candidates.push_back(rect(visible));
    if (GetWindowRect(window, &outer)) candidates.push_back(rect(outer));
    if (!GetClientRect(pane, &client)) throw_last_error();
    POINT origin{};
    if (!ClientToScreen(pane, &origin)) throw_last_error();
    hmcp::gpu::Rect selected{origin.x, origin.y, origin.x + client.right, origin.y + client.bottom};
    return {candidates, selected};
}

Geometry geometry(const Layout& value, int width, int height) {
    auto frame = hmcp::gpu::resolve_frame(width, height, value.frames);
    return {frame, value.pane, hmcp::gpu::crop(frame, value.pane)};
}

std::string describe(const Layout& value, int itemWidth, int itemHeight, int poolWidth, int poolHeight,
    int contentWidth = 0, int contentHeight = 0) {
    auto size = [](auto width, auto height) { return std::to_string(width) + "x" + std::to_string(height); };
    std::string result = "item=" + size(itemWidth, itemHeight) + "; pool=" + size(poolWidth, poolHeight) +
        "; content=" + size(contentWidth, contentHeight) + "; pane=" + size(value.pane.width(), value.pane.height()) + "; HWND/DWM=";
    for (const auto& frame : value.frames) result += size(frame.width(), frame.height()) + ",";
    return result;
}

std::uint64_t number(const wchar_t* text) {
    if (!text || !*text) throw std::invalid_argument("Invalid numeric capture argument.");
    for (auto p = text; *p; ++p) if (*p < L'0' || *p > L'9') throw std::invalid_argument("Invalid numeric capture argument.");
    wchar_t* end = nullptr;
    errno = 0;
    auto value = std::wcstoull(text, &end, 10);
    if (errno == ERANGE || !end || *end) throw std::invalid_argument("Capture argument overflow.");
    return value;
}

void write_bytes(const void* data, std::size_t length) {
    auto bytes = static_cast<const std::uint8_t*>(data);
    while (length) {
        DWORD written = 0;
        const auto count = static_cast<DWORD>((std::min)(length, std::size_t(1'048'576)));
        if (!WriteFile(GetStdHandle(STD_OUTPUT_HANDLE), bytes, count, &written, nullptr) || !written) throw_last_error();
        bytes += written;
        length -= written;
    }
}

template<class T> void scalar(T value) { write_bytes(&value, sizeof(value)); }

void capture(HWND window, HWND pane, DWORD pid, DWORD timeout, std::string& diagnostics) {
    require_window(window, pane, pid);
    init_apartment(apartment_type::multi_threaded);
    if (!GraphicsCaptureSession::IsSupported()) throw std::runtime_error("Windows Graphics Capture is not supported on this system/session.");
    // Physical HWND/crop pixels; never infer a scale from a guessed DPI ratio.
    auto previousDpi = SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    if (!previousDpi) throw_last_error();
    auto restoreDpi = ScopeExit([&] { SetThreadDpiAwarenessContext(previousDpi); });
    const auto deadline = GetTickCount64() + timeout;
    auto interop = get_activation_factory<GraphicsCaptureItem, IGraphicsCaptureItemInterop>();
    GraphicsCaptureItem item{nullptr};
    check_hresult(interop->CreateForWindow(window, guid_of<GraphicsCaptureItem>(), put_abi(item)));
    const auto size = item.Size();
    const auto beforeLayout = layout(window, pane);
    diagnostics = describe(beforeLayout, size.Width, size.Height, 0, 0);
    const auto seed = hmcp::gpu::pool_size(size.Width, size.Height, beforeLayout.frames);
    auto poolSize = SizeInt32{seed.width, seed.height};
    diagnostics = describe(beforeLayout, size.Width, size.Height, poolSize.Width, poolSize.Height);

    com_ptr<ID3D11Device> device;
    com_ptr<ID3D11DeviceContext> context;
    D3D_FEATURE_LEVEL feature{};
    check_hresult(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
        nullptr, 0, D3D11_SDK_VERSION, device.put(), &feature, context.put()));
    auto dxgi = device.as<IDXGIDevice>();
    com_ptr<IInspectable> inspectable;
    check_hresult(CreateDirect3D11DeviceFromDXGIDevice(dxgi.get(), inspectable.put()));
    auto winrtDevice = inspectable.as<IDirect3DDevice>();
    handle arrived{CreateEventW(nullptr, FALSE, FALSE, nullptr)};
    if (!arrived) throw_last_error();
    auto pool = Direct3D11CaptureFramePool::CreateFreeThreaded(winrtDevice, DirectXPixelFormat::B8G8R8A8UIntNormalized, 2, poolSize);
    auto session = pool.CreateCaptureSession(item);
    auto cleanup = ScopeExit([&] {
        try { session.Close(); } catch (...) {}
        try { pool.Close(); } catch (...) {}
    });
    auto subscription = pool.FrameArrived(auto_revoke, [&](const auto&, const auto&) { SetEvent(arrived.get()); });
    using winrt::Windows::Foundation::Metadata::ApiInformation;
    if (ApiInformation::IsPropertyPresent(L"Windows.Graphics.Capture.GraphicsCaptureSession", L"IsCursorCaptureEnabled"))
        session.IsCursorCaptureEnabled(false);
    if (ApiInformation::IsPropertyPresent(L"Windows.Graphics.Capture.GraphicsCaptureSession", L"IncludeSecondaryWindows"))
        session.IncludeSecondaryWindows(false);
    // Leave the standard OS capture indicator/border enabled. No access/consent bypass.
    session.StartCapture();
    Direct3D11CaptureFrame frame{nullptr};
    auto closeFrame = ScopeExit([&] { if (frame) { try { frame.Close(); } catch (...) {} } });
    SizeInt32 content{};
    while (GetTickCount64() < deadline) {
        require_window(window, pane, pid);
        if (layout(window, pane) != beforeLayout)
            throw std::runtime_error("Editor or pane layout moved during GPU capture; frame discarded.");
        if (WaitForSingleObject(arrived.get(), 25) == WAIT_FAILED) throw_last_error();
        frame = pool.TryGetNextFrame();
        if (!frame) continue;
        content = frame.ContentSize();
        diagnostics = describe(beforeLayout, size.Width, size.Height, poolSize.Width, poolSize.Height, content.Width, content.Height);
        if (content.Width <= 0 || content.Height <= 0) { frame.Close(); frame = nullptr; continue; }
        // A real frame, not the allocation seed, must exactly match a measured HWND frame.
        (void)geometry(beforeLayout, content.Width, content.Height);
        if (content.Width > poolSize.Width || content.Height > poolSize.Height) {
            poolSize = content;
            frame.Close(); frame = nullptr;
            pool.Recreate(winrtDevice, DirectXPixelFormat::B8G8R8A8UIntNormalized, 2, poolSize);
            continue;
        }
        break;
    }
    if (!frame) throw std::runtime_error("Windows Graphics Capture produced no frame before its timeout.");
    const auto before = geometry(beforeLayout, content.Width, content.Height);
    if (layout(window, pane) != beforeLayout)
        throw std::runtime_error("Editor or pane layout moved during GPU capture; frame discarded.");

    auto access = frame.Surface().as<::Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess>();
    com_ptr<ID3D11Texture2D> texture;
    check_hresult(access->GetInterface(__uuidof(ID3D11Texture2D), texture.put_void()));
    D3D11_TEXTURE2D_DESC source{};
    texture->GetDesc(&source);
    if (source.Format != DXGI_FORMAT_B8G8R8A8_UNORM || source.Width < UINT(content.Width) || source.Height < UINT(content.Height))
        throw std::runtime_error("Unexpected WGC texture format or dimensions; crop refused.");
    const auto crop = before.crop;
    const auto width = static_cast<UINT>(crop.width()), height = static_cast<UINT>(crop.height());
    D3D11_TEXTURE2D_DESC desc{};
    desc.Width = width; desc.Height = height; desc.MipLevels = 1; desc.ArraySize = 1;
    desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM; desc.SampleDesc.Count = 1;
    desc.Usage = D3D11_USAGE_STAGING; desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    com_ptr<ID3D11Texture2D> staging;
    check_hresult(device->CreateTexture2D(&desc, nullptr, staging.put()));
    D3D11_BOX box{UINT(crop.left), UINT(crop.top), 0, UINT(crop.right), UINT(crop.bottom), 1};
    // Only the selected pane is copied to CPU-readable memory. Full-window pixels never leave the GPU.
    context->CopySubresourceRegion(staging.get(), 0, 0, 0, 0, texture.get(), 0, &box);
    context->Flush();
    D3D11_MAPPED_SUBRESOURCE mapped{};
    HRESULT mappedResult = DXGI_ERROR_WAS_STILL_DRAWING;
    while (GetTickCount64() < deadline) {
        mappedResult = context->Map(staging.get(), 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &mapped);
        if (mappedResult != DXGI_ERROR_WAS_STILL_DRAWING) break;
        Sleep(1);
    }
    if (mappedResult == DXGI_ERROR_WAS_STILL_DRAWING) throw std::runtime_error("GPU readback timed out.");
    check_hresult(mappedResult);
    auto unmap = ScopeExit([&] { context->Unmap(staging.get(), 0); });
    require_window(window, pane, pid);
    if (layout(window, pane) != beforeLayout)
        throw std::runtime_error("Editor or pane changed during GPU readback; frame discarded.");
    write_bytes("HGPU0001", 8);
    scalar<std::int32_t>(width); scalar<std::int32_t>(height);
    scalar<std::int32_t>(width * 4); scalar<std::int32_t>(width * height * 4);
    scalar<std::uint64_t>(reinterpret_cast<std::uintptr_t>(window));
    scalar<std::uint64_t>(reinterpret_cast<std::uintptr_t>(pane));
    scalar<std::int64_t>(frame.SystemRelativeTime().count());
    for (UINT y = 0; y < height; ++y)
        write_bytes(static_cast<const std::uint8_t*>(mapped.pData) + std::size_t(y) * mapped.RowPitch, std::size_t(width) * 4);
}
}

int wmain(int argc, wchar_t** argv) {
    std::string diagnostics;
    try {
        if (argc != 5) throw std::invalid_argument("Usage: hmcp-gpu-capture WINDOW_HWND PANE_HWND PID TIMEOUT_MS");
        auto window = number(argv[1]), pane = number(argv[2]), pid = number(argv[3]), timeout = number(argv[4]);
        if (!window || !pane || window > std::numeric_limits<std::uintptr_t>::max() || pane > std::numeric_limits<std::uintptr_t>::max() ||
            pid > MAXDWORD || timeout < 250 || timeout > 5000) throw std::invalid_argument("Invalid HWND/PID/timeout capture argument.");
        capture(reinterpret_cast<HWND>(static_cast<std::uintptr_t>(window)), reinterpret_cast<HWND>(static_cast<std::uintptr_t>(pane)),
            static_cast<DWORD>(pid), static_cast<DWORD>(timeout), diagnostics);
        return 0;
    } catch (const hresult_error& e) {
        std::cerr << "Windows Graphics Capture unavailable (HRESULT 0x" << std::hex << static_cast<std::uint32_t>(e.code().value)
            << "): " << to_string(e.message());
    } catch (const std::exception& e) {
        std::cerr << e.what();
    }
    if (!diagnostics.empty()) std::cerr << " [" << diagnostics << "]";
    std::cerr << '\n';
    return 1;
}
