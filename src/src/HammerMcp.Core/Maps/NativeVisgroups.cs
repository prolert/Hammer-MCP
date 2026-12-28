using System.Security.Cryptography;
using System.Text;

namespace HammerMcp.Core.Maps;

public sealed record NativeVisgroup(int Id, int ParentId, string Name, int State, int Color, int[] BrushIds, int[] EntityIds);
public sealed record NativeVisgroupEdit(string Action, int GroupId = 0, string? Name = null, int ParentId = 0,
    bool? Shown = null, int[]? BrushIds = null, int[]? EntityIds = null);

/// <summary>Manual editor group metadata, including hidden and nested membership. Contains no editor addresses.</summary>
public sealed class NativeVisgroups
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    public const int MaxEdges = 262144;
    public const int MaxHex = 2 * (4 + 4096 * 412 + MaxEdges * 4);
    public NativeVisgroup[] Groups { get; }
    public string Revision { get; }
    public string Hex { get; }
    private NativeVisgroups(string hex, NativeVisgroup[] groups, string revision) => (Hex, Groups, Revision) = (hex, groups, revision);

    public NativeVisgroup Require(int id) => Groups.SingleOrDefault(g => g.Id == id) ?? throw new KeyNotFoundException($"Manual VisGroup #{id} is absent.");

    public static NativeVisgroups Parse(string hex, string sceneRevision)
    {
        ArgumentNullException.ThrowIfNull(hex);
        ArgumentException.ThrowIfNullOrEmpty(sceneRevision);
        static InvalidDataException Bad() => new("Malformed native manual VisGroup snapshot.");
        if (hex.Length is < 8 or > MaxHex || hex.Length % 2 != 0 || sceneRevision.Length > 200 || sceneRevision.Any(char.IsControl)) throw Bad();
        byte[] bytes;
        try { bytes = Convert.FromHexString(hex); } catch (FormatException) { throw Bad(); }
        using var buffer = new MemoryStream(bytes, false);
        using var reader = new BinaryReader(buffer, Utf8);
        int total = 0;
        int Int() { if (buffer.Length - buffer.Position < 4) throw Bad(); return reader.ReadInt32(); }
        int[] Members()
        {
            int n = Int();
            if (n is < 0 or > 100000 || (total += n) > MaxEdges || buffer.Length - buffer.Position < 4L*n) throw Bad();
            var ids = new int[n];
            for (int j=0;j<n;j++) { ids[j]=Int(); if (ids[j]<=0 || j>0 && ids[j]<=ids[j-1]) throw Bad(); }
            return ids;
        }
        int count = Int();
        if (count is < 0 or > 4096) throw Bad();
        var groups = new NativeVisgroup[count];
        for (int i=0;i<count;i++)
        {
            int id=Int(), parent=Int(), state=Int(), color=Int(), length=Int();
            if (id<=0 || parent<0 || parent==id || state is < -1 or > 2 || color is < 0 or > 0xffffff ||
                length is < 1 or > 384 || buffer.Length-buffer.Position<length) throw Bad();
            string name;
            try { name=Utf8.GetString(reader.ReadBytes(length)); } catch (DecoderFallbackException) { throw Bad(); }
            if (name.Any(char.IsControl) || string.IsNullOrWhiteSpace(name)) throw Bad();
            groups[i]=new(id,parent,name,state,color,Members(),Members());
        }
        if (buffer.Position != buffer.Length || groups.Select(g=>g.Id).Distinct().Count()!=groups.Length) throw Bad();
        var index=groups.ToDictionary(g=>g.Id);
        foreach (var group in groups)
        {
            int parent=group.ParentId;
            var seen=new HashSet<int> {group.Id};
            while (parent!=0)
            {
                if (!seen.Add(parent) || seen.Count>65 || !index.TryGetValue(parent,out var row)) throw Bad();
                parent=row.ParentId;
            }
        }
        string revision=Convert.ToHexStringLower(SHA256.HashData(Utf8.GetBytes(sceneRevision+"\n"+Convert.ToHexString(bytes))));
        return new(Convert.ToHexString(bytes),groups,revision);
    }
}

/// <summary>Preflight and exact metadata verification for one typed editor group operation.</summary>
public sealed class NativeVisgroupPlan
{
    public NativeVisgroupEdit Edit { get; }
    public string Packet { get; }
    private readonly NativeVisgroups _before;
    private NativeVisgroupPlan(NativeVisgroups before, NativeVisgroupEdit edit, string packet) => (_before,Edit,Packet)=(before,edit,packet);

