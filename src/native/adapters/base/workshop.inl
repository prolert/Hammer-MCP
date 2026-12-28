// Editor-only commands for the same verified UI-thread profile as terrain.
// Only IDs, bounded geometry and VMF fields cross the pipe. Resolve all
// objects afresh. Never reuse object/face pointers across history changes.
namespace workshop {
struct Plane { int id; std::array<float, 9> points; std::string material, u, v; };
struct ChangeSet {
    int kind{}, id{};
    Address object{};
    std::string className;
    std::vector<Plane> planes;
    std::vector<std::pair<std::string, std::string>> keys, connections;
    std::array<float, 3> origin{};
    std::vector<std::string> erased;
    bool move = false, replaceOutputs = false;
};

std::string Text(Input& input, int limit, bool empty = false) {
    auto n = input.Next<int>();
    Require(n >= (empty ? 0 : 1) && n <= limit && input.hex.size() >= 2ULL * n, "Invalid VMF field length.");
    std::string value;
    value.reserve(n);
    for (int i = 0; i < n; ++i) {
        char c = static_cast<char>((Input::Digit(input.hex[0]) << 4) + Input::Digit(input.hex[1]));
        input.hex.remove_prefix(2);
        Require(c >= 32 && c <= 126 && c != '"', "Native fields need printable ASCII.");
        value += c;
    }
    return value;
}

float Coordinate(Input& input) {
    float x = input.Next<float>();
    Require(std::isfinite(x) && std::abs(x) <= 65536, "Invalid map coordinate.");
    return x;
}

void ReadEntity(Input& input, ChangeSet& op, Address base) {
    auto data = op.object + 0x190;
    const bool create = op.kind == 7;
    Require(create || Get<Address>(data) == Get<Address>(op.object) + 0x2a8, "Unexpected entity property interface.");
    int moving = input.Next<int>();
    Require((!create && moving == 0) || moving == 1, "Invalid movement flag.");
    if ((op.move = moving != 0)) {
        for (auto& f : op.origin) f = Coordinate(input);
    }
    int count = input.Next<int>();
    Require(count >= 0 && count <= 64, "At most 64 properties per entity.");
    std::map<std::string, size_t> lengths;
    if (!create) {
        std::array<uint8_t, 0x1b2> body;
        ReadBlock(op.object, body.data(), body.size());
        std::string row;
        scene::Properties(row, body.data(), &lengths);
    }
    std::set<std::string> seen;
    auto readKey = [&](bool deleting) {
        auto key = Text(input, 75);
        for (auto c : key) Require(std::isalnum(static_cast<unsigned char>(c)) || c == '_' || c == '-', "Invalid key.");
        for (const char* reserved : {"classname", "id", "origin", "model", "hammerid", "connections"})
            Require(_stricmp(key.c_str(), reserved) != 0, "Reserved key.");
        std::string canonical = key;
        for (auto& ch : canonical) ch = static_cast<char>(std::tolower(static_cast<unsigned char>(ch)));
        Require(seen.insert(canonical).second, "Duplicate entity key.");
        bool present = false;
        for (const auto& [name, length] : lengths) if (_stricmp(key.c_str(), name.c_str()) == 0) {
            Require(!present && length <= 1000, "Ambiguous or oversized property.");
            present = true;
        }
        Require(!deleting || present, "Cannot delete a missing property.");
        return key;
    };
    for (int i = 0; i < count; ++i) {
        auto key = readKey(false);
        op.keys.emplace_back(key, Text(input, 1000, true));
    }
    int outputs = input.Next<int>();
    Require(outputs >= 0 && outputs <= 128, "Invalid output count.");
    for (int i = 0; i < outputs; ++i) {
        auto key = Text(input, 120);
        std::string value;
        for (int j = 0; j < 5; ++j) {
            auto field = Text(input, 240, j == 2);
            if (j) value += '\x1b';
            value += field;
        }
        op.connections.emplace_back(key, value);
    }
    if (op.kind == 6) {
        Require(Get<Address>(data) == base + 0x9a9880 && Get<Address>(base + 0x9a9890) == base + 0x21fcb0,
            "Unexpected property deletion interface.");
        int replace = input.Next<int>(), deletes = input.Next<int>();
        Require((replace == 0 || replace == 1) && deletes >= 0 && deletes <= 64 - count && (replace || deletes),
            "Invalid entity edit flags.");
        op.replaceOutputs = replace != 0;
        for (int i = 0; i < deletes; ++i) op.erased.push_back(readKey(true));
    }
    Require((moving || count || outputs || op.replaceOutputs || !op.erased.empty()) &&
        (create || op.replaceOutputs || Get<int>(data + 0x90) <= 4096 - outputs), "Too many outputs or empty operation.");
}

std::vector<ChangeSet> Decode(const Document& d, const Request& request) {
    Require(!GetCapture() && d == scene::last.doc && !request.sceneRevision.empty() &&
        request.sceneRevision == scene::last.revision, "Stale scene revision. Refresh scene_live.");
    std::map<scene::Key, Address> objects;
    auto current = scene::Capture(d, 0, true, &objects);
    Require(current.records == scene::last.records, "Hammer changed the scene. Preview again.");
    Require(request.patch.size() <= 1800000, "Workshop payload exceeds budget.");
    Input input{request.patch};
    int count = input.Next<int>();
    Require(count >= 1 && count <= 256, "Expected 1..256 operations.");
    std::vector<ChangeSet> plan;
    for (int i = 0; i < count; ++i) {
        auto& op = plan.emplace_back();
        op.kind = input.Next<int>();
        op.id = input.Next<int>();
        Require(op.kind >= 1 && op.kind <= 7, "Unknown workshop operation.");
        if (op.kind == 7) {
            Require(op.id == 0 && Get<Address>(d.base + 0xc0a258) == d.base + 0x171c30 &&
                Get<Address>(d.base + 0x9a9890) == d.base + 0x21fcb0, "Incompatible point insertion interface.");
            op.className = Text(input, 63);
            for (auto c : op.className)
                Require(std::isalnum(static_cast<unsigned char>(c)) || c == '_', "Invalid point classname.");
            auto name = op.className.c_str();
            Require(_stricmp(name, "worldspawn") && _strnicmp(name, "func_", 5) && _strnicmp(name, "trigger_", 8),
                "Unsupported point classname.");
            ReadEntity(input, op, d.base);
            continue;
        }
        if (op.kind == 3) Require(op.id == 0, "New brush IDs belong to Hammer.");
        else {
            auto found = objects.find({(op.kind == 2 || op.kind == 6) ? 2 : 1, op.id});
            Require(found != objects.end(), "Missing, hidden, grouped or duplicate target.");
            op.object = found->second;
            objects.erase(found);
        }
        if (op.kind == 2 || op.kind == 6) { ReadEntity(input, op, d.base); continue; }
        std::set<int> ids;
        if (op.object) {
            int n = Get<int>(op.object + 0x1b0);
            auto first = Get<Address>(op.object + 0x1a0);
            for (int k = 0; k < n; ++k) {
                auto face = first + k * faceStride;
                Require(Get<int>(face + 0x2c8) == -1, "Use terrain tools on displacements.");
                ids.insert(Get<int>(face + 0x2b8));
            }
        }
        if (op.kind == 4) {
            Require(Get<int>(Get<Address>(d.doc + 0xb88) + 0x28) == 0,
                "Clear the selection before removing solids.");
            continue;
        }
        int n = input.Next<int>();
        if (op.kind == 5) Require(n > 0 && n <= 128 && n <= ids.size(), "Invalid material face selection.");
        else Require(n >= 4 && n <= 128 && (!op.object || n == static_cast<int>(ids.size())), "Unexpected face count.");
        for (int k = 0; k < n; ++k) {
            Plane plane{};
            plane.id = input.Next<int>();
            Require(op.object ? ids.erase(plane.id) == 1 : plane.id == 0, "Unknown face ID.");
            if (op.kind != 5) for (auto& f : plane.points) f = Coordinate(input);
            if (!op.object || op.kind == 5) {
                plane.material = Text(input, 220);
                plane.u = Text(input, 180);
                plane.v = Text(input, 180);
            }
            op.planes.emplace_back(std::move(plane));
        }
    }
    Require(input.hex.empty(), "Trailing workshop payload.");
    return plan;
}

void Entity(const Document& d, const ChangeSet& op) {
    auto obj = op.object;
    auto props = obj + 0x190;
    for (const auto& key : op.erased)
        reinterpret_cast<void(*)(Address, const char*)>(d.base + 0x21fcb0)(props, key.c_str());
    if (op.replaceOutputs)
        reinterpret_cast<void(*)(Address)>(d.base + 0x64750)(props);
    for (const auto& [key, value] : op.keys)
        reinterpret_cast<void(*)(Address, const char*, const char*)>(d.base + 0x2231b0)(props, key.c_str(), value.c_str());
    for (const auto& [key, value] : op.connections)
        reinterpret_cast<void(*)(const char*, const char*, Address)>(d.base + 0x64dd0)(key.c_str(), value.c_str(), props);
    if (op.move) {
        std::array<float, 16> movement{};
        movement[0] = movement[5] = movement[10] = movement[15] = 1;
        for (int axis = 0; axis < 3; ++axis)
            movement[axis * 4 + 3] = op.origin[axis] - Get<float>(obj + 0x50 + axis * 4);
        reinterpret_cast<void(*)(Address, const float*)>(d.base + 0x21fd30)(obj, movement.data());
    }
    reinterpret_cast<void(*)(Address, int)>(d.base + 0x20cb60)(obj, 3);
}

void SetPlane(Address base, Address face, const Plane& plane, bool materialOnly) {
    struct SideContext { Address face; Address texture; bool badAxes; } side{face, 0, false};
    auto field = reinterpret_cast<int(*)(const char*, const char*, SideContext*)>(base + 0x22da70);
    if (!materialOnly) {
        const auto& p = plane.points;
        char text[320];
        int written = std::snprintf(text, sizeof(text), "(%.9g %.9g %.9g) (%.9g %.9g %.9g) (%.9g %.9g %.9g)",
            p[0],p[1],p[2],p[3],p[4],p[5],p[6],p[7],p[8]);
        Require(written > 0 && written < sizeof(text), "Invalid face plane.");
        field("plane", text, &side);
        reinterpret_cast<void(*)(Address)>(base + 0x226b60)(face);
    }
    if (!plane.id || materialOnly) {
        field("uaxis", plane.u.c_str(), &side);
        field("vaxis", plane.v.c_str(), &side);
        Require(!side.badAxes, "Invalid material axes.");
        auto texture = reinterpret_cast<Address(*)(Address, const char*, int, int)>(base + 0x186e20)(
            base + 0xc0b3d0, plane.material.c_str(), 0, 1);
        Require(texture != 0, "Unknown brush texture.");
        reinterpret_cast<void(*)(Address, Address, bool)>(base + 0x232b80)(face, texture, false);
    }
}

void Solid(const Document& d, ChangeSet& op, Address history) {
    auto base = d.base;
    if (op.kind == 4) {
        reinterpret_cast<void(*)(Address, Address)>(base + 0xb8b00)(d.doc, op.object);
        return;
    }
    auto solid = op.object;
    if (!solid) {
        auto storage = reinterpret_cast<Address(*)(size_t)>(base + 0x277a0)(0x230);
        Require(storage != 0, "Editor allocation failed.");
        solid = reinterpret_cast<Address(*)(Address, Address)>(base + 0x252750)(storage, 0);
    }
    for (const auto& plane : op.planes) {
        Address face = 0;
        if (op.object) {
            auto first = Get<Address>(solid + 0x1a0);
            for (int k = 0; k < Get<int>(solid + 0x1b0); ++k) {
                auto current = first + k * faceStride;
                if (Get<int>(current + 0x2b8) == plane.id) { face = current; break; }
            }
        } else {
            face = reinterpret_cast<Address(*)(Address)>(base + 0x252e30)(solid + 0x1a0);
            reinterpret_cast<void(*)(Address, Address)>(base + 0x49fe0)(face, solid);
        }
        Require(face && Get<Address>(face) == base + 0x9a9920 && Get<Address>(face + 0x40) == solid,
            "Face ownership changed.");
        SetPlane(base, face, plane, op.kind == 5);
    }
    if (op.kind == 5) {
        reinterpret_cast<void(*)(Address, int)>(base + 0x20cb60)(solid, 3);
        return;
    }
    auto rebuild = reinterpret_cast<bool(*)(Address, int, Address)>(base + 0x253e20);
    Require(rebuild(solid, 0, 0) && Get<int>(solid + 0x1b0) == op.planes.size(), "Hammer rejected the convex solid.");
    reinterpret_cast<void(*)(Address, bool)>(base + 0x252ee0)(solid, false);
    if (!op.object) {
        reinterpret_cast<void(*)(Address, Address, Address, bool)>(base + 0xb2980)(d.doc, solid, 0, true);
        reinterpret_cast<void(*)(Address, Address, bool)>(base + 0x89550)(history, solid, true);
        op.id = Get<int>(solid + 0x140);
        op.object = solid;
    }
    reinterpret_cast<void(*)(Address, int)>(base + 0x20cb60)(solid, 3);
}

void Apply(const Document& d, std::vector<ChangeSet>& plan, bool& started) {
    Require(Get<Address>(d.base + documentClass + 0xc8) == d.base + 0xd2850 &&
        Get<Address>(d.base + documentClass + 0x238) == d.base + 0xb2980 &&
        Get<Address>(d.base + scene::entityClass + 0x88) == d.base + 0x21fd30 &&
        Get<Address>(d.base + solidClass + 0x150) == d.base + 0x252ee0, "Incompatible map interface.");
    auto history = reinterpret_cast<Address(*)()>(d.base + 0x88e50)();
    Require(history != 0, "History unavailable.");
    started = true;
    reinterpret_cast<void(*)(Address, Address, Address, int)>(d.base + 0x89810)(history, 0, d.base + 0x9995a0, 0);
    for (const auto& op : plan) if (op.kind <= 2 || op.kind == 5 || op.kind == 6)
        reinterpret_cast<void(*)(Address, Address)>(d.base + 0x89210)(history, op.object);
    for (auto& op : plan) {
        if (op.kind == 7) {
            // The editor's point factory registers creation on the current history mark.
            op.object = reinterpret_cast<Address(*)(Address, const char*, float, float, float)>(d.base + 0xb8280)(
                d.doc, op.className.c_str(), op.origin[0], op.origin[1], op.origin[2]);
            Require(op.object && Get<Address>(op.object) == d.base + scene::entityClass &&
                Get<Address>(op.object + 0x190) == d.base + 0x9a9880, "Unexpected point entity.");
            op.move = false;
            Entity(d, op);
        }
        else if (op.kind == 2 || op.kind == 6) Entity(d, op);
        else Solid(d, op, history);
    }
    reinterpret_cast<void(*)(Address, int)>(d.base + 0xd2850)(d.doc, 1);
    RedrawWindow(d.window, nullptr, nullptr, RDW_INVALIDATE | RDW_ALLCHILDREN);
}

bool TryApply(const Document& d, std::vector<ChangeSet>& plan, bool& started) {
#ifdef _MSC_VER
    __try { Apply(d, plan, started); return true; }
    __except (GetExceptionCode() == EXCEPTION_ACCESS_VIOLATION ? EXCEPTION_EXECUTE_HANDLER : EXCEPTION_CONTINUE_SEARCH) {
        return false;
    }
#else
    Apply(d, plan, started);
    return true;
#endif
}
} // namespace workshop
