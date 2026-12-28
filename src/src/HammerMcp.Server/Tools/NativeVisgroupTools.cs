using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using HammerMcp.Core.Maps;
using ModelContextProtocol.Server;

namespace HammerMcp.Server.Tools;

public sealed record NativeVisgroupResult(bool Ok, string Mode, string Message, string? Revision = null,
    string? SceneRevision = null, object? Groups = null, int? CreatedGroupId = null, int[]? ChangedBrushes = null,
    int[]? ChangedEntities = null, bool? Minimized = null, double? ElapsedMs = null);

[McpServerToolType]
[SupportedOSPlatform("windows")]
public sealed class NativeVisgroupTools(TerrainTools terrain)
{
    [McpServerTool(Name="visgroup_native",Destructive=false,Idempotent=false)]
    [Description("Read and directly edit manual VisGroups in the matched Hammer++ document, including nested, off-screen and hidden memberships. Requires hammer_status.adapter.nativeVisgroups. Omit edit to list all manual groups and a fresh opaque revision; includeMembers=true returns object IDs. For preview supply that revision and edit={action,groupId,name,parentId,shown,brushIds,entityIds}. Actions: visible sets shown for a non-empty group and its descendants; create uses name and optional parentId (0=root); rename uses exact groupId and name; parent reparents one group; delete removes one LEAF group while preserving map objects; assign/remove add/remove only the explicit brush/entity memberships. New names require 1..127 printable ASCII without quotes; Auto is reserved by the editor. Existing Unicode names can be read and addressed by ID. Automatic groups cannot be edited. preview=false commits after checking document, scene and the complete group snapshot. No dialogs, mouse input, scrolling, focus changes, selection commands, VMF exports, clipboard or file replacement. Hiding can deselect hidden objects through normal editor visibility updates. Uses the editor's typed group methods on its UI thread and verifies the returned metadata and unchanged geometry/properties. Leaves the map unsaved. Undo grouping is not guaranteed for group metadata; use explicit inverse operations after re-reading. mode=inspect means dispatch may have occurred: inspect before another change and never retry automatically.")]
    public NativeVisgroupResult Manage(NativeVisgroupEdit? edit=null,string? revision=null,bool preview=true,bool includeMembers=false) =>
        terrain.ManageNativeGroups(edit,revision,preview,includeMembers);
}

public sealed partial class TerrainTools
{
    internal NativeVisgroupResult ManageNativeGroups(NativeVisgroupEdit? edit,string? revision,bool preview,bool includeMembers)
    {
        static NativeVisgroupResult Refuse(string message)=>new(false,"refused",message);
        static object Rows(NativeVisgroups groups,bool members)=>groups.Groups.Select(g=>new
        {
            g.Id,g.ParentId,g.Name,g.State,shown=g.State is 0 or 1?(bool?)(g.State==1):null,
            colorRgb=new[]{g.Color&255,(g.Color>>8)&255,(g.Color>>16)&255},
            brushCount=g.BrushIds.Length,entityCount=g.EntityIds.Length,
            brushIds=members?g.BrushIds:null,entityIds=members?g.EntityIds:null
        }).ToArray();
        long start=Stopwatch.GetTimestamp();
        try
        {
            Binding bound; WorldRead before; NativeVisgroups groups; NativeVisgroupPlan plan;
            lock(Gate)
            {
                bound=Bind().Bound;
                if(target.Adapter is not {CanUseManualGroups:true} adapter)
                    return Refuse("Require hammer_status.adapter.nativeVisgroups on the matched editor build.");
                before=ReadWorld(bound.Path);
                var response=adapter.ManualGroupsAsync(bound.Window).GetAwaiter().GetResult();
                if((string?)response["type"]!="manual_groups"||(string?)response["tree"] is not {} hex)
                    return Refuse((string?)response["message"]??"No native manual group snapshot.");
                if(Bind().Bound!=bound||!ReferenceEquals(target.Adapter,adapter)) return Refuse("The selected editor or document changed.");
                groups=NativeVisgroups.Parse(hex,before.Revision);
                if(edit==null)
                {
                    if(!preview) return Refuse("Supply an explicit edit to commit.");
                    return new(true,"list","Manual document groups and current memberships.",groups.Revision,before.Revision,Rows(groups,includeMembers),
                        Minimized:before.Minimized,ElapsedMs:Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                }
                plan=NativeVisgroupPlan.Create(groups,revision??"",edit);
                foreach(int id in edit.BrushIds??[]) if(!before.Scene.Brushes.ContainsKey(id))return Refuse($"Brush #{id} is absent from the current scene.");
                foreach(int id in edit.EntityIds??[]) if(!before.Scene.Entities.ContainsKey(id))return Refuse($"Entity #{id} is absent from the current scene.");
                if(preview) return new(true,"preview","Checked native manual group operation. No change dispatched.",groups.Revision,before.Revision,
                    Rows(groups,includeMembers),Minimized:before.Minimized,ElapsedMs:Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
            return target.Changes.Run($"Direct manual VisGroup {edit.Action} in {Path.GetFileName(bound.Path)}",Apply,
                result=>(result.Ok,result.Message),Refuse);

            NativeVisgroupResult Apply()
            {
                lock(Gate)
                {
                    bool sent=false;
                    try
                    {
                        if(Bind().Bound!=bound||target.Adapter is not {CanUseManualGroups:true} adapter)
                            return Refuse("Document or native group capability changed. Read visgroup_native again.");
                        var current=ReadWorld(bound.Path);
                        if(current.Revision!=before.Revision)return Refuse("Scene changed after preview. Read visgroup_native again.");
                        sent=true;
                        var reply=adapter.ManualGroupsAsync(bound.Window,before.Scene.Revision,groups.Hex,plan.Packet).GetAwaiter().GetResult();
                        if((string?)reply["type"]=="refused")return Refuse((string?)reply["message"]??"Native group operation refused.");
                        if((string?)reply["type"]!="groups_applied"||(string?)reply["tree"] is not {} hex)
                            throw new InvalidDataException((string?)reply["message"]??"Unclear native group response.");
                        if(Bind().Bound!=bound||!ReferenceEquals(target.Adapter,adapter))throw new InvalidOperationException("Document changed during group edit.");
                        var after=ReadWorld(bound.Path);
                        var final=NativeVisgroups.Parse(hex,after.Revision);
                        int? created=plan.Verify(final);
                        if((int?)reply["createdGroupId"]!=(created??0))throw new InvalidDataException("Native group creation identity was not confirmed.");
                        plan.VerifyScene(before.Scene,after.Scene);
                        var brushes=after.Scene.ChangedBrushes(before.Scene);var entities=after.Scene.ChangedEntities(before.Scene);
                        string? warning=MapActivity.Record(before.Path,()=>MapActivity.Scene("visgroup_native_"+edit.Action,before,after));
                        return new(true,"native","Direct group operation verified. The map is unsaved. Undo grouping was not asserted."+
                            (warning==null?"":" "+warning),final.Revision,after.Revision,Rows(final,includeMembers),created,
                            brushes.Take(512).ToArray(),entities.Take(512).ToArray(),after.Minimized,Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                    }
                    catch(Exception ex) when(Recoverable(ex))
                    {
                        if(!sent)return Refuse(ex.Message);
                        _world=null;
                        return new(false,"inspect",ex.Message+" Dispatch may have occurred. Inspect the document and its groups before editing again.");
                    }
                }
            }
        }
        catch(Exception ex) when(Recoverable(ex)){return Refuse(ex.Message);}
    }

}
