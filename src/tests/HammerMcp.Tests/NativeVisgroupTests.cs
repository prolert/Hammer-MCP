using System.Text;
using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public sealed class NativeVisgroupTests
{
    private static readonly NativeVisgroup[] Rows =
    [
        new(500, 0, "Root", 2, 0x332211, [], []),
        new(501, 500, "Ground", 1, 0x112233, [110], [200]),
        new(502, 0, "Ground", -1, 0x112233, [], [])
    ];

    internal static string Wire(params NativeVisgroup[] rows)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, true);
        writer.Write(rows.Length);
        foreach (var r in rows)
        {
            writer.Write(r.Id); writer.Write(r.ParentId); writer.Write(r.State); writer.Write(r.Color);
            var name = Encoding.UTF8.GetBytes(r.Name); writer.Write(name.Length); writer.Write(name);
            writer.Write(r.BrushIds.Length); foreach (var id in r.BrushIds) writer.Write(id);
            writer.Write(r.EntityIds.Length); foreach (var id in r.EntityIds) writer.Write(id);
        }
        return Convert.ToHexString(buffer.ToArray());
    }

    private static NativeVisgroups Snapshot(params NativeVisgroup[] rows) => NativeVisgroups.Parse(Wire(rows), "scene-1");

    [Fact]
    public void NestedAndDuplicateNamesAreAddressedByStableIdWithoutViewportState()
    {
        var s = Snapshot(Rows);
        Assert.Equal(501, s.Require(501).Id);
        Assert.Equal(500, s.Require(501).ParentId);
        var plan = NativeVisgroupPlan.Create(s, s.Revision, new("visible", GroupId:501, Shown:false));
        Assert.Equal(1, BitConverter.ToInt32(Convert.FromHexString(plan.Packet)));
        Assert.Throws<InvalidOperationException>(() => NativeVisgroupPlan.Create(s, "old", new("visible", GroupId:501, Shown:false)));
        Assert.Throws<ArgumentException>(() => NativeVisgroupPlan.Create(s, s.Revision, new("visible", GroupId:502, Shown:false)));
        plan.Verify(Snapshot(Rows.Select(r => r.Id==501 ? r with { State=0 } : r).ToArray()));
        Assert.Throws<InvalidDataException>(() => plan.Verify(Snapshot(Rows)));
    }

    [Fact]
    public void HierarchyCyclesAndMissingParentsCannotReachTheEditor()
    {
        var s = Snapshot(Rows);
        Assert.Throws<ArgumentException>(()=>NativeVisgroupPlan.Create(s,s.Revision,new("parent",GroupId:500,ParentId:501)));
        Assert.Throws<ArgumentException>(()=>NativeVisgroupPlan.Create(s,s.Revision,new("parent",GroupId:501,ParentId:501)));
        Assert.Throws<KeyNotFoundException>(()=>NativeVisgroupPlan.Create(s,s.Revision,new("parent",GroupId:501,ParentId:999)));
        Assert.Throws<InvalidDataException>(()=>Snapshot(Rows.Select(r=>r.Id==500?r with {ParentId=501}:r).ToArray()));
        Assert.Throws<InvalidDataException>(()=>Snapshot(Rows.Select(r=>r.Id==501?r with {ParentId=999}:r).ToArray()));
    }

    [Fact]
    public void AdditiveMembershipAndRemovalVerifyAllOtherMembershipsAndMetadata()
    {
        var s = Snapshot(Rows);
        var plan = NativeVisgroupPlan.Create(s,s.Revision,new("assign",GroupId:501,BrushIds:[111],EntityIds:[201]));
        var expected=Rows.Select(r=>r.Id==501?r with {BrushIds=[110,111],EntityIds=[200,201]}:r).ToArray();
        plan.Verify(Snapshot(expected));
        Assert.Throws<InvalidDataException>(()=>plan.Verify(Snapshot(expected.Select(r=>r.Id==500?r with {Name="changed"}:r).ToArray())));
        Assert.Throws<InvalidDataException>(()=>plan.Verify(Snapshot(expected.Select(r=>r.Id==501?r with {BrushIds=[111]}:r).ToArray())));
        Assert.Throws<ArgumentException>(()=>NativeVisgroupPlan.Create(s,s.Revision,new("assign",GroupId:501,BrushIds:[111,111])));
        var remove=NativeVisgroupPlan.Create(s,s.Revision,new("remove",GroupId:501,BrushIds:[110]));
        remove.Verify(Snapshot(Rows.Select(r=>r.Id==501?r with {BrushIds=[]}:r).ToArray()));
        Assert.Throws<ArgumentException>(()=>NativeVisgroupPlan.Create(s,s.Revision,new("remove",GroupId:501,BrushIds:[111])));
    }

    [Fact]
    public void RenameReparentCreateAndDeleteAreExplicitAndChecked()
    {
        var s=Snapshot(Rows);
        var rename=NativeVisgroupPlan.Create(s,s.Revision,new("rename",GroupId:501,Name:"New"));
        rename.Verify(Snapshot(Rows.Select(r=>r.Id==501?r with{Name="New"}:r).ToArray()));
        Assert.Throws<ArgumentException>(()=>NativeVisgroupPlan.Create(s,s.Revision,new("delete",GroupId:500)));
        var delete=NativeVisgroupPlan.Create(s,s.Revision,new("delete",GroupId:501));
        delete.Verify(Snapshot(Rows.Where(r=>r.Id!=501).ToArray()));
        var create=NativeVisgroupPlan.Create(s,s.Revision,new("create",Name:"New",ParentId:500));
        Assert.Equal(600,create.Verify(Snapshot(Rows.Concat([new NativeVisgroup(600,500,"New",-1,0x112233,[],[])]).ToArray())));
        Assert.Throws<ArgumentException>(()=>NativeVisgroupPlan.Create(s,s.Revision,new("create",Name:"GROUND",ParentId:500)));
        Assert.Throws<ArgumentException>(()=>NativeVisgroupPlan.Create(s,s.Revision,new("parent",GroupId:501,ParentId:0)));
        var renamed=Snapshot(Rows.Select(r=>r.Id==501?r with{Name="New"}:r).ToArray());
        var parent=NativeVisgroupPlan.Create(renamed,renamed.Revision,new("parent",GroupId:501));
        parent.Verify(Snapshot(Rows.Select(r=>r.Id==501?r with{Name="New",ParentId=0}:r).ToArray()));
    }

    [Theory]
    [InlineData("bad\nname")]
    [InlineData("bad\"name")]
    [InlineData("имя")]
    [InlineData(" ")]
    [InlineData("Auto")]
    public void BoundedAsciiWriteNamesAreValidatedBeforeDispatch(string name)
    {
        var s=Snapshot(Rows);
        Assert.Throws<ArgumentException>(()=>NativeVisgroupPlan.Create(s,s.Revision,new("create",Name:name)));
    }

    [Fact]
    public void MalformedFramesAreRejectedAndRevisionIncludesSceneAndMembership()
    {
        var hex=Wire(Rows);
        Assert.NotEqual(NativeVisgroups.Parse(hex,"scene-1").Revision,NativeVisgroups.Parse(hex,"scene-2").Revision);
        Assert.Throws<InvalidDataException>(()=>NativeVisgroups.Parse(hex+"00","scene-1"));
        Assert.Throws<InvalidDataException>(()=>Snapshot(Rows.Concat([Rows[0]]).ToArray()));
        Assert.Throws<InvalidDataException>(()=>Snapshot(Rows.Select(r=>r.Id==501?r with {BrushIds=[110,110]}:r).ToArray()));
        Assert.Throws<InvalidDataException>(()=>Snapshot(Rows.Select(r=>r.Id==501?r with {State=3}:r).ToArray()));
    }

    private static LiveScene Scene(bool hideMember=false,bool hideOther=false,float height=0,string target="target",bool owned=false)
    {
        using var buffer=new MemoryStream();using var w=new BinaryWriter(buffer,Encoding.UTF8,true);
        void Text(string value){var bytes=Encoding.UTF8.GetBytes(value);w.Write(bytes.Length);w.Write(bytes);}
        void Point(float x,float y,float z){w.Write(x);w.Write(y);w.Write(z);}
        foreach(int id in new[]{110,111})
        {
            w.Write(1);w.Write(id);w.Write((id==110?hideMember:hideOther)?1:0);w.Write(id==111&&owned?200:0);w.Write(1);
            w.Write(id+1000);w.Write(0);Text("dev/test");
            Point(0,0,height);Point(0,16,height);Point(16,16,height);
            foreach(float f in new float[]{1,0,0,0,.25f,0,-1,0,0,.25f})w.Write(f);
            w.Write(3);Point(0,0,height);Point(0,16,height);Point(16,16,height);
        }
        w.Write(2);w.Write(200);w.Write(hideMember?1:0);w.Write(owned?1:0);Point(0,0,0);Text("logic_relay");w.Write(1);Text("targetname");Text(target);
        return LiveScene.Decode(null,"scene-1",false,2,1,3,"",Convert.ToHexString(buffer.ToArray()));
    }

    [Fact]
    public void VisibilityCannotChangeGeometryKeysOrUnrelatedObjects()
    {
        var s=Snapshot(Rows);var plan=NativeVisgroupPlan.Create(s,s.Revision,new("visible",GroupId:501,Shown:false));
        plan.VerifyScene(Scene(),Scene(hideMember:true));
        Assert.Throws<InvalidDataException>(()=>plan.VerifyScene(Scene(),Scene(hideOther:true)));
        Assert.Throws<InvalidDataException>(()=>plan.VerifyScene(Scene(),Scene(height:8)));
        Assert.Throws<InvalidDataException>(()=>plan.VerifyScene(Scene(),Scene(target:"changed")));
    }

    [Fact]
    public void EntityVisibilityCanAlsoAffectItsOwnedBrushes()
    {
        var s=Snapshot(Rows);var plan=NativeVisgroupPlan.Create(s,s.Revision,new("visible",GroupId:501,Shown:false));
        plan.VerifyScene(Scene(owned:true),Scene(hideMember:true,hideOther:true,owned:true));
        var rename=NativeVisgroupPlan.Create(s,s.Revision,new("rename",GroupId:501,Name:"New"));
        Assert.Throws<InvalidDataException>(()=>rename.VerifyScene(Scene(),Scene(hideMember:true)));
    }

    [Fact]
    public void EmptyLegacyCheckboxStateDoesNotDispatchAnUnverifiableVisibilityEdit()
    {
        var s=Snapshot(new NativeVisgroup(500,0,"Empty",0,0x112233,[],[]));
        Assert.Throws<ArgumentException>(()=>NativeVisgroupPlan.Create(s,s.Revision,new("visible",GroupId:500,Shown:true)));
    }
}
