// Read-only Source 1 scene layer for the exact build checked by terrain::Supported.
// Included within the private UI-thread implementation in terrain.cpp. The tree
// and terrain are captured in the same dispatch. No object pointers are exported.
namespace scene {
constexpr Address worldClass = 0x9ae260, groupClass = 0x96b878, entityClass = 0x9a95d8;
constexpr size_t limit = 128000000;
using Key = std::pair<int, int>;
struct Frame {
    Document doc{};
    std::map<Key, std::string> records;
    std::string revision;
    int solids = 0, entities = 0;
    size_t bytes = 0;
};
Frame last;

void Int(std::string& row, int n) { row.append(reinterpret_cast<const char*>(&n), 4); }
void Floats(std::string& row, const uint8_t* src, int count) {
    for (int i = 0; i < count; ++i)
        Require(std::isfinite(Field<float>(src, i * 4)), "Nonfinite scene geometry.");
    row.append(reinterpret_cast<const char*>(src), count * 4);
}

void Text(std::string& row, const uint8_t* src, size_t cap) {
    const char* text = reinterpret_cast<const char*>(src);
    auto n = strnlen(text, cap);
    Require(n < cap && cap <= 1024, "Invalid map string.");
    bool ascii = true;
    for (size_t i = 0; i < n; ++i) if (src[i] > 127) { ascii = false; break; }
    if (ascii) {
        Int(row, static_cast<int>(n));
        row.append(text, n);
        return;
    }
    wchar_t wide[1024];
    int chars = MultiByteToWideChar(CP_ACP, 0, text, static_cast<int>(n), wide, 1024);
    char utf8[4096];
    int bytes = WideCharToMultiByte(CP_UTF8, 0, wide, chars, utf8, sizeof utf8, nullptr, nullptr);
    Require(chars && bytes, "Invalid map text.");
    Int(row, bytes);
    row.append(utf8, bytes);
}

void Face(std::string& row, const uint8_t* f, Address base, Address solid) {
    Require(Field<Address>(f, 0) == base + 0x9a9920 && Field<Address>(f, 0x40) == solid,
        "Mismatched brush face.");
    int id = Field<int>(f, 0x2b8), count = Field<int>(f, 0x1d8);
    Require(id > 0 && count >= 3 && count <= 512, "Invalid solid face ID or polygon size.");
    Int(row, id);
    Int(row, Field<int>(f, 0x2c8) != -1);
    Text(row, f + 0x58, 260);
    Floats(row, f + 0x1a0, 9);
    Floats(row, f + 0x15c, 4);
    Floats(row, f + 0x180, 1);
    Floats(row, f + 0x16c, 4);
    Floats(row, f + 0x184, 1);
    Int(row, count);
    // Each editor render vertex has its own UVs and shading data after XYZ.
    constexpr size_t stride = 0x3c;
    std::array<uint8_t, 512 * stride> points;
    ReadBlock(Field<Address>(f, 0x1c8), points.data(), count * stride);
    for (int i = 0; i < count; ++i) Floats(row, points.data() + i * stride, 3);
}

void Properties(std::string& row, const uint8_t* body, std::map<std::string, size_t>* lengths = nullptr) {
    const auto nodes = Field<Address>(body, 0x1a0);
    int allocated = Field<int>(body, 0x1a8);
    std::vector<uint16_t> stack{ Field<uint16_t>(body, 0x1b0) };
    std::set<uint16_t> seen;
    const size_t countAt = row.size();
    Int(row, 0);
    while (!stack.empty()) {
        auto i = stack.back();
        stack.pop_back();
        if (i == 0xffff) continue;
        Require(nodes && allocated > 0 && allocated <= 65536 && i < allocated &&
            seen.size() < 512 && seen.insert(i).second, "Invalid or oversized entity property tree.");
        std::array<uint8_t, 0x460> item;
        ReadBlock(nodes + size_t(i) * item.size(), item.data(), item.size());
        Text(row, item.data() + 0x10, 0x50);
        Text(row, item.data() + 0x60, 0x400);
        if (lengths) lengths->emplace(reinterpret_cast<const char*>(item.data() + 0x10),
            std::strlen(reinterpret_cast<const char*>(item.data() + 0x60)));
        stack.push_back(Field<uint16_t>(item.data(), 0));
        stack.push_back(Field<uint16_t>(item.data(), 2));
    }
    int count = static_cast<int>(seen.size());
    std::memcpy(row.data() + countAt, &count, sizeof count);
}

// Source stores outputs as an ordered vector, separate from ordinary keys.
// Duplicate output names are valid. Capture the individual fields so commas
// in parameters and empty targets round-trip without delimiter heuristics.
void Outputs(std::string& row, Address entity) {
    auto vector = entity + 0x210;
    int count = Get<int>(vector + 16);
    Require(count >= 0 && count <= 4096 && count <= Get<int>(vector + 8), "Invalid entity output count.");
    Int(row, count);
    auto nodes = Get<Address>(vector);
    for (int i = 0; i < count; ++i) {
        std::array<uint8_t, 0x518> connection;
        ReadBlock(Get<Address>(nodes + sizeof(Address) * i), connection.data(), connection.size());
        for (auto off : {0x108, 0x208, 0x310, 0x410}) Text(row, connection.data() + off, 256);
        Floats(row, connection.data() + 0x510, 1);
        Int(row, Field<int>(connection.data(), 0x514));
    }
}

struct Item { Address object, parent; int owner; bool hidden; int depth; };

Frame Capture(const Document& active, int onlyBrush = 0, bool outputs = false, std::map<Key, Address>* editable = nullptr) {
    Frame frame;
    frame.doc = active;
    const auto base = active.base;
    Require(Get<Address>(active.world) == base + worldClass, "Unsupported world layout.");
    std::vector<Item> pending{{active.world, 0, 0, false, 0}};
    size_t total = 1;
    std::vector<uint8_t> faces;
    std::set<int> owners;
    while (!pending.empty()) {
        const auto [obj, parent, owner, hidden, depth] = pending.back();
        pending.pop_back();
        Require(depth < 128, "Unexpected scene depth.");
        const auto type = Get<Address>(obj);
        bool solid = type == base + solidClass, entity = type == base + entityClass;
        if (!solid && !entity && type != base + groupClass && obj != active.world) continue; // editor helpers
        std::array<uint8_t, 0x208> body;
        ReadBlock(obj, body.data(), entity ? body.size() : solid ? 0x1b8 : 0x188);
        auto src = body.data();
        Require(!parent || Field<Address>(src, 0x40) == parent, "Scene changed parent during traversal.");
        bool invisible = hidden || Field<uint8_t>(src, 0x181) == 0;
        int id = Field<int>(src, 0x140);
        // For a faces-only query traverse every ID (including duplicates),
        // but skip unrelated polygons, entity properties and terrain.
        if (onlyBrush && solid && id != onlyBrush) continue;
        if ((entity && !onlyBrush) || solid) {
            Require(id > 0, "Scene object has no ID.");
            auto [it, unique] = frame.records.try_emplace(Key{solid ? 1 : 2, id});
            Require(unique, "Duplicate scene object ID.");
            auto& row = it->second;
            row.reserve(solid ? 1152 : 256);
            if (editable && parent == active.world && !invisible)
                editable->emplace(Key{solid ? 1 : 2, id}, obj);
            Int(row, solid ? 1 : outputs ? 3 : 2);
            Int(row, id);
            Int(row, invisible);
            if (solid) {
                int n = Field<int>(src, 0x1b0);
                Require(++frame.solids <= 100000 && n > 0 && n <= 512 && n <= Field<int>(src, 0x1a8),
                    "Invalid live brush count or face list.");
                Int(row, onlyBrush ? 0 : owner); // owner is omitted for faces-only replies
                if (owner && !onlyBrush) owners.insert(owner);
                Int(row, n);
                faces.resize(n * faceStride);
                ReadBlock(Field<Address>(src, 0x1a0), faces.data(), faces.size());
                for (int i = 0; i < n; ++i) Face(row, faces.data() + i * faceStride, base, obj);
            } else {
                Require(++frame.entities <= 100000, "Too many scene entities.");
                Int(row, 0); // filled after enumerating descendants
                Floats(row, src + 0x50, 3);
                Text(row, src + 0x1c8, 64);
                Properties(row, src);
                if (outputs) Outputs(row, obj);
            }
            frame.bytes += row.size();
            Require(frame.bytes <= limit, "Live scene exceeds the transport limit.");
            if (solid) continue;
        }
        int count = Field<int>(src, 0x110);
        Require(count >= 0 && count <= Field<int>(src, 0x108) && (total += count) <= 500000,
            "Invalid or oversized scene hierarchy.");
        if (!count) continue;
        std::vector<Address> children(count);
        ReadBlock(Field<Address>(src, 0x100), children.data(), children.size() * sizeof(Address));
        for (auto child : children)
            pending.push_back({child, obj, entity ? id : owner, invisible, depth + 1});
    }
    for (int id : owners) frame.records.at({2, id})[12] = 1;
    return frame;
}

// An isolated face record never becomes the full scene baseline.
std::string Faces(const Document& doc, const std::string& id, int brush) {
    Require(brush > 0, "A positive brush ID is required.");
    auto frame = scene::Capture(doc, brush);
    Require(frame.solids == 1, "Brush ID absent from the current scene.");
    const auto& row = frame.records.at({1, brush});
    std::string response = "{\"type\":\"brush_faces\",\"id\":\"" + id + "\",\"sceneData\":\"";
    Hex(response, row.data(), row.size());
    return response + "\"}";
}

std::string Reply(const Document& doc, const std::string& revision, bool outputs) {
    auto frame = scene::Capture(doc, 0, outputs);
    bool delta = last.doc == doc && !revision.empty() && revision == last.revision;
    int changed = 0;
    std::string data, removed;
    if (!delta) data.reserve(frame.bytes * 2);
    for (const auto& [key, row] : frame.records) {
        if (delta) {
            auto old = last.records.find(key);
            if (old != last.records.end() && old->second == row) continue;
        }
        ++changed;
        Hex(data, row.data(), row.size());
    }
    if (delta) for (const auto& [key, _] : last.records)
        if (!frame.records.contains(key)) { Number(removed, key.first); Number(removed, key.second); }
    bool same = delta ? !changed && removed.empty() : frame.doc == last.doc && frame.records == last.records;
    if (same) frame.revision = last.revision;
    else {
        LARGE_INTEGER time{};
        QueryPerformanceCounter(&time);
        frame.revision = "s" + std::to_string(time.QuadPart) + "-" + std::to_string(++sequence);
    }
    last = std::move(frame);
    std::string header = ",\"sceneRevision\":\"" + last.revision + "\",\"sceneDelta\":" +
        (delta ? "true" : "false") + ",\"brushCount\":" + std::to_string(last.solids) +
        ",\"entityCount\":" + std::to_string(last.entities) + ",\"sceneChanged\":" + std::to_string(changed) +
        ",\"sceneRemoved\":\"" + removed + "\",\"sceneData\":\"";
    header.append(data);
    header += "\"";
    return header;
}
} // namespace scene