    public static NativeVisgroupPlan Create(NativeVisgroups snapshot, string revision, NativeVisgroupEdit edit)
    {
        ArgumentNullException.ThrowIfNull(snapshot); ArgumentNullException.ThrowIfNull(edit);
        static void Check(bool condition,string text) { if (!condition) throw new ArgumentException(text); }
        if (revision!=snapshot.Revision) throw new InvalidOperationException("Stale manual VisGroup revision. Read visgroup_native again.");
        int kind=edit.Action switch { "visible"=>1, "create"=>2, "rename"=>3, "parent"=>4, "delete"=>5, "assign"=>6, "remove"=>7, _=>0 };
        Check(kind!=0,"Use visible, create, rename, parent, delete, assign or remove.");
        Check(edit.ParentId>=0,"Use parentId=0 for a root group.");
        var group=kind==2 ? null : snapshot.Require(edit.GroupId);
        if (kind==2) Check(edit.GroupId==0,"Hammer assigns a new group ID.");
        if (kind is 2 or 3)
            Check(edit.Name is {Length:>0 and <=127} name && !string.IsNullOrWhiteSpace(name) &&
                name.All(c=>c is >= ' ' and <= '~' and not '"') && !name.Equals("Auto",StringComparison.OrdinalIgnoreCase),
                "Use 1..127 printable ASCII characters without quotes; Auto is reserved by the editor.");
        else Check(edit.Name==null,"name only applies to create or rename.");
        Check(kind==1 ? edit.Shown.HasValue : edit.Shown==null,"shown only applies to visible.");
        Check(kind is 2 or 4 || edit.ParentId==0,"parentId only applies to create or parent.");
        if (kind==1)
        {
            var descendants=new HashSet<int>{group!.Id};
            bool added;
            do {added=false;foreach(var row in snapshot.Groups)if(descendants.Contains(row.ParentId))added|=descendants.Add(row.Id);}while(added);
            Check(group.State!=-1&&snapshot.Groups.Any(row=>descendants.Contains(row.Id)&&row.BrushIds.Length+row.EntityIds.Length>0),
                "An empty group has no object visibility to change.");
        }
        if (edit.ParentId!=0) _=snapshot.Require(edit.ParentId);
        if (kind==4)
        {
            for (int id=edit.ParentId;id!=0;id=snapshot.Require(id).ParentId)
                Check(id!=group!.Id,"A group cannot be parented beneath itself or one of its descendants.");
        }
        if (kind is 2 or 3 or 4)
        {
            int parent=kind==3 ? group!.ParentId : edit.ParentId;
            string name=kind is 2 or 3 ? edit.Name! : group!.Name;
            Check(!snapshot.Groups.Any(g=>g.Id!=group?.Id && g.ParentId==parent && g.Name.Equals(name,StringComparison.OrdinalIgnoreCase)),
                "A sibling group already has that name.");
        }
        if (kind==5) Check(!snapshot.Groups.Any(g=>g.ParentId==group!.Id),"Delete one leaf group at a time; child groups must be explicitly reparented or deleted first.");
        int[] brush=edit.BrushIds?.ToArray() ?? [],entity=edit.EntityIds?.ToArray() ?? [];
        Check(brush.All(x=>x>0)&&entity.All(x=>x>0)&&brush.Distinct().Count()==brush.Length&&entity.Distinct().Count()==entity.Length,"Supply unique positive brush/entity IDs.");
        Check(kind is 6 or 7 ? brush.Length+entity.Length is >=1 and <=256 : brush.Length+entity.Length==0,"assign/remove require 1..256 explicit object IDs; other actions do not accept objects.");
        if (kind==7) Check(brush.All(group!.BrushIds.Contains)&&entity.All(group!.EntityIds.Contains),"Cannot remove a membership that is absent.");
        edit=edit with {BrushIds=brush,EntityIds=entity};
        using var buffer=new MemoryStream(); using var writer=new BinaryWriter(buffer,Encoding.ASCII,true);
        writer.Write(kind);writer.Write(edit.GroupId);writer.Write(edit.ParentId);writer.Write(edit.Shown is {} shown ? shown ? 1:0:-1);
        var text=Encoding.ASCII.GetBytes(edit.Name??"");writer.Write(text.Length);writer.Write(text);
        writer.Write(brush.Length+entity.Length);
        foreach (var id in brush) {writer.Write(1);writer.Write(id);}
        foreach (var id in entity) {writer.Write(2);writer.Write(id);}
        return new(snapshot,edit,Convert.ToHexString(buffer.ToArray()));
    }

