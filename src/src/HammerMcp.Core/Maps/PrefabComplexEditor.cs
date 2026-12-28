using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace HammerMcp.Core.Maps;

public sealed record PrefabComplexVerification(int[] CreatedBrushIds, int[] CreatedEntityIds, int[] CreatedGroupIds,
    int[] CreatedVisGroupIds, IReadOnlyDictionary<int,int> PreviewToActualIds, IReadOnlyDictionary<int,int> PreviewToActualVisGroupIds);

/// <summary>Compare editor exports with the entire requested group graph and unchanged destination objects.</summary>
public static class PrefabComplexEditor
{
    public static void ValidateHierarchy(string text) => _ = Describe(PrefabDocument.Parse(text));

    public static PrefabComplexPrepared AdoptSource(PrefabComplexPrepared prepared, string readback,
        Func<string,PrefabTextureDimensions?>? textureDimensions=null)
    {
        _ = PrefabComplexNative.VerifyPreviewHash(prepared,prepared.PreviewHash,true);
        var empty=PrefabDocument.Empty().Write();
        var (normalized,changes)=NormalizeReadback(prepared.Vmf,readback,textureDimensions);
        _=Compare(empty,readback,normalized,true);
        // Keep the editor's assigned IDs/defaults as the authoritative source of the later paste.
        return prepared with { Vmf=readback, PreviewHash=Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(readback))),
            EditorNormalizations=[..prepared.EditorNormalizations,..changes] };
    }

    private static (string Text,PrefabEditorNormalization[] Changes) NormalizeReadback(string expectedText,string readback,
        Func<string,PrefabTextureDimensions?>? textureDimensions)
    {
        var expected=PrefabDocument.Parse(expectedText);
        var actual=PrefabDocument.Parse(readback);
        var shape=Describe(expected);
        var actualIds=actual.Identified().ToDictionary(n=>n.Id);
        var changes=new List<PrefabEditorNormalization>();
        foreach(var node in shape.Groups.Values.Concat(shape.Objects.Values.Select(o=>o.Node)))
        {
            int root=node.Id;
            while(shape.Parent[root] is { } p) root=p;
            if(root==node.Id || !shape.Groups.TryGetValue(root,out var rootGroup)) continue;
            var editor=node.Children.SingleOrDefault(n=>n.Is("editor"));
            var color=editor?.Get("color");
            var inherited=rootGroup.Children.SingleOrDefault(n=>n.Is("editor"))?.Get("color");
            if(color==null || inherited==null || color==inherited || !actualIds.TryGetValue(node.Id,out var same)) continue;
            var observed=same.Children.SingleOrDefault(n=>n.Is("editor"))?.Get("color");
            if(observed==inherited)
            {
                editor!.Set("color",inherited);
                changes.Add(new("groupColor",node.Id,root,color,inherited));
            }
        }
        foreach(var side in expected.Identified().Where(n=>n.Is("side")))
        {
            if(!actualIds.TryGetValue(side.Id,out var same)) continue;
            var material=side.Get("material") ?? "";
            foreach(var axis in new[]{"uaxis","vaxis"})
            {
                var previous=side.Get(axis);var observed=same.Get(axis);
                if(previous==null || observed==null || Signature(new(axis,previous))==Signature(new(axis,observed))) continue;
                var dimensions=textureDimensions?.Invoke(material);
                int period=axis=="uaxis"?dimensions?.Width??0:dimensions?.Height??0;
                if(period is <=0 or >65536) throw new InvalidDataException($"Side {side.Id} texture shift changed; resolve the material's real VTF dimensions with configName before accepting periodic wrapping.");
                double[] Numbers(string value)
                {
                    var fields=value.Split([' ','[',']'],StringSplitOptions.RemoveEmptyEntries);
                    if(fields.Length!=5) throw new InvalidDataException("Invalid UV axis readback.");
                    var result=fields.Select(x=>double.Parse(x,CultureInfo.InvariantCulture)).ToArray();
                    if(result.Any(n=>!double.IsFinite(n))) throw new InvalidDataException("Nonfinite UV axis readback.");
                    return result;
                }
                var old=Numbers(previous);var now=Numbers(observed);
                if(new[]{0,1,2,4}.Any(i=>Math.Abs(old[i]-now[i])>1e-6) ||
                    Math.Abs((old[3]-now[3])/period-Math.Round((old[3]-now[3])/period))>1e-6)
                    throw new InvalidDataException($"Side {side.Id} changed UV direction, scale or a nonperiodic texture shift.");
                side.Set(axis,observed);
                changes.Add(new("textureShift",side.Id,null,previous,observed));
            }
        }
        return(expected.Write(),changes.ToArray());
    }

    public static PrefabComplexVerification Verify(string before, string after, PrefabComplexPrepared prepared)
    {
        _ = PrefabComplexNative.VerifyPreviewHash(prepared,prepared.PreviewHash,true);
        return Compare(before,after,prepared.Vmf,false);
    }

    private sealed record Shape(Dictionary<int,PrefabNode> Groups, Dictionary<int,PrefabObject> Objects,
        Dictionary<int,int?> Parent, IReadOnlyList<VisGroupInfo> VisGroups);

    private static Shape Describe(PrefabDocument document)
    {
        var groups=document.World.Children.Where(n=>n.Is("group") && n.Value==null).ToDictionary(n=>n.Id);
        if (document.Root.Descendants().Count(n=>n.Is("group") && n.Value==null)!=groups.Count)
            throw new InvalidDataException("Only world-level editor group definitions are supported.");
        var objects=document.Objects().ToDictionary(o=>o.Node.Id);
        var all=groups.Keys.Concat(objects.Keys).ToHashSet();
        var parents=new Dictionary<int,int?>();
        var vis=VisGroupVmf.List(document.Write());
        var visIds=vis.Select(g=>g.Id).ToHashSet();
        foreach(var node in groups.Values.Concat(objects.Values.Select(o=>o.Node)))
        {
            var editors=node.Children.Where(n=>n.Is("editor")).ToArray();
            if(editors.Length>1 || editors.Any(n=>n.Value!=null)) throw new InvalidDataException("Ambiguous editor metadata.");
            var editor=editors.SingleOrDefault();
            int? parent=editor?.Get("groupid") is { } raw?PrefabNode.Positive(raw,"groupid"):null;
            if(parent is { } p && (!groups.ContainsKey(p) || p==node.Id)) throw new InvalidDataException("Missing or cyclic parent group.");
            parents.Add(node.Id,parent);
            var memberships=editor?.Children.Where(n=>n.Is("visgroupid")).Select(n=>PrefabNode.Positive(n.Value,"visgroupid")).ToArray()??[];
            if(memberships.Distinct().Count()!=memberships.Length || memberships.Any(i=>!visIds.Contains(i)))
                throw new InvalidDataException("Dangling or duplicate VisGroup membership.");
        }
        foreach(int id in all)
        {
            var seen=new HashSet<int>();
            int? current=id;
            while(current is { } p)
            {
                if(!seen.Add(p)) throw new InvalidDataException("Cyclic editor hierarchy.");
                current=parents[p];
            }
        }
        return new(groups,objects,parents,vis);
    }

    private static PrefabComplexVerification Compare(string beforeText,string afterText,string wantedText,bool additions)
    {
        var before=PrefabDocument.Parse(beforeText);
        var after=PrefabDocument.Parse(afterText);
        var wanted=PrefabDocument.Parse(wantedText);
        var original=Describe(before);var current=Describe(after);var expected=Describe(wanted);
        var originalIds=before.Identified().Select(n=>n.Id).ToHashSet();
        foreach(var old in original.Objects.Values)
            if(!current.Objects.TryGetValue(old.Node.Id,out var same) || old.Hidden!=same.Hidden || old.Owner?.Id!=same.Owner?.Id)
                throw new InvalidDataException("Existing object visibility or brush-entity ownership changed during insertion.");
        foreach(var old in before.Identified().Where(n=>!n.Is("world")))
        {
            var actual=after.Identified().SingleOrDefault(n=>n.Id==old.Id);
            if(actual==null || Signature(old)!=Signature(actual))
                throw new InvalidDataException($"Existing {old.Name} #{old.Id} changed during insertion.");
        }
        if(!additions)
        {
            string Globals(PrefabDocument doc)=>Signature(new("",null,doc.Root.Children.Where(n=>
                !n.Is("world")&&!n.Is("entity")&&!n.Is("hidden")&&!n.Is("visgroups")&&!n.Is("versioninfo")&&!n.Is("viewsettings")&&!n.Is("cameras")).Select(n=>n.Clone()).ToList()));
            if(Globals(before)!=Globals(after) || Signature(new("world",null,before.World.Children.Where(n=>!n.Is("solid")&&!n.Is("group")&&!n.Is("hidden")&&!n.Is("mapversion")).ToList()))!=
                Signature(new("world",null,after.World.Children.Where(n=>!n.Is("solid")&&!n.Is("group")&&!n.Is("hidden")&&!n.Is("mapversion")).ToList())))
                throw new InvalidDataException("Existing global map properties changed during insertion.");
        }
        foreach(var old in original.VisGroups)
        {
            var actual=current.VisGroups.SingleOrDefault(v=>v.Id==old.Id);
            if(actual==null || old.Name!=actual.Name || old.Color!=actual.Color || old.ParentId!=actual.ParentId ||
                !old.ObjectIds.Order().SequenceEqual(actual.ObjectIds.Where(originalIds.Contains).Order()))
                throw new InvalidDataException("Existing manual VisGroup changed during insertion.");
        }
        var newGroups=current.Groups.Where(x=>!original.Groups.ContainsKey(x.Key)).ToDictionary();
        var newObjects=current.Objects.Where(x=>!original.Objects.ContainsKey(x.Key)).ToDictionary();
        var oldVis=original.VisGroups.Select(v=>v.Id).ToHashSet();
        var newVis=current.VisGroups.Where(v=>!oldVis.Contains(v.Id)).ToList();
        if(newGroups.Count!=expected.Groups.Count || newObjects.Count!=expected.Objects.Count || newVis.Count!=expected.VisGroups.Count)
            throw new InvalidDataException("Inserted object/group count differs from the reviewed prefab.");
        var ids=new Dictionary<int,int>();var vgids=new Dictionary<int,int>();
        void Groups(int? expectedParent,int? actualParent)
        {
            var candidates=newGroups.Values.Where(n=>current.Parent[n.Id]==actualParent && !ids.ContainsValue(n.Id)).ToList();
            foreach(var group in expected.Groups.Values.Where(n=>expected.Parent[n.Id]==expectedParent))
            {
                string Tree(Shape shape,PrefabNode node)=>CoreSignature(node)+"["+
                    string.Join("|",shape.Objects.Values.Where(o=>shape.Parent[o.Node.Id]==node.Id).Select(o=>CoreSignature(o.Node)).Order())+
                    string.Join("|",shape.Groups.Values.Where(g=>shape.Parent[g.Id]==node.Id).Select(g=>Tree(shape,g)).Order())+"]";
                var match=candidates.FirstOrDefault(n=>Tree(expected,group)==Tree(current,n));
                if(match==null && additions) match=candidates.FirstOrDefault(n=>FieldsRetained(group,n));
                if(match==null) throw new InvalidDataException("Inserted editor group structure or metadata differs from the reviewed prefab.");
                ids.Add(group.Id,match.Id);candidates.Remove(match);
                Groups(group.Id,match.Id);
            }
            if(candidates.Count!=0) throw new InvalidDataException("Unexpected inserted group parent.");
        }
        Groups(null,null);
        foreach(var item in expected.Objects.Values)
        {
            int? parent=expected.Parent[item.Node.Id] is { } p?ids[p]:null;
            var candidates=newObjects.Values.Where(o=>current.Parent[o.Node.Id]==parent && o.Hidden==item.Hidden &&
                (additions?FieldsRetained(item.Node,o.Node):CoreSignature(item.Node)==CoreSignature(o.Node))).ToArray();
            if(candidates.Length==0) throw new InvalidDataException("Inserted geometry, entity properties or I/O differs from the reviewed prefab.");
            var actual=candidates.OrderBy(o=>o.Node.Id).First();
            ids.Add(item.Node.Id,actual.Node.Id);newObjects.Remove(actual.Node.Id);
            var oldSides=item.Node.Children.Where(n=>n.Is("side")).ToArray();
            var newSides=actual.Node.Children.Where(n=>n.Is("side")).ToList();
            foreach(var side in oldSides)
            {
                var same=newSides.FirstOrDefault(n=>additions?FieldsRetained(side,n):CoreSignature(side)==CoreSignature(n));
                if(same==null) throw new InvalidDataException("Inserted side differs from its reviewed geometry/material/UV.");
                ids.Add(side.Id,same.Id);newSides.Remove(same);
            }
            if(newSides.Count!=0) throw new InvalidDataException("Unexpected inserted side count.");
        }
        foreach(var group in expected.VisGroups.OrderBy(v=>Depth(v,expected.VisGroups)))
        {
            int? parent=group.ParentId is { } p?vgids[p]:null;
            var candidates=newVis.Where(v=>v.Name==group.Name&&v.ParentId==parent&&v.Color==group.Color).ToArray();
            if(candidates.Length!=1) throw new InvalidDataException("Inserted manual VisGroup hierarchy differs from the reviewed prefab.");
            vgids.Add(group.Id,candidates[0].Id);newVis.Remove(candidates[0]);
        }
        foreach(var node in expected.Groups.Values.Concat(expected.Objects.Values.Select(o=>o.Node)))
        {
            var actual=after.Identified().Single(n=>n.Id==ids[node.Id]);
            int[] Members(PrefabNode n)=>n.Children.Where(c=>c.Is("editor")).SelectMany(e=>e.Children.Where(c=>c.Is("visgroupid"))).Select(c=>PrefabNode.Positive(c.Value,"visgroupid")).Order().ToArray();
            if(!Members(node).Select(id=>vgids[id]).Order().SequenceEqual(Members(actual)))
                throw new InvalidDataException("Inserted manual VisGroup membership differs from the reviewed prefab.");
        }
        return new(expected.Objects.Values.Where(o=>o.Node.Is("solid")).Select(o=>ids[o.Node.Id]).ToArray(),
            expected.Objects.Values.Where(o=>o.Node.Is("entity")).Select(o=>ids[o.Node.Id]).ToArray(),
            expected.Groups.Keys.Select(i=>ids[i]).ToArray(),vgids.Values.ToArray(),ids,vgids);
    }

    private static int Depth(VisGroupInfo node,IReadOnlyList<VisGroupInfo> groups)
    {
        int depth=0;var seen=new HashSet<int>();
        while(node.ParentId is { } p)
        {
            if(!seen.Add(p)) throw new InvalidDataException("Cyclic VisGroup hierarchy.");
            node=groups.Single(g=>g.Id==p);depth++;
        }
        return depth;
    }
    private static string CoreSignature(PrefabNode node)=>Signature(node,true);
    private static string Signature(PrefabNode node,bool core=false)
    {
        string name=node.Name.ToLowerInvariant();
        if(node.Value is { } value)
        {
            if(name is "material" or "classname") value=value.ToLowerInvariant();
            if(name=="plane") value=PlaneEquation(value);
            if(name is "origin" or "uaxis" or "vaxis" or "angles" or "rotation" or "lightmapscale" or "smoothing_groups")
                value=Regex.Replace(value,@"[-+]?(?:\d*\.\d+|\d+\.?)(?:[eE][-+]?\d+)?",m=>
                    double.Parse(m.Value,CultureInfo.InvariantCulture).ToString("G9",CultureInfo.InvariantCulture));
            if(name.StartsWith("on",StringComparison.Ordinal) && VmfConnection.Parse(node.Name,value) is { } output)
                value=$"{output.Target}|{output.Input}|{output.Parameter}|{output.Delay.ToString("G9",CultureInfo.InvariantCulture)}|{output.TimesToFire}";
            return name+":"+value.Length+":"+value;
        }
        var children=node.Children.Where(n=>!core || !n.Is("id")&&!n.Is("groupid")&&!n.Is("visgroupid"))
            .Where(n=>!core || !n.Is("editor") || n.Children.Any(c=>!c.Is("groupid")&&!c.Is("visgroupid")))
            .Select(n=>Signature(n,core));
        return name+"{"+string.Join("|",node.Is("connections")?children:children.Order(StringComparer.Ordinal))+"}";
    }

    private static string PlaneEquation(string value)
    {
        var fields=value.Split([' ','(',')'],StringSplitOptions.RemoveEmptyEntries);
        if(fields.Length!=9) throw new InvalidDataException("Invalid plane sample count.");
        var p=fields.Select(x=>double.Parse(x,CultureInfo.InvariantCulture)).ToArray();
        if(p.Any(x=>!double.IsFinite(x))) throw new InvalidDataException("Nonfinite plane sample.");
        double bx=p[3]-p[0],by=p[4]-p[1],bz=p[5]-p[2];
        double cx=p[6]-p[0],cy=p[7]-p[1],cz=p[8]-p[2];
        double nx=by*cz-bz*cy,ny=bz*cx-bx*cz,nz=bx*cy-by*cx;
        double length=Math.Sqrt(nx*nx+ny*ny+nz*nz);
        if(!double.IsFinite(length) || length<1e-9) throw new InvalidDataException("Degenerate plane samples.");
        nx/=length;ny/=length;nz/=length;
        double distance=-(nx*p[0]+ny*p[1]+nz*p[2]);
        static string Number(double n,int digits)
        {
            double rounded=Math.Round(n,digits);
            return rounded==0?"0":rounded.ToString("G17",CultureInfo.InvariantCulture);
        }
        return string.Join(" ",Number(nx,10),Number(ny,10),Number(nz,10),Number(distance,6));
    }
    private static bool FieldsRetained(PrefabNode expected,PrefabNode actual)
    {
        if(!expected.Is(actual.Name)) return false;
        if(expected.Value!=null) return Signature(expected)==Signature(actual);
        var candidates=actual.Children.Where(n=>!n.Is("id")&&!n.Is("groupid")&&!n.Is("visgroupid")).ToList();
        foreach(var child in expected.Children.Where(n=>!n.Is("id")&&!n.Is("groupid")&&!n.Is("visgroupid")))
        {
            var match=candidates.FirstOrDefault(n=>FieldsRetained(child,n));
            if(match==null) return false;
            candidates.Remove(match);
        }
        return true;
    }
}
