using System.Numerics;
using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public sealed class PrefabComplexPlanTests
{
    [Fact]
    public void MixedPrefabPreservesGroupsVisgroupsAndNamespacedIoWhileTranslating()
    {
        var source = Grouped();
        var plan = PrefabComplexPlan.Create(source, "copy", new(10,20,30), new(110,220,330), observedMaxId:1000);
        var entities = VmfEntities.Parse(new StringReader(plan.Vmf));
        var door = Assert.Single(entities, e => e.TargetName == "copy_door");
        var relay = Assert.Single(entities, e => e.TargetName == "copy_relay");
        Assert.Equal(new Vector3(101,202,303), door.Origin);
        Assert.Equal("copy_door", Assert.Single(relay.Connections).Target);
        Assert.Equal("copy_door,bone", relay.KeyValues["parentname"]);
        Assert.Equal("untouched", relay.KeyValues["message"]);
        var brush = Assert.Single(VmfBrushSnapshot.Parse(new StringReader(plan.Vmf)).Brushes);
        Assert.Equal(new BrushPoint(100,200,300), VmfBrushBounds.FromFaces(brush.Faces)!.Value.Min);
        Assert.Equal("[1 0 0 -200] 0.5", brush.Faces[0].UAxis);
        Assert.All(plan.Report.IdMap.Values, id => Assert.True(id > 1000));
        Assert.Equal(plan.Report.IdMap.Count, plan.Report.IdMap.Values.Distinct().Count());
        var child = Assert.Single(plan.Report.GroupDefinitions, g => g.SourceId == 501);
        Assert.Equal(plan.Report.IdMap[500], child.ParentId);
        Assert.Contains(plan.Report.IdMap[10], child.ObjectIds);
        var groups = VisGroupVmf.List(plan.Vmf);
        var childVis = Assert.Single(groups, g => g.Id == plan.Report.VisGroupIdMap[8]);
        Assert.Equal("copy_Child", childVis.Name);
        Assert.Equal(plan.Report.VisGroupIdMap[7], childVis.ParentId);
        Assert.Contains(plan.Report.IdMap[10], childVis.ObjectIds);
        Assert.False(plan.Report.LiveCommitAvailable);
        Assert.True(plan.Report.PreviewIdsOnly);
        Assert.Equal(1, plan.Report.Brushes);
        Assert.Equal(2, plan.Report.Entities);
        Assert.Equal(2, plan.Report.Groups);
        Assert.Equal(2, plan.Report.VisGroups);
        Assert.Equal(1, plan.Report.Outputs);
        Assert.Contains("\"groupid\" \"501\"", source);
        Assert.DoesNotContain("\"groupid\" \"501\"", plan.Vmf);
    }

    [Fact]
    public void PreviewContentHashBindsNamesPlacementAndCompleteCanonicalVmf()
    {
        var first = PrefabComplexPlan.Create(Grouped(), "p", Vector3.Zero, Vector3.Zero);
        var second = PrefabComplexPlan.Create(Grouped(), "p", Vector3.Zero, Vector3.Zero);
        var moved = PrefabComplexPlan.Create(Grouped(), "p", Vector3.Zero, new(1,0,0));
        Assert.Equal(first.PreviewHash, second.PreviewHash);
        Assert.NotEqual(first.PreviewHash, moved.PreviewHash);
        Assert.Equal(64, first.PreviewHash.Length);
        Assert.Contains("\"targetname\" \"p_relay\"", first.Vmf);
        Assert.Contains(first.Report.Validation, check => check.Contains("I/O", StringComparison.Ordinal));
    }

    [Fact]
    public void DestinationNamesAreCheckedWithoutCopyingDestinationObjectsIntoTheFragment()
    {
        Assert.Throws<InvalidDataException>(() => PrefabComplexPlan.Create(Grouped(), "p", Vector3.Zero, Vector3.Zero, ["P_DOOR"]));
        var plan = PrefabComplexPlan.Create(Grouped(), "p", Vector3.Zero, Vector3.Zero, ["other"]);
        Assert.Equal(2, VmfEntities.Parse(new StringReader(plan.Vmf)).Count);
        Assert.DoesNotContain("\"targetname\" \"other\"", plan.Vmf);
    }

    [Theory]
    [InlineData("dangling-group")]
    [InlineData("cycle")]
    [InlineData("dangling-visgroup")]
    [InlineData("duplicate-group")]
    [InlineData("unknown-group-content")]
    [InlineData("world-membership")]
    public void InvalidGroupGraphsAreRejectedBeforeMetadataCanBeDropped(string kind)
    {
        var source = Grouped();
        source = kind switch {
            "dangling-group" => source.Replace("\"groupid\" \"501\"", "\"groupid\" \"999\""),
            "cycle" => source.Replace("\"id\" \"500\" editor {", "\"id\" \"500\" editor { \"groupid\" \"501\""),
            "dangling-visgroup" => source.Replace("\"visgroupid\" \"8\" \"visgroupshown\"", "\"visgroupid\" \"999\" \"visgroupshown\""),
            "duplicate-group" => source.Replace("\"id\" \"501\"", "\"id\" \"500\""),
            "world-membership" => source.Replace("\"classname\" \"worldspawn\"", "\"classname\" \"worldspawn\" editor { \"groupid\" \"500\" }"),
            _ => source.Replace("\"id\" \"500\" editor {", "\"id\" \"500\" unknown { \"value\" \"bad\" } editor {")
        };
        Assert.Throws<InvalidDataException>(() => PrefabComplexPlan.Create(source, "p", Vector3.Zero, Vector3.Zero));
    }

    [Theory]
    [InlineData("external-output")]
    [InlineData("dynamic-output")]
    [InlineData("displacement")]
    [InlineData("brush-entity")]
    [InlineData("side-id-reference")]
    public void UnsupportedGeometryOrDependenciesRemainExplicitRefusals(string kind)
    {
        var source = Grouped();
        source = kind switch {
            "external-output" => source.Replace("door,Enable,,0,-1", "missing,Enable,,0,-1"),
            "dynamic-output" => source.Replace("door,Enable,,0,-1", "door,RunScriptCode,command,0,-1"),
            "displacement" => source.Replace("\"material\" \"tools/toolsnodraw\"", "\"material\" \"tools/toolsnodraw\" dispinfo { \"power\" \"2\" }"),
            "side-id-reference" => source + PrefabVmfTests.Entity(50,"linked", extra:"\"side\" \"100\""),
            _ => source + PrefabVmfTests.Entity(50, "owned", extra: PrefabVmfTests.Box(60), className:"func_detail")
        };
        Assert.Throws<InvalidDataException>(() => PrefabComplexPlan.Create(source, "p", Vector3.Zero, Vector3.Zero));
    }

    [Fact]
    public void EmptyInvalidCoordinatesAndExhaustedIdBudgetAreRejected()
    {
        Assert.Throws<InvalidDataException>(() => PrefabComplexPlan.Create(PrefabVmfTests.Map(), "p", Vector3.Zero, Vector3.Zero));
        Assert.Throws<ArgumentException>(() => PrefabComplexPlan.Create(Grouped(), "p", new(float.NaN,0,0), Vector3.Zero));
        Assert.Throws<InvalidDataException>(() => PrefabComplexPlan.Create(Grouped(), "p", Vector3.Zero, Vector3.Zero, observedMaxId:int.MaxValue));
    }

    [Fact]
    public void GroupedCommitCannotFallBackToUnsafeClipboardPaste()
    {
        var plan = PrefabComplexPlan.Create(Grouped(),"p",Vector3.Zero,Vector3.Zero);
        var refusal = Assert.Throws<InvalidDataException>(() => PrefabComplexNative.Prepare(plan));
        Assert.Contains("clipboard", refusal.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void StructuredPreviewExposesHiddenPointEntityState()
    {
        var source = Grouped() + "hidden { " + PrefabVmfTests.Entity(50,"hidden") + " }";
        var plan = PrefabComplexPlan.Create(source,"p",Vector3.Zero,Vector3.Zero);
        Assert.True(Assert.Single(plan.Report.EntityDefinitions, e => e.TargetName == "p_hidden").Hidden);
        Assert.True(Assert.Single(VmfEntities.Parse(new StringReader(plan.Vmf)), e => e.TargetName == "p_hidden").Hidden);
    }

    private static string Grouped()
    {
        var brush = PrefabVmfTests.Box(10).Replace("solid {", "solid { editor { \"groupid\" \"501\" \"visgroupid\" \"8\" \"visgroupshown\" \"1\" }");
        const string definitions = "group { \"id\" \"500\" editor { \"color\" \"1 2 3\" } } group { \"id\" \"501\" editor { \"groupid\" \"500\" \"color\" \"4 5 6\" } }";
        var door = PrefabVmfTests.Entity(30,"door","1 2 3", "editor { \"groupid\" \"500\" \"visgroupid\" \"8\" \"visgroupshown\" \"1\" }");
        var relay = PrefabVmfTests.Entity(40,"relay","4 5 6", "\"parentname\" \"door,bone\" \"message\" \"untouched\" connections { \"OnTrigger\" \"door,Enable,,0,-1\" } editor { \"groupid\" \"501\" \"visgroupid\" \"7\" }");
        return PrefabVmfTests.Map(definitions + brush, door + relay) +
            "visgroups { visgroup { \"name\" \"Parent\" \"visgroupid\" \"7\" \"color\" \"1 2 3\" visgroup { \"name\" \"Child\" \"visgroupid\" \"8\" \"color\" \"4 5 6\" } } }";
    }
}
