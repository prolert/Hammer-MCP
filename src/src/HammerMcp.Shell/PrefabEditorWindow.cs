using System.Runtime.InteropServices;

namespace HammerMcp.Shell;

public sealed class PrefabEditorPasteException(string message,Exception inner,bool originalTabRestored,string sourcePath)
    : InvalidOperationException(message,inner)
{
    public bool OriginalTabRestored { get; }=originalTabRestored;
    public string SourcePath { get; }=sourcePath;
}

public sealed partial class HammerBrushWindow
{
    // The verified editor has its own object clipboard. Reserve the Windows clipboard
    // only during synchronous Copy, without reading, emptying or republishing user data.
    [LibraryImport("user32.dll", EntryPoint="CreateWindowExW", StringMarshalling=StringMarshalling.Utf16)]
    private static partial nint CreateClipboardWindow(uint extendedStyle, string className, nint name, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameters);
    [LibraryImport("user32.dll")]
    private static partial int DestroyWindow(nint window);
    [LibraryImport("user32.dll")]
    private static partial int OpenClipboard(nint owner);
    [LibraryImport("user32.dll")]
    private static partial int CloseClipboard();

    /// <summary>Copy a verified owned source document and paste it once in the original document.</summary>
    public void PastePrefabFile(HammerProcess editor,string path,Action<string> inspectSource,Action beforePaste,Action? copied=null)
    {
        EnsureReady();
        if(HammerViewportCapture.IsIconic(Frame)) throw new InvalidOperationException("Editor prefab paste requires an unminimized Hammer++ window.");
        if(!editor.TryGetStandaloneSource1(out bool plus) || !plus || editor.ProcessId!=ProcessId || editor.MainWindow!=Frame)
            throw new InvalidOperationException("The selected Hammer++ process changed.");
        var view=HammerViewportCapture.CameraPane(Document);
        if(view==0) throw new InvalidOperationException("A 3D viewport in the original document is required.");
        var documents=new HammerEditorDocuments(()=>HammerProcess.Refresh(ProcessId) is { } p && p.MainWindow==Frame &&
            p.ExePath.Equals(editor.ExePath,StringComparison.OrdinalIgnoreCase)?p:null);
        var original=documents.Inspect();
        if(original.ActiveWindow!=Document.ToInt64() || original.DialogBlocked)
            throw new InvalidOperationException("The original document changed or a dialog is active before prefab import.");
        bool copySent=false;
        try
        {
        documents.OpenAsync(path,true,30000,CancellationToken.None).GetAwaiter().GetResult();
        var source=new HammerBrushWindow(editor);
        var cleanTitle=TerrainTitle(source.Document);
        SourceUnchanged();
        string snapshot=source.SnapshotText();
        SourceUnchanged();
        inspectSource(snapshot);
        SourceUnchanged();
        Send(Frame,WmCommand,HammerMcp.Core.Registry.MenuCommands.SelectAll);
        SourceUnchanged();
        // A null HWND can be shared by unrelated clipboard users. Give this call its
        // own message-only window, created and destroyed on the same thread.
        var guard=CreateClipboardWindow(0,"STATIC",0,0,0,0,0,0,-3,0,0,0);
        if (guard==0) throw new InvalidOperationException("Cannot guard the clipboard. No copy was sent.");
        try
        {
            if (OpenClipboard(guard)==0)
                throw new InvalidOperationException("The Windows clipboard is busy. No editor copy or paste was sent.");
            try
            {
                copySent=true;
                copied?.Invoke();
                Send(Frame,WmCommand,32942);
            }
            finally
            {
                if (CloseClipboard()==0)
                    throw new InvalidOperationException("Failed to release the clipboard guard. No paste was sent.");
            }
        }
        finally { DestroyWindow(guard); }
        SourceUnchanged();
        documents.Activate(editor.OpenMapPath ?? throw new InvalidOperationException("The original path was lost."));
        EnsureReady();
        if(HammerViewportCapture.CameraPane(Document)!=view) throw new InvalidOperationException("The original viewport changed before paste.");
        beforePaste();
        PasteTerrainInPlace();
        EnsureReady();
        NativeMethods.GetWindowThreadProcessId(source.Document,out var owner);
        if(owner!=ProcessId || TerrainTitle(source.Document)!=cleanTitle || cleanTitle.Contains('*'))
            throw new InvalidOperationException("The owned prefab source changed after paste and was left open.");
        Send(source.Document,0x0010); // Close only our clean inactive source document.
        NativeMethods.GetWindowThreadProcessId(source.Document,out var remaining);
        if(remaining!=0) throw new InvalidOperationException("The owned source did not close. Inspect its tab and any editor prompt.");
        EnsureReady();
        if(HammerViewportCapture.CameraPane(Document)!=view) throw new InvalidOperationException("The original viewport changed after paste.");
        Send(view,0x0200,0,(48<<16)|48);

        void SourceUnchanged()
        {
            source.EnsureReady();
            if(source.Document==Document || !IsActive(path) || cleanTitle.Contains('*') ||
                !TerrainTitle(source.Document).Equals(cleanTitle,StringComparison.Ordinal))
                throw new InvalidOperationException("The owned prefab source changed. Its tab was left open for inspection.");
        }
        }
        catch(Exception ex) when(ex is not OutOfMemoryException)
        {
            bool restored=false;
            if(!copySent)
            {
                try
                {
                    var now=documents.Inspect();
                    var source=now.Tabs.SingleOrDefault(t=>t.Path!=null && t.Path.Equals(path,StringComparison.OrdinalIgnoreCase));
                    bool originalsIntact=original.Tabs.All(old=>now.Tabs.Any(t=>t.Window==old.Window &&
                        t.Title==old.Title && t.Path==old.Path && t.Modified==old.Modified));
                    if(!now.DialogBlocked && source is { Modified:false,Active:true } &&
                        now.ProcessId==original.ProcessId && now.ProcessStartedUtcTicks==original.ProcessStartedUtcTicks &&
                        now.FrameWindow==original.FrameWindow && now.MdiWindow==original.MdiWindow && originalsIntact &&
                        now.Tabs.Count==original.Tabs.Count+1)
                    {
                        documents.Activate(editor.OpenMapPath ?? throw new InvalidOperationException("The original path was lost."));
                        restored=ActiveDocument(Frame)==Document;
                    }
                }
                catch(Exception recovery) when(recovery is not OutOfMemoryException) { }
            }
            throw new PrefabEditorPasteException(ex.Message+(restored?
                " The original tab was restored. The owned temporary source was left open for inspection.":
                " No tab recovery was confirmed. Inspect the active tab and any dialog before continuing."),ex,restored,path);
        }
    }
}
