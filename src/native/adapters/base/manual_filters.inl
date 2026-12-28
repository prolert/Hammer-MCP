// Manual VisGroups only. Run on the same thread that owns the Filter
// Control. No global pointer input, focus switch, selection or Show All.
namespace filters {
struct Row {
    HTREEITEM item{};
    int state{};
    bool leaf = false, onScreen = false;
    RECT label{};
    std::wstring name;
};
struct Tree {
    HWND window{};
    std::vector<Row> rows;
    std::string hex;
};
HWND Find(HWND frame) {
    HWND panel = nullptr;
    EnumChildWindows(frame, [](HWND child, LPARAM result) -> BOOL {
        if (GetDlgCtrlID(child) != 59399 || !GetDlgItem(child, 1097)) return TRUE;
        *reinterpret_cast<HWND*>(result) = child;
        return FALSE;
    }, reinterpret_cast<LPARAM>(&panel));
    HWND tree = panel ? GetDlgItem(panel, 1097) : nullptr;
    wchar_t kind[64]{};
    Require(tree && GetWindowThreadProcessId(tree, nullptr) == GetCurrentThreadId() &&
        GetClassNameW(tree, kind, 64) && _wcsicmp(kind, L"SysTreeView32") == 0,
        "Manual VisGroups panel unavailable. Dock the Filter Control and choose User.");
    return tree;
}
Tree Read(HWND frame) {
    Tree t;
    HWND tree = t.window = Find(frame);
    int count = TreeView_GetCount(tree);
    Require(count >= 0 && count <= 4096, "Unexpected VisGroup count.");
    Number(t.hex, count);
    RECT client{};
    Require(GetClientRect(tree, &client), "Filter tree unavailable.");
    bool visible = IsWindowVisible(tree) && IsWindowEnabled(tree);
    std::vector<std::pair<HTREEITEM, int>> pending{{TreeView_GetRoot(tree), 0}};
    while (!pending.empty()) {
        auto [item, depth] = pending.back();
        pending.pop_back();
        if (!item) continue;
        Require(depth <= 64 && t.rows.size() < static_cast<size_t>(count), "Unexpected VisGroup hierarchy.");
        auto child = TreeView_GetChild(tree, item);
        pending.emplace_back(TreeView_GetNextSibling(tree, item), depth);
        pending.emplace_back(child, depth + 1);
        auto& row = t.rows.emplace_back();
        row.item = item;
        row.leaf = !child;
        wchar_t name[512]{};
        TVITEMW info{};
        info.mask = TVIF_TEXT | TVIF_STATE;
        info.hItem = item;
        info.stateMask = TVIS_STATEIMAGEMASK;
        info.pszText = name;
        info.cchTextMax = 512;
        Require(SendMessageW(tree, TVM_GETITEMW, 0, reinterpret_cast<LPARAM>(&info)) &&
            name[0] && name[510] == 0, "Manual VisGroup label unavailable.");
        row.name = name;
        row.state = (info.state & TVIS_STATEIMAGEMASK) >> 12;
        row.onScreen = visible && TreeView_GetItemRect(tree, item, &row.label, TRUE) &&
            row.label.top >= 0 && row.label.bottom <= client.bottom &&
            row.label.left > 0 && row.label.left < client.right;
        Number(t.hex, depth);
        Number(t.hex, row.state);
        Number(t.hex, row.leaf);
        Number(t.hex, row.onScreen);
        Number(t.hex, static_cast<int>(row.name.size() * sizeof(wchar_t)));
        Hex(t.hex, row.name.data(), row.name.size() * sizeof(wchar_t));
        Require(t.hex.size() <= 1500000, "Manual VisGroup tree exceeds the transfer limit.");
    }
    Require(t.rows.size() == static_cast<size_t>(count), "Filter tree changed.");
    return t;
}

std::string Run(HWND frame, const Document& active, const std::string& id, const Request& r, bool& started) {
    auto tree = Read(frame);
    if (r.groupIndex != -1) {
        Require(r.groupIndex >= 0 && size_t(r.groupIndex) < tree.rows.size() && (r.desiredState == 1 || r.desiredState == 2) &&
            !GetCapture() && r.patch == tree.hex, "Stale manual VisGroup tree or active input.");
        Require(active == scene::last.doc && scene::last.revision == r.sceneRevision &&
            scene::Capture(active, 0, true).records == scene::last.records, "Refresh the active scene before filtering.");
        const auto& row = tree.rows[r.groupIndex];
        Require(row.onScreen && row.leaf && (row.state == 1 || row.state == 2) && row.state != r.desiredState,
            "Need one visible, unambiguous manual leaf with a different check state.");
        for (const auto& other : tree.rows)
            Require(other.item == row.item || _wcsicmp(row.name.c_str(), other.name.c_str()) != 0, "Ambiguous VisGroup name.");
        int y = (row.label.top + row.label.bottom) / 2;
        int x = row.label.left - 1;
        for (; x >= 0 && x >= row.label.left - 128; --x) {
            TVHITTESTINFO hit{};
            hit.pt = {x, y};
            if (TreeView_HitTest(tree.window, &hit) == row.item && (hit.flags & TVHT_ONITEMSTATEICON)) break;
        }
        Require(x >= 0 && x >= row.label.left - 128 && x < 32768 && y < 32768 &&
            Active(frame, r.document) == active, "Checkbox outside the visible User tab.");
        started = true;
        SendMessageW(tree.window, WM_LBUTTONDOWN, MK_LBUTTON, MAKELPARAM(x, y));
        SendMessageW(tree.window, WM_LBUTTONUP, 0, MAKELPARAM(x, y));
        return "{\"type\":\"filter_posted\",\"id\":\"" + id + "\"}";
    }
    return "{\"type\":\"manual_filters\",\"id\":\"" + id + "\",\"tree\":\"" + tree.hex + "\"}";
}
} // namespace filters

