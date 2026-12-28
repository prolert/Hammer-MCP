using System.Numerics;
using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public sealed class PrefabComplexInsertTests
{
    [Fact]
    public void InsertPreservesNestedGroupsVisgroupsIoAndDestination()
    {
        string destination = PrefabVmfTests.Map(PrefabVmfTests.Box(20), PrefabVmfTests.Entity(50,"original")) +
            "visgroups { visgroup { \"name\" \"Keep\" \"visgroupid\" \"9000\" \"color\" \"1 2 3\" } }";
        var result = PrefabComplexInsert.Insert(destination, Grouped(), "p", Vector3.Zero, new(128,0,0));
        Assert.All(result.Report.IdMap.Values, id => Assert.True(id > 9000));
        Assert.Equal(2, result.Report.Groups);
        Assert.Equal(2, result.Report.VisGroups);
        var entities = VmfEntities.Parse(new StringReader(result.Text));
        Assert.Contains(entities,e => e.TargetName == "original");
        Assert.Equal("p_second", Assert.Single(entities,e=>e.TargetName=="p_first").Connections.Single().Target);
        var groups = VisGroupVmf.List(result.Text);
        Assert.Contains(groups,g => g.Name=="Keep" && g.Id==9000);
        Assert.Equal(result.Report.VisGroupIdMap[80], Assert.Single(groups,g=>g.Name=="p_Child").ParentId);
        var verifier = PrefabComplexEditor.Verify(destination,result.Text,result.Prepared);
        Assert.Equal(2,verifier.CreatedEntityIds.Length);
        Assert.Single(verifier.CreatedBrushIds);
        Assert.Equal(2,verifier.CreatedGroupIds.Length);
        Assert.Equal(2,verifier.CreatedVisGroupIds.Length);
    }

    [Fact]
    public void DuplicateNamesAndMalformedDestinationMembershipRefuse()
    {
        var map = PrefabVmfTests.Map();
        Assert.Throws<InvalidDataException>(()=>PrefabComplexInsert.Insert(map + "visgroups { visgroup { \"name\" \"P_ROOT\" \"visgroupid\" \"9\" \"color\" \"1 2 3\" } }",Grouped(),"p",Vector3.Zero,Vector3.Zero));
        Assert.Throws<InvalidDataException>(()=>PrefabComplexInsert.Insert(map.Replace("\"classname\" \"worldspawn\"", "\"classname\" \"worldspawn\" group { \"id\" \"70\" editor { \"groupid\" \"71\" } }"),Grouped(),"p",Vector3.Zero,Vector3.Zero));
    }

    [Theory]
    [InlineData("old-object")]
    [InlineData("new-group")]
    [InlineData("output")]
    [InlineData("extra")]
    [InlineData("membership")]
    public void VerificationRefusesDroppedGroupsAndAnyUnrelatedChanges(string damage)
    {
        string destination = PrefabVmfTests.Map("",PrefabVmfTests.Entity(50,"original"));
        var result = PrefabComplexInsert.Insert(destination,Grouped(),"p",Vector3.Zero,Vector3.Zero);
        var text=result.Text;
        text=damage switch {
            "old-object" => text.Replace("\"targetname\" \"original\"","\"targetname\" \"changed\""),
            "new-group" => text.Replace($"\"groupid\" \"{result.Report.IdMap[71]}\"",$"\"groupid\" \"{result.Report.IdMap[70]}\""),
            "output" => text.Replace("p_second,Trigger,,0.125,-1","p_first,Trigger,,0.125,-1"),
            "extra" => text + PrefabVmfTests.Entity(99999,"stray"),
            _ => ReplaceFirst(text,$"\"visgroupid\" \"{result.Report.VisGroupIdMap[81]}\"", "\"visgroupid\" \"88888\"")
        };
        Assert.Throws<InvalidDataException>(()=>PrefabComplexEditor.Verify(destination,text,result.Prepared));
    }

    private static string ReplaceFirst(string text,string find,string replace)
    {
        int i=text.IndexOf(find,StringComparison.Ordinal);
        Assert.True(i>=0);
        return text[..i]+replace+text[(i+find.Length)..];
    }

    [Fact]
    public void EditorSourceReadbackAllowsDefaultsButRejectsLostRequestedAttributes()
    {
        var plan=PrefabComplexPlan.Create(Grouped(),"p",Vector3.Zero,Vector3.Zero);
        string readback=plan.Vmf.Replace("\"classname\" \"logic_relay\"", "\"classname\" \"logic_relay\" \"spawnflags\" \"0\"");
        var verified=PrefabComplexEditor.AdoptSource(plan,readback);
        Assert.Contains("spawnflags", verified.Vmf);
        Assert.Throws<InvalidDataException>(()=>PrefabComplexEditor.AdoptSource(plan,readback.Replace("4 5 6","7 8 9")));
    }

    [Fact]
    public void VerificationRefusesHidingAnExistingObjectEvenWhenItsPayloadIsIdentical()
    {
        string entity=PrefabVmfTests.Entity(50,"keep");
        string before=PrefabVmfTests.Map("",entity);
        var result=PrefabComplexInsert.Insert(before,Grouped(),"p",Vector3.Zero,Vector3.Zero);
        string normalized=result.Text.Replace("\r\n","\n",StringComparison.Ordinal);
        int start=normalized.IndexOf("entity\n",StringComparison.Ordinal);
        int end=normalized.IndexOf("\n}\n",start,StringComparison.Ordinal)+3;
        string changed=normalized[..start]+"hidden\n{\n"+normalized[start..end]+"\n}\n"+normalized[end..];
        Assert.Throws<InvalidDataException>(()=>PrefabComplexEditor.Verify(before,changed,result.Prepared));
    }

    [Fact]
    public void ReadbackResolvesRealIdsAndNormalizesOutputEncodingAndNumericFormatting()
    {
        string before=PrefabVmfTests.Map();
        var result=PrefabComplexInsert.Insert(before,Grouped(),"p",Vector3.Zero,new(128,0,0));
        string actual=result.Text;
        foreach(var id in result.Report.IdMap.Values.OrderDescending())
        {
            actual=actual.Replace($"\"id\" \"{id}\"",$"\"id\" \"{id+10000}\"",StringComparison.Ordinal)
                .Replace($"\"groupid\" \"{id}\"",$"\"groupid\" \"{id+10000}\"",StringComparison.Ordinal);
        }
        foreach(var id in result.Report.VisGroupIdMap.Values.OrderDescending())
            actual=actual.Replace($"\"visgroupid\" \"{id}\"",$"\"visgroupid\" \"{id+20000}\"",StringComparison.Ordinal);
        actual=actual.Replace("p_second,Trigger,,0.125,-1","p_second\u001bTrigger\u001b\u001b0.125\u001b-1",StringComparison.Ordinal)
            .Replace("(128 64 64)","(128.00000 64.0 64.000)",StringComparison.Ordinal);
        var resultIds=PrefabComplexEditor.Verify(before,actual,result.Prepared);
        Assert.All(resultIds.PreviewToActualIds,kv=>Assert.Equal(kv.Key+10000,kv.Value));
        Assert.All(resultIds.PreviewToActualVisGroupIds,kv=>Assert.Equal(kv.Key+20000,kv.Value));
        Assert.DoesNotContain(resultIds.CreatedGroupIds,id=>result.Report.IdMap.Values.Contains(id));
    }

    [Fact]
    public void ReadbackReportsOnlyVerifiedRootColorInheritanceAndWholeTexturePeriods()
    {
        var plan=PrefabComplexPlan.Create(Grouped(),"p",Vector3.Zero,new(128,0,0));
        var normalized=ReplaceFirst(plan.Vmf,"4 5 6","1 2 3")
            .Replace("[1 0 0 -256] 0.5","[1 0 0 0] 0.5",StringComparison.Ordinal);
        var adopted=PrefabComplexEditor.AdoptSource(plan,normalized,_=>new(128,128));
        Assert.Contains(adopted.EditorNormalizations,n=>n.Kind=="groupColor" && n.Before=="4 5 6" && n.After=="1 2 3");
        Assert.Contains(adopted.EditorNormalizations,n=>n.Kind=="textureShift" && n.Before.Contains("-256",StringComparison.Ordinal));
        Assert.Equal(normalized,adopted.Vmf);
        Assert.Throws<InvalidDataException>(()=>PrefabComplexEditor.AdoptSource(plan,normalized));
        Assert.Throws<InvalidDataException>(()=>PrefabComplexEditor.AdoptSource(plan,normalized.Replace("[1 0 0 0] 0.5","[1 0 0 64] 0.5",StringComparison.Ordinal),_=>new(128,128)));
        Assert.Throws<InvalidDataException>(()=>PrefabComplexEditor.AdoptSource(plan,normalized.Replace("1 2 3","2 3 4",StringComparison.Ordinal),_=>new(128,128)));
    }

    [Fact]
    public void VerificationAcceptsOnlyWorldMapversionChangesAmongWorldProperties()
    {
        string before=PrefabVmfTests.Map(PrefabVmfTests.Box(20)).Replace("\"classname\" \"worldspawn\"",
            "\"classname\" \"worldspawn\" \"mapversion\" \"3\" \"skyname\" \"keep\"",StringComparison.Ordinal);
        var result=PrefabComplexInsert.Insert(before,Grouped(),"p",Vector3.Zero,new(128,0,0));
        string after=result.Text.Replace("\"mapversion\" \"3\"","\"mapversion\" \"5\"",StringComparison.Ordinal);
        var checkedResult=PrefabComplexEditor.Verify(before,after,result.Prepared);
        Assert.Equal(2,checkedResult.CreatedGroupIds.Length);
        Assert.Throws<InvalidDataException>(()=>PrefabComplexEditor.Verify(before,
            after.Replace("\"skyname\" \"keep\"","\"skyname\" \"changed\"",StringComparison.Ordinal),result.Prepared));
    }

    [Fact]
    public void EquivalentPlaneSamplesKeepOrientationAndDoNotPermitGeometryChanges()
    {
        string before=PrefabVmfTests.Map();
        var result=PrefabComplexInsert.Insert(before,Grouped(),"p",Vector3.Zero,new(128,0,0));
        const string old="(128 64 64) (192 64 64) (192 0 64)";
        string changed=result.Text.Replace(old,"(128 0 64) (128 64 64) (192 64 64)",StringComparison.Ordinal);
        Assert.NotEqual(result.Text,changed);
        Assert.Single(PrefabComplexEditor.Verify(before,changed,result.Prepared).CreatedBrushIds);
        Assert.Throws<InvalidDataException>(()=>PrefabComplexEditor.Verify(before,
            result.Text.Replace(old,"(128 0 64) (192 64 64) (128 64 64)",StringComparison.Ordinal),result.Prepared));
        Assert.Throws<InvalidDataException>(()=>PrefabComplexEditor.Verify(before,
            result.Text.Replace(old,"(128 0 65) (128 64 65) (192 64 65)",StringComparison.Ordinal),result.Prepared));
    }

    [Fact]
    public void RepeatedInsertRequiresFreshNamespaceAndPreservesPreviousGroupsAndOutputs()
    {
        string before=PrefabVmfTests.Map();
        var first=PrefabComplexInsert.Insert(before,Grouped(),"first",Vector3.Zero,new(128,0,0));
        Assert.Throws<InvalidDataException>(()=>PrefabComplexInsert.Insert(first.Text,Grouped(),"first",Vector3.Zero,new(128,0,0)));
        var second=PrefabComplexInsert.Insert(first.Text,Grouped(),"second",Vector3.Zero,new(128,0,0));
        var added=PrefabComplexEditor.Verify(first.Text,second.Text,second.Prepared);
        Assert.All(second.Report.IdMap.Values,id=>Assert.DoesNotContain(id,first.Report.IdMap.Values));
        Assert.Equal(2,added.CreatedGroupIds.Length);
        Assert.Equal(4,VmfEntities.Parse(new StringReader(second.Text)).Count);
        Assert.Equal(4,VisGroupVmf.List(second.Text).Count);
    }

    internal static string Grouped()
    {
        string brush=PrefabVmfTests.Box(10).Replace("solid {", "solid { editor { \"groupid\" \"71\" \"visgroupid\" \"81\" }");
        string first=PrefabVmfTests.Entity(30,"first","96 16 16","connections { \"OnTrigger\" \"second,Trigger,,0.125,-1\" } editor { \"groupid\" \"70\" \"visgroupid\" \"80\" }");
        string second=PrefabVmfTests.Entity(40,"second","128 16 16","editor { \"groupid\" \"71\" }");
        return PrefabVmfTests.Map("group { \"id\" \"70\" editor { \"color\" \"1 2 3\" } } group { \"id\" \"71\" editor { \"groupid\" \"70\" \"color\" \"4 5 6\" } }" + brush, first+second) +
            "visgroups { visgroup { \"name\" \"Root\" \"visgroupid\" \"80\" \"color\" \"1 2 3\" visgroup { \"name\" \"Child\" \"visgroupid\" \"81\" \"color\" \"4 5 6\" } } }";
    }
}