    public void VerifyScene(LiveScene before,LiveScene after)
    {
        static void Check(bool condition){if(!condition)throw new InvalidDataException("Group editing changed unexpected map geometry or entity properties.");}
        Check(before.Brushes.Keys.ToHashSet().SetEquals(after.Brushes.Keys)&&before.Entities.Keys.ToHashSet().SetEquals(after.Entities.Keys));
        var groups=_before;var edit=Edit;
        var affectedGroups=new HashSet<int>();
        if(edit.Action is "visible" or "parent" or "delete")
        {
            affectedGroups.Add(edit.GroupId);
            bool added;
            do {added=false;foreach(var g in groups.Groups)if(affectedGroups.Contains(g.ParentId))added|=affectedGroups.Add(g.Id);}while(added);
        }
        var brushes=groups.Groups.Where(g=>affectedGroups.Contains(g.Id)).SelectMany(g=>g.BrushIds).Concat(edit.BrushIds??[]).ToHashSet();
        var entities=groups.Groups.Where(g=>affectedGroups.Contains(g.Id)).SelectMany(g=>g.EntityIds).Concat(edit.EntityIds??[]).ToHashSet();
        foreach(var b in before.Brushes.Values)if(b.EntityId is {} entity&&entities.Contains(entity))brushes.Add(b.Id);
        foreach(var b in before.Brushes.Values)
        {
            var actual=after.Brushes[b.Id];
            Check(actual.EntityId==b.EntityId&&actual.ClassName==b.ClassName&&b.SameGeometry(actual)&&
                b.Faces.All(f=>before.Polygons[f.Id].AsSpan().SequenceEqual(after.Polygons[f.Id]))&&
                (actual.Hidden==b.Hidden||brushes.Contains(b.Id)));
        }
        foreach(var e in before.Entities.Values)
        {
            var actual=after.Entities[e.Id];
            Check(actual.ClassName==e.ClassName&&actual.Origin==e.Origin&&actual.TargetName==e.TargetName&&actual.HasBrushes==e.HasBrushes&&
                actual.KeyValues.Count==e.KeyValues.Count&&e.KeyValues.All(k=>actual.KeyValues.TryGetValue(k.Key,out var value)&&value==k.Value)&&
                actual.Connections.SequenceEqual(e.Connections)&&(actual.Hidden==e.Hidden||entities.Contains(e.Id)));
        }
    }

    public int? Verify(NativeVisgroups after)
    {
        static void Check(bool ok) { if (!ok) throw new InvalidDataException("Native manual VisGroup result did not match its planned metadata and memberships. Inspect the editor."); }
        int? created=null;
        var initial=_before.Groups.ToDictionary(g=>g.Id);
        var current=after.Groups.ToDictionary(g=>g.Id);
        if (Edit.Action=="create")
        {
            var added=after.Groups.Where(g=>!initial.ContainsKey(g.Id)).ToArray();
            Check(added.Length==1);
            var g=added[0]; created=g.Id;
            Check(g.Name==Edit.Name&&g.ParentId==Edit.ParentId&&g.BrushIds.Length+g.EntityIds.Length==0);
        }
        Check(current.Keys.ToHashSet().SetEquals(initial.Keys.Where(id=>Edit.Action!="delete"||id!=Edit.GroupId).Concat(created.HasValue?[created.Value]:[])));
        foreach (var row in _before.Groups)
        {
            if (Edit.Action=="delete"&&row.Id==Edit.GroupId)continue;
            var g=current[row.Id]; bool selected=g.Id==Edit.GroupId;
            Check(g.Name==(selected&&Edit.Action=="rename"?Edit.Name:row.Name)&&g.ParentId==(selected&&Edit.Action=="parent"?Edit.ParentId:row.ParentId)&&g.Color==row.Color);
            var brushes=row.BrushIds.AsEnumerable();var entities=row.EntityIds.AsEnumerable();
            if (selected&&Edit.Action=="assign") {brushes=brushes.Concat(Edit.BrushIds!);entities=entities.Concat(Edit.EntityIds!);}
            if (selected&&Edit.Action=="remove") {brushes=brushes.Except(Edit.BrushIds!);entities=entities.Except(Edit.EntityIds!);}
            Check(g.BrushIds.ToHashSet().SetEquals(brushes)&&g.EntityIds.ToHashSet().SetEquals(entities));
            if (selected&&Edit.Action=="visible")Check(g.State==(Edit.Shown!.Value?1:0));
        }
        return created;
    }
}
