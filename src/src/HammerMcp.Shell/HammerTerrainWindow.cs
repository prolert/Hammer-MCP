using HammerMcp.Core.Registry;

namespace HammerMcp.Shell;

public sealed partial class HammerBrushWindow
{
    public string SnapshotText() => ExportVmf(File.ReadAllText);

    /// <summary>Open a generated VMF using the editor that owns this document. Never closes the original.</summary>
    public void OpenTerrainFile(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path) ||
            !path.EndsWith(".vmf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The generated VMF must exist.");
        Dialog(0xe101, "Open", dialog =>
        {
            nint field = 0;
            WaitUntil(() => (field = FindEdit(dialog, 1148)) != 0 ||
                (field = FindEdit(dialog, 1001)) != 0 || (field = FindEdit(dialog, 1152)) != 0);
            if (field == 0) field = FindEdit(dialog, 1152);
            if (field == 0) throw new InvalidOperationException("Hammer did not expose the filename.");
            SetText(field, path);
        }, ExportTimeoutMs, opensDocument: true);
        if (!WaitUntil(() => IsActive(path)))
            throw new InvalidOperationException("Hammer did not activate the generated document.");
    }

    private bool IsActive(string path)
    {
        var current = ActiveDocument(Frame);
        return current != 0 && current != Document &&
            TerrainTitle(current).StartsWith(path + " - ", StringComparison.OrdinalIgnoreCase);
    }

    public void PasteTerrainFile(HammerProcess editor, string path, Action beforePaste)
    {
        var view = HammerViewportCapture.CameraPane(Document);
        if (view == 0) throw new InvalidOperationException("Restore a 3D viewport in the target document.");
        OpenTerrainFile(path);
        var source = new HammerBrushWindow(editor);
        var cleanTitle = TerrainTitle(source.Document);
        RequireUnchangedSource();
        Send(Frame, WmCommand, MenuCommands.SelectAll);
        RequireUnchangedSource();
        Send(Frame, WmCommand, 32942);
        RequireUnchangedSource();

        // Keep the clipboard source alive through Paste Special. Closing the document
        // earlier can crash Hammer++ while it resolves copied displacement handles.
        var mdi = NativeMethods.FindWindowEx(Frame, 0, "MDIClient", null);
        if (mdi == 0) throw new InvalidOperationException("Hammer document manager unavailable.");
        Send(mdi, 0x0222, Document);
        EnsureReady();
        RefreshActiveView();
        beforePaste();
        PasteTerrainInPlace();
        EnsureReady();
        NativeMethods.GetWindowThreadProcessId(source.Document, out var owner);
        if (owner != ProcessId || TerrainTitle(source.Document) != cleanTitle)
            throw new InvalidOperationException("The section changed after paste. Its document was left open.");
        Send(source.Document, 0x0010); // WM_CLOSE on the clean, inactive generated section only
        NativeMethods.GetWindowThreadProcessId(source.Document, out var remainingPid);
        if (remainingPid != 0)
            throw new InvalidOperationException("Section did not close. Inspect the active tab and any save prompt.");
        RefreshActiveView();

        void RefreshActiveView()
        {
            EnsureReady();
            if (HammerViewportCapture.CameraPane(Document) != view)
                throw new InvalidOperationException("The original camera pane changed during paste.");
            // WM_MDIACTIVATE alone leaves Hammer++ 8873's current map and ID allocator
            // pointing at the copied section. Notify only this pane, without moving the cursor.
            Send(view, 0x0200, 0, (48 << 16) | 48);
            EnsureReady();
        }

        void RequireUnchangedSource()
        {
            source.EnsureReady();
            var title = TerrainTitle(source.Document);
            if (!IsActive(path) || title.Contains('*') ||
                !title.Equals(cleanTitle, StringComparison.Ordinal))
                throw new InvalidOperationException("The terrain section changed or is marked modified. Its document was left open and must be inspected before retrying.");
        }
    }

    /// <summary>Assign the currently selected replacement to an existing, uniquely named manual VisGroup.</summary>
    public void RestoreTerrainVisgroup(string name)
    {
        Dialog(32925, "Move To Visgroup", dialog =>
        {
            void Toggle(int id, int value)
            {
                var button = Control(dialog, id, "Button");
                if (Send(button, BmGetCheck) != value) Send(button, BmClick);
                if (Send(button, BmGetCheck) != value)
                    throw new InvalidOperationException($"Could not set VisGroup control {id}.");
            }

            Toggle(1192, 1); // existing group
            Toggle(1633, 0); // keep other memberships
            Toggle(1635, 0); // don't hide objects
            var tree = Control(dialog, 1634, "SysTreeView32");
            int count = checked((int)Send(tree, 0x1105)); // TVM_GETCOUNT
            if (count is <= 0 or > 4096) throw new InvalidOperationException("Unexpected VisGroup tree size.");
            var matches = new List<nint>();
            var seen = new HashSet<nint>();
            var pending = new Stack<nint>();
            pending.Push(Send(tree, 0x110a, 0)); // TVGN_ROOT
            while (pending.TryPop(out var node))
            {
                if (node == 0) continue;
                if (!seen.Add(node) || seen.Count > count)
                    throw new InvalidOperationException("The VisGroup tree changed.");
                var id = checked((int)Send(tree, 0x112b, node)); // TVM_MAPHTREEITEMTOACCID
                if (string.Equals(HammerSelectionStatus.ChildName(tree, id), name, StringComparison.OrdinalIgnoreCase))
                    matches.Add(node);
                pending.Push(Send(tree, 0x110a, 1, node)); // TVGN_NEXT
                pending.Push(Send(tree, 0x110a, 4, node)); // TVGN_CHILD
            }
            if (seen.Count != count || matches.Count != 1)
                throw new InvalidOperationException("Expected one matching existing VisGroup.");
            if (Send(tree, 0x110b, 9, matches[0]) == 0 || Send(tree, 0x110a, 9) != matches[0])
                throw new InvalidOperationException("VisGroup selection did not match.");
        });
    }

    private static unsafe string TerrainTitle(nint document)
    {
        var length = NativeMethods.GetWindowTextLength(document);
        if (length is <= 0 or > 32767)
            throw new InvalidOperationException("Hammer did not expose a complete terrain document title.");
        var buffer = new char[length + 1];
        fixed (char* text = buffer)
        {
            var copied = NativeMethods.GetWindowText(document, text, buffer.Length);
            if (copied != length || NativeMethods.GetWindowTextLength(document) != length)
                throw new InvalidOperationException("The terrain document title changed while checking it.");
            return new string(text, 0, copied);
        }
    }

    private void PasteTerrainInPlace()
    {
        Dialog(0x8099, "Paste Special", h =>
        {
            SetText(Edit(h, 1172), "1");
            foreach (var id in new[] { 1173, 1174, 1175, 1180, 1181, 1182 }) SetText(Edit(h, id), "0");
            foreach (var id in new[] { 1183, 1179 })
            {
                var control = Control(h, id, "Button");
                int desired = id == 1183 ? 1 : 0;
                if (Send(control, BmGetCheck) != desired) Send(control, BmClick);
                if (Send(control, BmGetCheck) != desired)
                    throw new InvalidOperationException("Hammer refused Paste Special's placement options.");
            }
        });
    }
}
