// Narrow UI-thread bridge for standalone Hammer++ 8873 x64. No modifications to editor code.
// Verified against a disposable two-tile VMF. Every address below is local to this exact build.
#include "terrain.h"
#if defined(_WIN64)
#include "hmcp.h"
#include <d3d9.h>
#include <commctrl.h>
#include <wrl/client.h>
#endif
#include <algorithm>
#include <array>
#include <chrono>
#include <cctype>
#include <cstdio>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <map>
#include <set>
#include <stdexcept>
#include <string_view>
#include <vector>

namespace terrain {
namespace {
// Like the existing viewport KeepDrawing lease, WM_ACTIVATEAPP enables the
// editor's normal frame rate without restoring a window or setting focus.
// Only an explicit, time-limited request on a minimized editor can start it.
ULONGLONG boostUntil = 0;
bool ForegroundEditor() {
    DWORD pid = 0;
    GetWindowThreadProcessId(GetForegroundWindow(), &pid);
    return pid == GetCurrentProcessId();
}
}

void Tick(HWND frame, bool stop) {
    if (!boostUntil) return;
    if (!stop && GetTickCount64() < boostUntil && IsIconic(frame) && !ForegroundEditor()) return;
    boostUntil = 0;
    if (frame && !ForegroundEditor()) SendMessageW(frame, WM_ACTIVATEAPP, FALSE, 0);
}

bool Supported(const std::string& build, const std::string& sha) {
    return sizeof(void*) == 8 && build == "hpp-gmod-8873-x64" &&
        sha == "6ea1d26b7f27ed90a91b98df76f9ff04a0d9fcdbef2a77c012bfc1af9de1d095";
}

#if defined(_WIN64)
namespace {
using Address = uintptr_t;
using Clock = std::chrono::steady_clock;
constexpr int maxFaces = 16384, maxVertices = 1500000;
constexpr size_t vertexStride = 0xe0, displacementStride = 0x5b8, faceStride = 0x360;
constexpr Address docSlot = 0xc62878, pool = 0xc5e3e0;
constexpr Address documentClass = 0x977eb0, worldManagerClass = 0x96c1c8, poolClass = 0x96c1a0;
constexpr Address solidClass = 0x9acc08, displacementClass = 0x9a93c0;

void Require(bool condition, const char* message) {
    if (!condition) throw std::runtime_error(message);
}

// Only on Hammer's UI thread, for known fields of the verified build. Avoid
// one kernel transition per polygon or property in large open documents.
// Keep SEH in a leaf without C++ destructors. Abort the whole snapshot on
// unreadable input and let unrelated exceptions propagate.
bool CopyEditorField(const void* source, void* dest, size_t count) {
#if defined(_MSC_VER)
    __try {
        std::memcpy(dest, source, count);
        return true;
    } __except ((GetExceptionCode() == EXCEPTION_ACCESS_VIOLATION ||
                 GetExceptionCode() == EXCEPTION_IN_PAGE_ERROR) ?
                EXCEPTION_EXECUTE_HANDLER : EXCEPTION_CONTINUE_SEARCH) {
        return false;
    }
#else
    SIZE_T got = 0;
    return ReadProcessMemory(GetCurrentProcess(), source, dest, count, &got) && got == count;
#endif
}

void ReadBlock(Address address, void* dest, size_t count) {
    if (!count) return;
    Require(address > 0x10000 && address <= UINTPTR_MAX - count &&
        CopyEditorField(reinterpret_cast<const void*>(address), dest, count),
        "Unreadable editor data. Inspect the active document.");
}
template<class T> T Get(Address a) {
    T value{};
    ReadBlock(a, &value, sizeof value);
    return value;
}
template<class T> T Field(const uint8_t* src, size_t offset) {
    T v{};
    std::memcpy(&v, src + offset, sizeof v);
    return v;
}

struct Vertex {
    float base[3], xyz[3], alpha;
    bool operator==(const Vertex&) const = default;
};
static_assert(sizeof(Vertex) == 28);

struct Tile {
    int brush = 0, power = 0, handle = -1;
    Address solid = 0;
    bool visible = false, world = false;
    std::string material;
    std::vector<Vertex> vertices;
    bool SameShape(const Tile& b) const {
        return brush == b.brush && power == b.power && material == b.material && visible == b.visible && world == b.world;
    }
    bool operator==(const Tile& b) const { return solid == b.solid && handle == b.handle && SameShape(b) && vertices == b.vertices; }
};
struct Document {
    HWND window{};
    Address base{}, doc{}, world{}, manager{};
    bool operator==(const Document&) const = default;
};
struct Snapshot {
    Document document{};
    std::map<int, Tile> faces;
    std::string revision;
    int hitSide = 0, hitIndex = -1;
};
Snapshot previous; // confined to Hammer's main UI thread
uint64_t sequence = 0;

Document Active(HWND frame, const std::string& expected) {
    HWND mdi = FindWindowExW(frame, nullptr, L"MDIClient", nullptr);
    HWND tab = mdi ? reinterpret_cast<HWND>(SendMessageW(mdi, WM_MDIGETACTIVE, 0, 0)) : nullptr;
    Require(tab && std::to_string(reinterpret_cast<Address>(tab)) == expected, "The active Hammer tab changed.");
    auto module = reinterpret_cast<Address>(GetModuleHandleW(L"hammerplusplus_dll.dll"));
    Require(module != 0, "Editor module unavailable.");
    auto doc = Get<Address>(module + docSlot);
    Require(doc && Get<Address>(doc) == module + documentClass, "Unsupported document layout.");
    auto world = Get<Address>(doc + 0xb30);
    auto manager = Get<Address>(world + 0x1c70);
    Require(manager && Get<Address>(manager) == module + worldManagerClass, "Unsupported displacement manager.");
    return {tab, module, doc, world, manager};
}

std::string Material(const uint8_t* value) {
    auto chars = reinterpret_cast<const char*>(value);
    size_t n = strnlen(chars, 260);
    Require(n > 0 && n < 260, "Missing material.");
    wchar_t wide[260];
    int length = MultiByteToWideChar(CP_ACP, 0, chars, static_cast<int>(n), wide, 260);
    char utf8[1040];
    int bytes = WideCharToMultiByte(CP_UTF8, 0, wide, length, utf8, sizeof utf8, nullptr, nullptr);
    Require(length && bytes, "Invalid material.");
    return {utf8, static_cast<size_t>(bytes)};
}

// The index belongs to the last native paint-tool hit, not the mouse position
// on the desktop. Outside the visible paint tool it can be stale.
bool PaintToolVisible() {
    bool visible = false;
    EnumThreadWindows(GetCurrentThreadId(), [](HWND w, LPARAM out) -> BOOL {
        wchar_t title[96]{};
        if (IsWindowVisible(w) && GetWindowTextW(w, title, 96) &&
            (wcscmp(title, L"Displacement Paint Geometry") == 0 || wcscmp(title, L"Displacement Paint Alpha") == 0)) {
            *reinterpret_cast<bool*>(out) = true;
            return FALSE;
        }
        return TRUE;
    }, reinterpret_cast<LPARAM>(&visible));
    return visible;
}

std::vector<Address> SelectedPaintFaces(Document active) {
    std::vector<Address> selected;
    if (!PaintToolVisible()) return selected;
    auto main = Get<Address>(active.base + 0xc62840);
    auto sheet = Get<Address>(main + 0x17a0);
    if (!sheet) return selected;
    int count = Get<int>(sheet + 0x2fa8);
    if (count < 1 || count > maxFaces) return selected;
    auto list = Get<Address>(sheet + 0x2f98);
    for (int i = 0; i < count; ++i) selected.push_back(Get<Address>(list + 0x18 * i + 8));
    std::sort(selected.begin(), selected.end());
    return selected;
}

Snapshot Capture(Document active) {
    Snapshot out;
    out.document = active;
    const auto list = active.manager;
    const auto store = active.base + pool;
    int count = Get<int>(list + 0x18);
    Require(count >= 0 && count <= maxFaces && count <= Get<int>(list + 0x10), "Unsupported displacement count.");
    if (!count) return out;
    Require(Get<Address>(store) == active.base + poolClass, "Unsupported grid storage.");
    auto objects = Get<Address>(store + 8);
    int allocated = Get<int>(store + 0x10);
    int last = Get<int>(store + 0x2c);
    Require(objects && allocated >= count && allocated <= 1000000 && last >= 0 && last < allocated, "Invalid displacement pool.");
    std::vector<int> handles(count);
    ReadBlock(Get<Address>(list + 8), handles.data(), count * sizeof(int));
    std::array<uint8_t, 289 * vertexStride> data;
    int total = 0;
    const auto selected = SelectedPaintFaces(active);
    int hits = 0;
    for (int h : handles) {
        Require(h >= 0 && h <= last, "Invalid displacement handle.");
        const Address disp = objects + h * displacementStride;
        std::array<uint8_t, displacementStride> body;
        ReadBlock(disp, body.data(), body.size());
        Require(Field<Address>(body.data(), 0) == active.base + displacementClass, "Displacement type mismatch.");
        auto face = Field<Address>(body.data(), 0x40);
        std::array<uint8_t, faceStride> f;
        ReadBlock(face, f.data(), f.size());
        auto solid = Field<Address>(f.data(), 0x40);
        std::array<uint8_t, 0x1b8> s;
        ReadBlock(solid, s.data(), s.size());
        Require(Field<Address>(s.data(), 0) == active.base + solidClass, "Displacement owner is not a map solid.");
        int n = Field<int>(s.data(), 0x1b0);
        auto first = Field<Address>(s.data(), 0x1a0);
        Require(n > 0 && n <= 512 && face >= first && (face - first) % faceStride == 0 &&
            (face - first) / faceStride < static_cast<size_t>(n) && Field<int>(f.data(), 0x2c8) == h,
            "Displacement and face ownership disagree.");
        int id = Field<int>(f.data(), 0x2b8);
        auto [it, added] = out.faces.try_emplace(id);
        Require(added && id > 0, "Duplicate or invalid displacement side ID.");
        Tile& tile = it->second;
        tile.handle = h;

        tile.solid = solid;
        tile.brush = Field<int>(s.data(), 0x140);
        tile.visible = Field<uint8_t>(s.data(), 0x181) != 0;
        tile.world = Field<Address>(s.data(), 0x40) == active.world;
        tile.power = Field<int>(body.data(), 0x6c);
        tile.material = Material(f.data() + 0x58);
        Require(tile.brush > 0 && tile.power >= 2 && tile.power <= 4, "Invalid brush ID or displacement power.");
        int size = 1 + (1 << tile.power);
        int vertices = size * size;
        int hit = Field<int>(body.data(), 0x3c0);
        if (hit >= 0 && hit < vertices && tile.visible && std::binary_search(selected.begin(), selected.end(), face)) {
            // Ambiguity is a miss. Never choose an arbitrary selected face.
            out.hitSide = ++hits == 1 ? id : 0;
            out.hitIndex = hits == 1 ? hit : -1;
        }
        total += vertices;
        Require(total <= maxVertices, "Too many vertices in this document.");
        ReadBlock(Field<Address>(body.data(), 0x358), data.data(), vertices * vertexStride);
        tile.vertices.resize(vertices);
        for (int i = 0; i < vertices; ++i) {
            const auto v = data.data() + i * vertexStride;
            auto& dst = tile.vertices[i];
            std::memcpy(dst.xyz, v + 0x28, sizeof dst.xyz);
            std::memcpy(dst.base, v + 0x34, sizeof dst.base);
            dst.alpha = Field<float>(v, 0x8c);
            for (int j = 0; j < 3; ++j)
                Require(std::isfinite(dst.xyz[j]) && std::isfinite(dst.base[j]), "Nonfinite terrain.");
            Require(dst.alpha >= 0 && dst.alpha <= 255, "Invalid displacement alpha.");
        }
    }
    return out;
}

// An edit is a bounded list of absolute grid values. Validate every record before
// asking Hammer to start a history item. Never take a function, object or vertex
// address from the request. The active manager owns all objects in the batch.
struct Change {
    int index;
    float xyz[3], alpha;
    bool geometry, color;
};
struct Edit {
    int side;
    const Tile* tile;
    std::vector<Change> changes;
    bool geometry = false, color = false;
};

struct Input {
    std::string_view hex;
    static unsigned Digit(char c) {
        if (c >= '0' && c <= '9') return c - '0';
        if (c >= 'A' && c <= 'F') return c - 'A' + 10;
        if (c >= 'a' && c <= 'f') return c - 'a' + 10;
        throw std::runtime_error("Invalid grid encoding.");
    }
    template<class T> T Next() {
        static_assert(sizeof(T) == 4);
        Require(hex.size() >= 8, "Truncated grid edit.");
        uint8_t bytes[4];
        for (int j = 0; j < 4; ++j) bytes[j] = static_cast<uint8_t>((Digit(hex[j*2]) << 4) | Digit(hex[j*2+1]));
        hex.remove_prefix(8);
        return Field<T>(bytes, 0);
    }
};

std::map<int, Edit> Prepare(const Snapshot& now, const std::string& patch) {
    Input input{patch};
    int count = input.Next<int>();
    Require(count > 0 && count <= 256, "Expected 1..256 edited faces.");
    std::map<int, Edit> edits;
    int total = 0;
    for (int i = 0; i < count; ++i) {
        int side = input.Next<int>();
        auto found = now.faces.find(side);
        Require(found != now.faces.end() && !edits.contains(side), "Missing or duplicate side ID.");
        const auto& tile = found->second;
        Require(tile.brush == input.Next<int>() && tile.power == input.Next<int>(), "Target ID or power changed.");
        Require(tile.visible && tile.world, "Only visible world displacements can be edited directly.");
        int n = input.Next<int>();
        Require(n > 0 && n <= static_cast<int>(tile.vertices.size()) && (total += n) <= 65536,
            "Expected 1..65536 changed vertices in total.");
        Edit edit{side, &tile};
        edit.changes.reserve(n);
        bool seen[289]{};
        for (int j = 0; j < n; ++j) {
            Change v{};
            v.index = input.Next<int>();
            Require(v.index >= 0 && static_cast<size_t>(v.index) < tile.vertices.size() && !seen[v.index],
                "Invalid or duplicate vertex address.");
            seen[v.index] = true;
            auto& current = tile.vertices[v.index];
            for (int k = 0; k < 3; ++k) {
                v.xyz[k] = input.Next<float>();
                Require(std::isfinite(v.xyz[k]) && std::abs(v.xyz[k]) <= 131072 &&
                    std::abs(v.xyz[k] - current.xyz[k]) <= 4096, "Invalid native displacement distance.");
                v.geometry |= v.xyz[k] != current.xyz[k];
            }
            v.alpha = input.Next<float>();
            Require(v.alpha >= 0 && v.alpha <= 255, "Alpha must be within 0..255.");
            v.color = v.alpha != current.alpha;
            Require(v.geometry || v.color, "No-op vertices must be omitted.");
            edit.geometry |= v.geometry;
            edit.color |= v.color;
            edit.changes.push_back(v);
        }
        edits.emplace(side, std::move(edit));
    }
    Require(input.hex.empty(), "Trailing grid data.");
    return edits;
}

// Use the same history and paint canvas as the editor's displacement tools.
// The UI thread runs this whole block synchronously, including both channels.
void Paint(const Document& d, const std::map<int, Edit>& edits, bool& started) {
    const Address mgr = d.manager;
    auto vt = Get<Address>(mgr);
    Require(vt == d.base + worldManagerClass && Get<Address>(vt + 0x70) == d.base + 0x4f940 &&
        Get<Address>(vt + 0x78) == d.base + 0x50340 && Get<Address>(vt + 0x80) == d.base + 0x4f930 &&
        Get<Address>(d.base + documentClass + 0xc8) == d.base + 0xd2850, "Incompatible paint or history interface.");
    const auto begin = reinterpret_cast<void(*)(Address, const char*)>(d.base + 0x4f940);
    const auto keep = reinterpret_cast<void(*)(Address, int, bool)>(d.base + 0x50340);
    const auto finish = reinterpret_cast<void(*)(Address)>(d.base + 0x4f930);
    const auto initialize = reinterpret_cast<void(*)(Address, int)>(d.base + 0x2169c0);
    const auto set = reinterpret_cast<void(*)(Address, int, const float*)>(d.base + 0x216bb0);
    const auto apply = reinterpret_cast<void(*)(Address, bool)>(d.base + 0x216bf0);
    const auto modified = reinterpret_cast<void(*)(Address, int)>(d.base + 0xd2850);
    started = true;
    begin(mgr, reinterpret_cast<const char*>(d.base + 0x9a46e0)); // editor-owned "Displacement Modifier"
    for (const auto& [_, e] : edits) keep(mgr, e.tile->handle, false);
    // History retains copies of the solids. Cloning can grow and relocate the
    // displacement pool, invalidating every old grid pointer. Resolve by handle
    // after keep(), and again before each channel.
    auto resolve = [&](const Edit& e) {
        auto store = d.base + pool;
        auto grid = Get<Address>(store + 8) + e.tile->handle * displacementStride;
        Require(Get<Address>(grid) == d.base + displacementClass &&
            Get<int>(grid + 0x6c) == e.tile->power, "Displacement moved unexpectedly.");
        Address face = Get<Address>(grid + 0x40);
        Require(face && Get<int>(face + 0x2b8) == e.side && Get<int>(face + 0x2c8) == e.tile->handle &&
            Get<Address>(face + 0x40) == e.tile->solid, "The displacement no longer belongs to the expected face.");
        return grid;
    };
    for (const auto& [_, e] : edits) {
        if (e.geometry) {
            Address grid = resolve(e);
            initialize(grid, 0);
            for (const auto& v : e.changes) if (v.geometry) set(grid, v.index, v.xyz);
            apply(grid, false);
        }
        if (e.color) {
            Address grid = resolve(e);
            initialize(grid, 1);
            for (const auto& v : e.changes) if (v.color) {
                float value[3] = {v.alpha, 0, 0};
                set(grid, v.index, value);
            }
            apply(grid, false);
        }
    }
    finish(mgr);
    modified(d.doc, 1);
    RedrawWindow(d.window, nullptr, nullptr, RDW_INVALIDATE | RDW_ALLCHILDREN);
}

bool TryPaint(const Document& d, const std::map<int, Edit>& edits, bool& started) {
#ifdef _MSC_VER
    __try { Paint(d, edits, started); return true; }
    __except (GetExceptionCode() == EXCEPTION_ACCESS_VIOLATION ? EXCEPTION_EXECUTE_HANDLER : EXCEPTION_CONTINUE_SEARCH) {
        return false;
    }
#else
    Paint(d, edits, started);
    return true;
#endif
}

void Verify(const Snapshot& before, const Snapshot& after, const std::map<int, Edit>& edits) {
    Require(before.document == after.document && before.faces.size() == after.faces.size(),
        "Document or face count changed during painting.");
    for (const auto& [id, old] : before.faces) {
        auto actual = after.faces.find(id);
        Require(actual != after.faces.end() && old.SameShape(actual->second), "Brush or side identity changed.");
        auto it = edits.find(id);
        if (it == edits.end()) {
            Require(old == actual->second, "An unrelated grid changed.");
            continue;
        }
        std::array<const Change*, 289> expected{};
        for (const auto& v : it->second.changes) expected[v.index] = &v;
        for (size_t i = 0; i < old.vertices.size(); ++i) {
            auto& a = old.vertices[i];
            auto& b = actual->second.vertices[i];
            auto* v = expected[i];
            Require(b.alpha == (v ? v->alpha : a.alpha), "Unexpected alpha after painting.");
            bool moved = false;
            for (int k = 0; k < 3; ++k) {
                Require(a.base[k] == b.base[k], "Displacement base changed.");
                Require(v && v->geometry ? std::abs(v->xyz[k] - b.xyz[k]) <= .01f : a.xyz[k] == b.xyz[k],
                    "Unexpected geometry after painting.");
                moved |= b.xyz[k] != a.xyz[k];
            }
            Require(!v || !v->geometry || moved, "Hammer skipped a vertex.");
        }
    }
}

void Hex(std::string& result, const void* input, size_t length) {
    static constexpr char alphabet[] = "0123456789ABCDEF";
    auto bytes = static_cast<const uint8_t*>(input);
    size_t at = result.size();
    result.resize(at + length * 2);
    for (size_t i = 0; i < length; ++i) {
        result[at++] = alphabet[bytes[i] >> 4];
        result[at++] = alphabet[bytes[i] & 15];
    }
}
void Number(std::string& result, int n) { Hex(result, &n, sizeof n); }

#include "scene.inl"
#include "workshop.inl"
#include "editor_frame.inl"
#include "manual_filters.inl"

std::string Reply(HWND frame, const std::string& id, Snapshot&& now, bool delta, Clock::time_point started,
                  const std::string& sceneFields) {
    std::string data;
    int changed = 0;
    for (const auto& [side, tile] : now.faces) {
        if (delta) {
            auto old = previous.faces.find(side);
            if (old != previous.faces.end() && old->second == tile) continue;
        }
        ++changed;
        Number(data, side);
        Number(data, tile.brush);
        Number(data, tile.power);
        Number(data, (tile.visible ? 1 : 0) | (tile.world ? 2 : 0));
        Number(data, static_cast<int>(tile.material.size()));
        Hex(data, tile.material.data(), tile.material.size());
        Hex(data, tile.vertices.data(), tile.vertices.size() * sizeof(Vertex));
    }
    std::string removed;
    if (delta) for (const auto& [side, _] : previous.faces)
        if (!now.faces.contains(side)) Number(removed, side);
    bool same = delta ? !changed && removed.empty() :
        now.document == previous.document && now.faces == previous.faces;
    if (!same) {
        LARGE_INTEGER time{};
        QueryPerformanceCounter(&time);
        now.revision = std::to_string(time.QuadPart) + "-" + std::to_string(++sequence);
    } else now.revision = previous.revision;
    previous = std::move(now);
    auto tick = GetTickCount64();
    std::string result = "{\"type\":\"terrain\",\"id\":\"" + id + "\",\"revision\":\"" + previous.revision +
        "\",\"delta\":" + (delta ? "true" : "false") + ",\"count\":" + std::to_string(previous.faces.size()) +
        ",\"changed\":" + std::to_string(changed) + ",\"removed\":\"" + removed +
        "\",\"minimized\":" + (IsIconic(frame) ? "true" : "false") +
        ",\"foreground\":" + (ForegroundEditor() ? "true" : "false") +
        ",\"boostRemainingMs\":" + std::to_string(boostUntil > tick ? boostUntil - tick : 0) +
        ",\"paintSide\":" + std::to_string(previous.hitSide) + ",\"paintIndex\":" + std::to_string(previous.hitIndex) +
        ",\"uiMs\":" + std::to_string(std::chrono::duration<double, std::milli>(Clock::now() - started).count()) +
        ",\"data\":\"";
    result.reserve(result.size() + data.size() + sceneFields.size() + 2);
    result.append(data);
    result += "\"";
    result.append(sceneFields);
    result += "}";
    return result;
}
} // namespace
#endif

std::string Run(HWND frame, const std::string& escapedId, const Request& request) {
#if defined(_WIN64)
    bool started = false;
    try {
        const auto start = Clock::now();
        Tick(frame, request.boostSeconds == 0);
        Require(request.boostSeconds >= -1 && request.boostSeconds <= 30 &&
            (!(request.edit || request.changeScene) || request.boostSeconds == -1), "Use boostSeconds 0..30 on a native read.");
        auto active = Active(frame, request.document);
        if (request.manualGroups) return manualgroups::Run(frame, active, escapedId, request, started);
        if (request.filters) return filters::Run(frame, active, escapedId, request, started);
        if (request.editorFrame) return editorframe::Capture(active, escapedId, request.maxSize);
        if (request.scene && request.brushId != 0)
            return scene::Faces(active, escapedId, request.brushId);
        bool delta = active == previous.document && !request.revision.empty() && request.revision == previous.revision;
        auto now = Capture(active);
        if (request.changeScene) {
            Require(delta && previous.faces == now.faces, "Stale grid revision. Refresh scene_live.");
            auto plan = workshop::Decode(active, request);
            Require(Active(frame, request.document) == active, "The active document changed.");
            Require(workshop::TryApply(active, plan, started), "Hammer rejected the scene edit. Inspect history.");
            auto after = Capture(Active(frame, request.document));
            Require(after.faces == now.faces, "Unexpected terrain change. Inspect history.");
            now = std::move(after);
        }
        if (request.edit) {
            Require(delta && previous.faces == now.faces, "Stale native terrain revision. Run terrain_sync.");
            Require(!GetCapture(), "Finish the active mouse operation before painting.");
            auto edits = Prepare(now, request.patch);
            Require(Active(frame, request.document) == active, "The active document changed.");
            Require(TryPaint(active, edits, started), "Hammer rejected the paint operation. Stop and inspect the document.");
            auto after = Capture(Active(frame, request.document));
            Verify(now, after, edits);
            now = std::move(after);
        }
        if (request.boostSeconds > 0) {
            Require(IsIconic(frame) && !ForegroundEditor(), "A temporary boost requires a minimized editor.");
            bool begin = !boostUntil;
            boostUntil = GetTickCount64() + 1000ULL * request.boostSeconds;
            if (begin) SendMessageW(frame, WM_ACTIVATEAPP, TRUE, 0);
        }
        auto fields = request.scene ? scene::Reply(active, request.sceneRevision, request.outputs) : std::string{};
        return Reply(frame, escapedId, std::move(now), delta, start, fields);
    } catch (const std::exception& e) {
        return "{\"type\":\"" + std::string(started ? "inspect" : "refused") + "\",\"id\":\"" +
            escapedId + "\",\"message\":\"" + e.what() + "\"}";
    }
#else
    return "{\"type\":\"error\",\"id\":\"" + escapedId + "\",\"message\":\"Native terrain requires x64 Hammer++.\"}";
#endif
}
} // namespace terrain
