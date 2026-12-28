// Explicit, single-frame read of the active Hammer++ 3D view. No display,
// desktop, front-buffer or other process capture. Only the editor UI thread
// touches the device. No method is patched and no GPU resource is retained.
namespace editorframe {
using Microsoft::WRL::ComPtr;

Address Shader() {
    auto shader = GetModuleHandleW(L"shaderapidx9.dll");
    Require(shader != nullptr, "The editor is not using the supported D3D9 renderer.");
    static HMODULE verified{};
    if (verified != shader) {
        wchar_t file[MAX_PATH]{};
        auto n = GetModuleFileNameW(shader, file, MAX_PATH);
        Require(n && n < MAX_PATH && hmcp::Sha256File(file) ==
            "6253630b232342a628976ab1a0bcb43caca312028f8636362691914694079777", "Unsupported editor shader module.");
        verified = shader;
    }
    auto base = reinterpret_cast<Address>(shader);
    Require(Get<Address>(base + 0xa2b20) == base + 0x7b438 && Get<Address>(base + 0x7b480) == base + 0x26950, "Incompatible shader device.");
    return base;
}

Address Camera(const Document& d) {
    auto list = d.doc + 0x58;
    int count = Get<int>(list + 24);
    Require(count > 0 && count <= 32, "Unexpected view count.");
    Address camera = 0;
    for (auto node = Get<Address>(list + 8); node && count-- > 0; node = Get<Address>(node)) {
        auto view = Get<Address>(node + 16);
        if (Get<Address>(view) != d.base + 0x97d838) continue;
        Require(!camera, "Direct render requires a single 3D pane.");
        camera = view;
    }
    Require(camera && Get<Address>(camera + 0xe8) == d.doc && Get<Address>(camera + 0xf8) == d.base + 0x97dba8 &&
        Get<Address>(d.base + 0x97dbc8) == d.base + 0xdffa0, "Incompatible or missing 3D view.");
    auto renderer = Get<Address>(camera + 0x180);
    Require(renderer && Get<Address>(renderer) == d.base + 0x985728 &&
        Get<Address>(renderer + 0xc8) == camera + 0xf8, "Unexpected editor 3D renderer.");
    return camera;
}

std::string Capture(const Document& d, const std::string& id, int maxSize) {
    Require(maxSize >= 128 && maxSize <= 2048, "Unexpected frame limit.");
    auto shader = Shader();
    auto view = Camera(d);
    auto device = Get<IDirect3DDevice9*>(shader + 0xa6b18);
    Require(device && !GetCapture() && device->TestCooperativeLevel() == D3D_OK, "Editor D3D9 device is not ready.");
    // Invoke the same view draw as CMapView3D::OnDraw. Redrawing a child
    // via WM_PAINT alone is unreliable on a minimized or non-input desktop.
    reinterpret_cast<void(*)(Address)>(d.base + 0xdffa0)(view + 0xf8);
    Require(Camera(d) == view && Get<IDirect3DDevice9*>(shader + 0xa6b18) == device, "Renderer changed.");
    auto pane = Get<HWND>(shader + 0xa2b20 + 0x28);
    RECT client{};
    Require(pane && IsChild(d.window, pane) && GetClientRect(pane, &client) &&
        client.right >= 64 && client.bottom >= 64, "Invalid 3D pane destination.");
    D3DVIEWPORT9 vp{};
    ComPtr<IDirect3DSurface9> buffer, resolved, host;
    D3DSURFACE_DESC desc{};
    Require(SUCCEEDED(device->GetViewport(&vp)) &&
        SUCCEEDED(device->GetBackBuffer(0, 0, D3DBACKBUFFER_TYPE_MONO, buffer.GetAddressOf())) &&
        SUCCEEDED(buffer->GetDesc(&desc)), "Cannot read the editor back buffer.");
    Require(desc.Width && desc.Height && desc.Width <= 8192 && desc.Height <= 8192 &&
        uint64_t(desc.Width) * desc.Height <= 16777216 &&
        (desc.Format == D3DFMT_X8R8G8B8 || desc.Format == D3DFMT_A8R8G8B8), "Unsupported 3D render target.");
    // Source restores the full-device viewport after SwapBuffers. Only
    // transfer the top-left view rectangle, never the unused backing area.
    Require(vp.X == 0 && vp.Y == 0 && static_cast<UINT>(client.right) <= desc.Width &&
        static_cast<UINT>(client.bottom) <= desc.Height, "Unexpected viewport bounds.");
    vp.Width = static_cast<UINT>(client.right);
    vp.Height = static_cast<UINT>(client.bottom);
    if (desc.MultiSampleType != D3DMULTISAMPLE_NONE) {
        Require(SUCCEEDED(device->CreateRenderTarget(desc.Width, desc.Height, desc.Format, D3DMULTISAMPLE_NONE, 0,
            FALSE, resolved.GetAddressOf(), nullptr)) &&
            SUCCEEDED(device->StretchRect(buffer.Get(), nullptr, resolved.Get(), nullptr, D3DTEXF_NONE)), "MSAA resolve failed.");
    }
    // Crop and scale before readback when the driver supports it. Retain
    // the original camera dimensions for projection and fallback resizing.
    auto source = resolved ? resolved.Get() : buffer.Get();
    auto width = vp.Width, height = vp.Height;
    UINT readWidth = desc.Width, readHeight = desc.Height;
    double scale = (std::min)(1.0, double(maxSize) / (std::max)(width, height));
    UINT smallW = (std::max)(1U, static_cast<UINT>(std::round(width * scale)));
    UINT smallH = (std::max)(1U, static_cast<UINT>(std::round(height * scale)));
    ComPtr<IDirect3DSurface9> scaled;
    if ((smallW != readWidth || smallH != readHeight) &&
        SUCCEEDED(device->CreateRenderTarget(smallW, smallH, desc.Format, D3DMULTISAMPLE_NONE, 0, FALSE,
            scaled.GetAddressOf(), nullptr)) &&
        SUCCEEDED(device->StretchRect(source, &client, scaled.Get(), nullptr, D3DTEXF_LINEAR))) {
        source = scaled.Get();
        width = readWidth = smallW;
        height = readHeight = smallH;
    }
    Require(SUCCEEDED(device->CreateOffscreenPlainSurface(readWidth, readHeight, desc.Format, D3DPOOL_SYSTEMMEM,
        host.GetAddressOf(), nullptr)) && SUCCEEDED(device->GetRenderTargetData(source,
        host.Get())), "GPU readback failed.");
    std::string answer = "{\"type\":\"editor_frame\",\"id\":\"" + id + "\",\"width\":" + std::to_string(width) +
        ",\"height\":" + std::to_string(height) + ",\"rawWidth\":" + std::to_string(vp.Width) +
        ",\"rawHeight\":" + std::to_string(vp.Height);
    // CMapView3D::ClientToWorld uses the top of the camera stack. Keep the
    // eye and inverse view-projection together with the actual frame.
    auto stack = Get<Address>(view + 0x108);
    int depth = Get<int>(stack + 0x10);
    if (depth > 0 && depth <= 16 && depth <= Get<int>(stack + 8)) {
        auto camera = Get<Address>(stack) + 0x2c0ULL * (depth - 1);
        if (Get<UINT>(camera + 0x2b0) == vp.Width && Get<UINT>(camera + 0x2b4) == vp.Height) {
            std::array<float, 19> values{};
            ReadBlock(camera, values.data(), 3 * sizeof(float));
            ReadBlock(camera + 0xfc, values.data() + 3, 16 * sizeof(float));
            answer += ",\"projection\":\"";
            Hex(answer, values.data(), sizeof values);
            answer += "\"";
        }
    }
    answer += ",\"bgra\":\"";
    answer.reserve(answer.size() + size_t(width) * height * 8 + 4);
    D3DLOCKED_RECT pixels{};
    Require(SUCCEEDED(host->LockRect(&pixels, nullptr, D3DLOCK_READONLY)), "D3D9 staging surface unavailable.");
    if (!pixels.pBits || pixels.Pitch < int(readWidth * 4)) {
        host->UnlockRect();
        throw std::runtime_error("Invalid readback pitch.");
    }
    for (UINT y = 0; y < height; ++y)
        Hex(answer, static_cast<const uint8_t*>(pixels.pBits) + y * size_t(pixels.Pitch), width * 4);
    host->UnlockRect();
    answer += "\"}";
    return answer;
}
} // namespace editorframe