// Document manual-group metadata. All editor fields and entry points belong to
// terrain::Supported's exact 8873 x64 image. No window coordinates or native
// addresses are accepted from the caller. Resolve every object for each request.
namespace manualgroups {
struct Group {
    Address object{};
    int id{}, parent{}, state{}, color{};
    std::array<uint8_t, 0xb8> body{};
    std::vector<int> brushes, entities;
};
struct Snapshot {
    std::map<int, Group> groups;
    std::map<scene::Key, Address> objects;
    std::string hex;
};
struct Edit {
    int action{}, id{}, parent{}, shown{};
    std::string name;
    std::vector<std::pair<scene::Key, Address>> targets;
};

std::vector<Address> Vector(Address vector, int limit) {
    std::array<uint8_t, 0x20> body{};
    ReadBlock(vector, body.data(), body.size());
    int count = Field<int>(body.data(), 0x10), allocated = Field<int>(body.data(), 8);
    Require(count >= 0 && count <= allocated && count <= limit, "Invalid editor group collection.");
    std::vector<Address> rows(count);
    ReadBlock(Field<Address>(body.data(), 0), rows.data(), rows.size() * sizeof(Address));
    return rows;
}

Snapshot Read(const Document& d) {
    Snapshot t;
    auto all = Vector(Get<Address>(d.doc + 0xbc8), 4096);
    auto roots = Vector(Get<Address>(d.doc + 0xbd0), 4096);
    std::map<Address, int> identities;
    std::set<int> ids;
    for (auto object : all) {
        std::array<uint8_t, 0xb8> body{};
        ReadBlock(object, body.data(), body.size());
        int id = Field<int>(body.data(), 0xb0), state = Field<int>(body.data(), 0xb4);
        Require(id > 0 && ids.insert(id).second && identities.emplace(object, id).second &&
            Field<uint8_t>(body.data(), 0x28) <= 1 && state >= -1 && state <= 2 &&
            strnlen(reinterpret_cast<const char*>(body.data() + 0x29), 128) < 128,
            "Invalid editor VisGroup identity or state.");
        if (Field<uint8_t>(body.data(), 0x28)) continue;
        Group row;
        row.object = object; row.id = id; row.state = state; row.body = body;
        row.color = Field<int>(body.data(), 0xa9);
        Require(row.color >= 0 && row.color <= 0xffffff, "Invalid manual VisGroup color.");
        t.groups.emplace(id, std::move(row));
    }
    std::set<Address> rootSet(roots.begin(), roots.end());
    Require(rootSet.size() == roots.size(), "Duplicate root VisGroup.");
    for (auto& [id, row] : t.groups) {
        auto parent = Field<Address>(row.body.data(), 0x20);
        Require(!parent || identities.contains(parent), "Missing parent VisGroup.");
        row.parent = parent ? identities.at(parent) : 0;
        Require(parent ? t.groups.contains(row.parent) && !rootSet.contains(row.object) : rootSet.contains(row.object),
            "Manual group has an automatic or inconsistent parent.");
        std::set<int> seen{id};
        for (auto next = parent; next;) {
            Require(identities.contains(next) && seen.size() <= 64 && seen.insert(identities.at(next)).second,
                "Invalid manual VisGroup hierarchy.");
            next = Get<Address>(next + 0x20);
        }
        auto children = Vector(row.object, 4096);
        std::set<Address> unique;
        for (auto child : children)
            Require(identities.contains(child) && unique.insert(child).second && Get<Address>(child + 0x20) == row.object,
                "Inconsistent VisGroup child list.");
        Require(children.size() == std::count_if(all.begin(), all.end(), [&](Address child) {
            return Get<Address>(child + 0x20) == row.object;
        }), "Incomplete VisGroup child list.");
    }

    struct Object { Address object, parent; int depth; };
    std::vector<Object> pending{{d.world, 0, 0}};
    std::set<Address> visited;
    size_t edges = 0;
    while (!pending.empty()) {
        auto [object, parent, depth] = pending.back(); pending.pop_back();
        Require(depth <= 128 && visited.size() < 500000 && visited.insert(object).second,
            "Invalid group member hierarchy.");
        auto kind = Get<Address>(object);
        bool solid = kind == d.base + solidClass, entity = kind == d.base + scene::entityClass;
        if (!solid && !entity && kind != d.base + scene::groupClass && object != d.world) continue;
        Require(!parent || Get<Address>(object + 0x40) == parent, "Member changed parent.");
        if (solid || entity) {
            int id = Get<int>(object + 0x140);
            Require(id > 0 && t.objects.emplace(scene::Key{solid ? 1 : 2, id}, object).second, "Duplicate group member ID.");
            std::set<Address> unique;
            for (auto group : Vector(object + 0x150, 4096)) {
                Require(identities.contains(group) && unique.insert(group).second && ++edges <= 262144,
                    "Invalid object VisGroup membership.");
                auto found = t.groups.find(identities.at(group));
                if (found != t.groups.end()) (solid ? found->second.brushes : found->second.entities).push_back(id);
            }
        }
        if (solid) continue;
        for (auto child : Vector(object + 0x100, 100000)) pending.push_back({child, object, depth + 1});
    }
    Number(t.hex, static_cast<int>(t.groups.size()));
    for (auto& [id, row] : t.groups) {
        Number(t.hex, id); Number(t.hex, row.parent); Number(t.hex, row.state); Number(t.hex, row.color);
        std::string name;
        scene::Text(name, row.body.data() + 0x29, 128);
        Hex(t.hex, name.data(), name.size());
        for (auto* members : {&row.brushes, &row.entities}) {
            std::sort(members->begin(), members->end());
            Number(t.hex, static_cast<int>(members->size()));
            for (int member : *members) Number(t.hex, member);
        }
    }
    Require(t.hex.size() <= 5472264, "Manual group snapshot exceeds budget.");
    return t;
}

Edit Decode(const Snapshot& snapshot, const Request& r) {
    Require(r.patch.size() <= 5000 && r.revision == snapshot.hex, "Stale manual groups. Read visgroup_native again.");
    Input input{r.patch}; Edit edit;
    edit.action = input.Next<int>(); edit.id = input.Next<int>(); edit.parent = input.Next<int>(); edit.shown = input.Next<int>();
    Require(edit.action >= 1 && edit.action <= 7 && edit.parent >= 0, "Unknown manual group operation.");
    edit.name = workshop::Text(input, 127, true);
    Require((edit.action == 2 ? edit.id == 0 : snapshot.groups.contains(edit.id)) &&
        (!edit.parent || snapshot.groups.contains(edit.parent)), "Missing manual group ID.");
    Require(edit.action == 1 ? edit.shown == 0 || edit.shown == 1 : edit.shown == -1, "Unexpected visibility field.");
    Require((edit.action == 2 || edit.action == 3) ? !edit.name.empty() : edit.name.empty(), "Unexpected group name.");
    Require(edit.name.empty() || _stricmp(edit.name.c_str(), "Auto"), "Auto is reserved for automatic editor groups.");
    Require((edit.action == 2 || edit.action == 4) || edit.parent == 0, "Unexpected parent group.");
    int parent = edit.action == 3 ? snapshot.groups.at(edit.id).parent : edit.parent;
    if (edit.action == 4) {
        for (int next = edit.parent; next; next = snapshot.groups.at(next).parent)
            Require(next != edit.id, "Manual group parenting cycle.");
    }
    if (edit.action == 2 || edit.action == 3 || edit.action == 4) {
        const char* name = edit.action == 4 ? reinterpret_cast<const char*>(snapshot.groups.at(edit.id).body.data() + 0x29) : edit.name.c_str();
        for (const auto& [id, row] : snapshot.groups)
            Require(id == edit.id || row.parent != parent || _stricmp(name, reinterpret_cast<const char*>(row.body.data() + 0x29)),
                "Sibling manual group name already exists.");
    }
    if (edit.action == 1) {
        std::set<int> descendants{edit.id};
        bool added = true;
        while (added) {
            added = false;
            for (const auto& [id, row] : snapshot.groups)
                if (descendants.contains(row.parent)) added |= descendants.insert(id).second;
        }
        bool members = false;
        for (const auto& [id, row] : snapshot.groups)
            members |= descendants.contains(id) && (!row.brushes.empty() || !row.entities.empty());
        Require(snapshot.groups.at(edit.id).state != -1 && members, "Empty group has no object visibility.");
    }
    if (edit.action == 5) for (const auto& [id, row] : snapshot.groups)
        Require(row.parent != edit.id, "Delete leaf groups only. Reparent children explicitly first.");
    int count = input.Next<int>();
    Require((edit.action == 6 || edit.action == 7) ? count >= 1 && count <= 256 : count == 0, "Invalid membership target count.");
    std::set<scene::Key> seen;
    for (int i = 0; i < count; ++i) {
        int kind = input.Next<int>(), id = input.Next<int>();
        scene::Key key{kind, id};
        Require((kind == 1 || kind == 2) && snapshot.objects.contains(key) && seen.insert(key).second,
            "Missing or duplicate member ID.");
        if (edit.action == 7) {
            const auto& group = snapshot.groups.at(edit.id);
            const auto& members = kind == 1 ? group.brushes : group.entities;
            Require(std::find(members.begin(), members.end(), id) != members.end(), "Cannot remove an absent membership.");
        }
        edit.targets.push_back({key, snapshot.objects.at(key)});
    }
    Require(input.hex.empty(), "Trailing manual group packet.");
    return edit;
}

void Apply(const Document& d, const Snapshot& before, const Edit& edit, bool& started, int& created) {
    Require(Get<Address>(d.base + documentClass + 0xc8) == d.base + 0xd2850 &&
        Get<Address>(d.base + solidClass + 0xa8) == d.base + 0x20b090 &&
        Get<Address>(d.base + scene::entityClass + 0xa8) == d.base + 0x20b090,
        "Incompatible manual group interface.");
    Address object = edit.action == 2 ? 0 : before.groups.at(edit.id).object;
    Address parent = edit.parent ? before.groups.at(edit.parent).object : 0;
    started = true;
    switch (edit.action) {
    case 1:
        reinterpret_cast<void(*)(Address, Address, bool)>(d.base + 0xd5930)(d.doc, object, edit.shown != 0);
        break;
    case 2:
        object = reinterpret_cast<Address(*)(Address, const char*, bool)>(d.base + 0xd4d90)(d.doc, edit.name.c_str(), false);
        Require(object && Get<uint8_t>(object + 0x28) == 0, "Manual group creation failed.");
        created = Get<int>(object + 0xb0);
        if (parent) reinterpret_cast<void(*)(Address, Address, Address)>(d.base + 0xd5890)(d.doc, object, parent);
        break;
    case 3:
        // The editor's own VisGroup key loader handles the exact 'name' field.
        reinterpret_cast<int(*)(const char*, const char*, Address)>(d.base + 0x18d250)("name", edit.name.c_str(), object);
        break;
    case 4:
        reinterpret_cast<void(*)(Address, Address, Address)>(d.base + 0xd5890)(d.doc, object, parent);
        break;
    case 5:
        // The editor removes memberships and records its group deletion; no map objects are deleted.
        reinterpret_cast<void(*)(Address, Address)>(d.base + 0xd5850)(d.doc, object);
        break;
    case 6:
    case 7:
        for (const auto& [key, member] : edit.targets) {
            Require(Get<Address>(member) == d.base + (key.first == 1 ? solidClass : scene::entityClass), "Member type changed.");
            reinterpret_cast<void(*)(Address, Address)>(d.base + (edit.action == 6 ? 0x20b090 : 0x20d110))(member, object);
        }
        break;
    }
    reinterpret_cast<void(*)(Address)>(d.base + 0xd5b60)(d.doc);
    reinterpret_cast<void(*)(Address)>(d.base + 0xd4c00)(d.doc);
    reinterpret_cast<void(*)(Address, int)>(d.base + 0xd2850)(d.doc, 1);
    // Refresh the normal filter tree through the editor frame, without a dialog.
    auto main = reinterpret_cast<Address(*)()>(d.base + 0xa78f0)();
    if (main) reinterpret_cast<void(*)(Address, int)>(d.base + 0xab170)(main, 0x400);
    RedrawWindow(d.window, nullptr, nullptr, RDW_INVALIDATE | RDW_ALLCHILDREN);
}

bool TryApply(const Document& d, const Snapshot& before, const Edit& edit, bool& started, int& created) {
#ifdef _MSC_VER
    __try { Apply(d, before, edit, started, created); return true; }
    __except ((GetExceptionCode() == EXCEPTION_ACCESS_VIOLATION || GetExceptionCode() == EXCEPTION_IN_PAGE_ERROR) ?
        EXCEPTION_EXECUTE_HANDLER : EXCEPTION_CONTINUE_SEARCH) { return false; }
#else
    Apply(d, before, edit, started, created); return true;
#endif
}

std::string Run(HWND frame, const Document& active, const std::string& id, const Request& r, bool& started) {
    auto before = Read(active);
    if (r.patch.empty())
        return "{\"type\":\"manual_groups\",\"id\":\"" + id + "\",\"tree\":\"" + before.hex + "\"}";
    Require(!GetCapture() && active == scene::last.doc && scene::last.revision == r.sceneRevision &&
        scene::Capture(active, 0, true).records == scene::last.records && Active(frame, r.document) == active,
        "Stale scene or active input. Read scene_live and visgroup_native again.");
    auto edit = Decode(before, r);
    int created = 0;
    Require(TryApply(active, before, edit, started, created), "Native group operation faulted. Inspect the document.");
    Require(Active(frame, r.document) == active, "Document changed during manual group operation.");
    auto after = Read(active);
    return "{\"type\":\"groups_applied\",\"id\":\"" + id + "\",\"createdGroupId\":" + std::to_string(created) +
        ",\"tree\":\"" + after.hex + "\"}";
}
} // namespace manualgroups
