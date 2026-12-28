using System.Runtime.Versioning;
using System.Text;
using HammerMcp.Core.Maps;
using HammerMcp.Shell;

namespace HammerMcp.Server.Tools;

public sealed record PrefabEditorResult(bool Ok,string Mode,string Message,string? Revision=null,
    PrefabComplexVerification? Verification=null,string? SourceFile=null,bool EditorCopySent=false,
    bool Saved=false,int? UndoSteps=null,PrefabEditorNormalization[]? Normalizations=null,bool? OriginalTabRestored=null,
    string? Warning=null);

[SupportedOSPlatform("windows")]
public sealed partial class TerrainTools
{
    internal PrefabEditorResult ApplyEditorPrefab(string revision,PrefabComplexPrepared prepared,bool preview,bool allowClipboardOverwrite,
        string? configName=null)
    {
        static PrefabEditorResult Refuse(string reason)=>new(false,"refused",reason);
        try
        {
            _=PrefabComplexNative.VerifyPreviewHash(prepared,prepared.PreviewHash,true);
            if(prepared.Report.BrushDefinitions.Any(b=>b.Hidden) || prepared.Report.EntityDefinitions.Any(e=>e.Hidden) ||
                prepared.Vmf.Contains("\"visgroupshown\" \"0\"",StringComparison.Ordinal) ||
                prepared.Vmf.Contains("\"visgroupautoshown\" \"0\"",StringComparison.Ordinal))
                return Refuse("Editor Copy selects only visible objects. Hidden prefab objects or visibility-disabled memberships are unsupported.");
            Binding context;
            HammerProcess process;
            lock(Gate)
            {
                context=Bind().Bound;
                process=target.Current() ?? throw new InvalidOperationException("No bound editor is active.");
                if(target.SavedVmf!=null || target.Adapter?.CanUseScene!=true || !IsPlusPlus(process))
                    return Refuse("Require the selected native-scene Hammer++ document.");
                if(HammerViewportCapture.IsMinimized(process)) return Refuse("Editor paste requires an unminimized Hammer++ window. No restore was requested.");
                if(ReadWorld(context.Path).Revision!=revision) return Refuse("Stale scene revision. Preview the current target again.");
                if(preview) return new(true,"preview","Editor route will open an owned temporary source, replace the internal Hammer++ object clipboard on explicit authorization, paste once in place and verify full exports.",revision);
                if(!allowClipboardOverwrite) return Refuse("Editor paste requires explicit allowClipboardOverwrite=true. Preview does not access the clipboard.");
            }
                return target.Changes.Run("Paste verified grouped prefab through Hammer++ and verify original objects, groups, memberships and I/O",Apply,
                    r=>(r.Ok,r.Message),Refuse);

                PrefabEditorResult Apply()
                {
                    lock(Gate)
                    {
                        bool dispatched=false,clipboard=false;
                        string? temp=null;
                        try
                        {
                            using var camera=target.TryUseCamera();
                            if(camera==null) return Refuse("Another tool is using the editor camera.");
                            if(Bind().Bound!=context || ReadWorld(context.Path).Revision!=revision)
                                return Refuse("The original document or scene changed before paste.");
                            var window=new HammerBrushWindow(process);
                            if(window.Document!=context.Window) return Refuse("The original MDI document changed.");
                            string before=window.SnapshotText();
                            PrefabComplexEditor.ValidateHierarchy(before);
                            if(Bind().Bound!=context || ReadWorld(context.Path).Revision!=revision)
                                return Refuse("The original scene changed during verification export.");
                            var assetSelection=data.Select(configName);
                            var assets=assetSelection.Active is { } config?data.Assets(config):null;
                            var textureSizes=new Dictionary<string,PrefabTextureDimensions?>(StringComparer.OrdinalIgnoreCase);
                            PrefabTextureDimensions? TextureDimensions(string material)
                            {
                                if(textureSizes.TryGetValue(material,out var known)) return known;
                                var texture=SceneAssets.Texture(material,assets,1);
                                var size=texture.Fallback?null:new PrefabTextureDimensions(texture.SourceWidth,texture.SourceHeight);
                                textureSizes.Add(material,size);
                                return size;
                            }
                            string directory=Path.Combine(Path.GetTempPath(),"Hammer-MCP","Prefabs",Guid.NewGuid().ToString("N"));
                            Directory.CreateDirectory(directory);
                            temp=Path.Combine(directory,"source.vmf");
                            using(var file=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.Read))
                            using(var writer=new StreamWriter(file,new UTF8Encoding(false))) writer.Write(prepared.Vmf);
                            var adapter=target.Adapter;
                            var effective=prepared;
                            window.PastePrefabFile(process,temp,source=>
                            {
                                effective=PrefabComplexEditor.AdoptSource(prepared,source,TextureDimensions);
                            },()=>
                            {
                                if(target.Control.Paused || !ReferenceEquals(target.Adapter,adapter) || Bind().Bound!=context ||
                                    ReadWorld(context.Path).Revision!=revision)
                                    throw new InvalidOperationException("The target changed before Paste Special. Inspect the active tab and clipboard before retrying.");
                                dispatched=true;
                            },()=>clipboard=true);
                            if(Bind().Bound!=context) throw new InvalidOperationException("The target document changed after paste.");
                            string after=window.SnapshotText();
                            if(Bind().Bound!=context) throw new InvalidOperationException("The target document changed during verification.");
                            var verified=PrefabComplexEditor.Verify(before,after,effective);
                            _world=null;
                            var final=ReadWorld(context.Path);
                            var journal=MapActivity.Record(context.Path,()=>new MapActionEntry("prefab_editor_paste","verified")
                            {
                                RevisionBefore=revision,RevisionAfter=final.Revision,
                                MapVersionBefore=context.Version,MapVersionAfter=final.SavedVersion,
                                Created=verified.CreatedBrushIds.Select(MapActivity.Brush).Concat(verified.CreatedEntityIds.Select(MapActivity.Entity)).ToArray()
                            });
                            int colors=effective.EditorNormalizations.Count(n=>n.Kind=="groupColor");
                            string? normalizationWarning=colors==0?null:$"Hammer changed {colors} explicitly assigned editor colors to their top-level group color. The normalizations list shows the previous and actual values.";
                            return new(true,"editor","Paste and full hierarchy verified. The editor document is unsaved. Inspect Undo before relying on its grouping."+
                                (journal==null?"":" "+journal),final.Revision,verified,temp,true,
                                Normalizations:effective.EditorNormalizations,Warning:normalizationWarning);
                        }
                        catch(Exception ex) when(Recoverable(ex) || ex is System.ComponentModel.Win32Exception)
                        {
                            _world=null;
                            return new(false,dispatched?"inspect":"refused",ex.Message+
                                " Inspect the editor tabs and Undo history before any retry. The owned temporary source may remain open.",
                                SourceFile:temp,EditorCopySent:clipboard,
                                OriginalTabRestored:(ex as PrefabEditorPasteException)?.OriginalTabRestored);
                        }
                    }
                }
        }
        catch(Exception ex) when(Recoverable(ex) || ex is System.ComponentModel.Win32Exception) { return Refuse(ex.Message); }
    }
}
