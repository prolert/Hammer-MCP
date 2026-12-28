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
