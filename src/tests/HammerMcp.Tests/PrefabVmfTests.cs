using System.Numerics;
using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public class PrefabVmfTests
{
    // These tests catch lost selection, geometry translation, ID collisions, and dangling runtime links.
    [Fact]
    public void ExportSelectsOnlyRequestedObjectsAndNormalizesAnchor()
    {
        var result = PrefabVmf.Export(Map(Box(10), Entity(30, "relay", "10 20 30") + Entity(40, "other")), [10, 30], new(10, 20, 30));
        var entities = VmfEntities.Parse(new StringReader(result.Text));
        Assert.Equal("relay", Assert.Single(entities).TargetName);
        Assert.Equal(Vector3.Zero, entities[0].Origin);
        var brush = Assert.Single(VmfBrushSnapshot.Parse(new StringReader(result.Text)).Brushes);
        Assert.Equal(new BrushPoint(-10, -20, -30), VmfBrushBounds.FromFaces(brush.Faces)!.Value.Min);
        Assert.Equal(1, result.Report.Solids);
        Assert.Equal(1, result.Report.Entities);
    }

    [Fact]
    public void InsertCanRepeatInSameMapWithoutIdOrTargetnameCollisions()
    {
        var source = Map(Box(10), Entity(30, "door", "0 0 0", "\"target\" \"relay\"\n") +
            Entity(40, "relay", "4 8 12", "connections { \"OnTrigger\" \"door,Open,,0,-1\" }"));
        var prefab = PrefabVmf.Export(source, [10, 30, 40], Vector3.Zero);
        var first = PrefabVmf.Insert(source, prefab.Text, new(100, 200, 300), "copy1");
        var second = PrefabVmf.Insert(first.Text, prefab.Text, new(400, 500, 600), "copy2");
        var entities = VmfEntities.Parse(new StringReader(second.Text));
        Assert.Equal(6, entities.Count);
        var door = Assert.Single(entities, e => e.TargetName == "copy1_door");
        Assert.Equal("copy1_relay", door.KeyValues["target"]);
        Assert.Equal(new Vector3(100, 200, 300), door.Origin);
        Assert.Equal("copy2_door", Assert.Single(Assert.Single(entities, e => e.TargetName == "copy2_relay").Connections).Target);
        Assert.Equal(3, VmfBrushSnapshot.Parse(new StringReader(second.Text)).Brushes.Count);
        Assert.Equal(first.Report.IdMap.Count, first.Report.IdMap.Values.Distinct().Count());
        Assert.DoesNotContain(first.Report.IdMap.Values, v => second.Report.IdMap.Values.Contains(v));
    }

    [Fact]
    public void TranslationLocksTexturesAndPreservesEscOutputsAndParentAttachments()
    {
        var source = Map(Box(10), Entity(30, "parent", "0 0 0") + Entity(40, "child", "0 0 0",
            "\"parentname\" \"parent,bone\"\nconnections { \"OnTrigger\" \"parent\u001bEnable\u001b\u001b0\u001b-1\" }"));
        var result = PrefabVmf.Insert(Map(), PrefabVmf.Export(source, [10, 30, 40], Vector3.Zero).Text, new(16, 8, 0), "p");
        var side = VmfBrushSnapshot.Parse(new StringReader(result.Text)).Brushes[0].Faces[0];
        Assert.Equal("[1 0 0 -32] 0.5", side.UAxis);
        var child = Assert.Single(VmfEntities.Parse(new StringReader(result.Text)), e => e.TargetName == "p_child");
        Assert.Equal("p_parent,bone", child.KeyValues["parentname"]);
        Assert.Equal("p_parent", Assert.Single(child.Connections).Target);
    }

    [Fact]
    public void ExportRefusesAnIncompleteBrushEntitySelection()
    {
        Assert.Throws<InvalidDataException>(() => PrefabVmf.Export(Map("", Entity(30, "owner", extra: Box(10))), [10], Vector3.Zero));
    }

    [Theory]
    [InlineData("\"target\" \"missing\"")]
    [InlineData("connections { \"OnTrigger\" \"missing,Enable,,0,-1\" }")]
    [InlineData("\"target\" \"wild*\"")]
    [InlineData("connections { \"OnTrigger\" \"!activator,Enable,,0,-1\" }")]
    [InlineData("connections { \"OnTrigger\" \"relay,SetParent,missing,0,-1\" }")]
    [InlineData("connections { \"OnTrigger\" \"relay,AddOutput,target missing,0,-1\" }")]
    public void ExportRefusesExternalOrDynamicDependencies(string extra)
    {
        Assert.Throws<InvalidDataException>(() => PrefabVmf.Export(Map("", Entity(30, "relay", extra: extra)), [30], Vector3.Zero));
    }

    [Theory]
    [InlineData("func_instance", "")]
    [InlineData("info_overlay", "")]
    [InlineData("func_rotating", "\"axis\" \"0 0 0,1 0 0\"")]
    public void ExportRefusesUnsupportedSpatialDependencies(string className, string extra)
    {
        Assert.Throws<InvalidDataException>(() => PrefabVmf.Export(Map("", Entity(30, "object", extra: extra, className: className)), [30], Vector3.Zero));
    }

    [Fact]
    public void ExportRefusesDisplacementsAndInvalidBrushPlanes()
    {
        Assert.Throws<InvalidDataException>(() => PrefabVmf.Export(Map(Box(10).Replace("\"material\" \"tools/toolsnodraw\"", "\"material\" \"tools/toolsnodraw\" dispinfo { \"power\" \"2\" }")), [10], Vector3.Zero));
        Assert.Throws<InvalidDataException>(() => PrefabVmf.Export(Map(Box(10).Replace("(0 64 64) (64 64 64) (64 0 64)", "(0 0 0) (0 0 0) (0 0 0)")), [10], Vector3.Zero));
    }

    [Fact]
    public void InsertRefusesNamespaceCollisionsAndBadOrDuplicateIds()
    {
        var fragment = PrefabVmf.Export(Map("", Entity(30, "relay")), [30], Vector3.Zero).Text;
        Assert.Throws<InvalidDataException>(() => PrefabVmf.Insert(Map("", Entity(40, "p_relay")), fragment, Vector3.Zero, "p"));
        Assert.Throws<ArgumentException>(() => PrefabVmf.Insert(Map(), fragment, new(float.NaN, 0, 0), "p"));
        Assert.Throws<ArgumentException>(() => PrefabVmf.Insert(Map(), fragment, Vector3.Zero, "*"));
        Assert.Throws<InvalidDataException>(() => PrefabVmf.Export(Map("", Entity(30, "a") + Entity(30, "b")), [30], Vector3.Zero));
        Assert.Throws<InvalidDataException>(() => PrefabVmf.Export(Map(), [999], Vector3.Zero));
    }

    [Fact]
    public void ParserPreservesEscapedQuotedStringsAndRejectsTruncation()
    {
        var text = PrefabVmf.Export(Map("", Entity(30, "a", extra: "\"message\" \"hello \\\"world\\\" C:\\maps\\file\"")), [30], Vector3.Zero).Text;
        Assert.Contains("hello \\\"world\\\" C:\\maps\\file", text);
        Assert.Throws<InvalidDataException>(() => PrefabVmf.Export("world { \"id\" \"1\"", [30], Vector3.Zero));
    }

    internal static string Entity(int id, string name, string origin = "0 0 0", string extra = "", string className = "logic_relay") =>
        $"entity\n{{\n\"id\" \"{id}\"\n\"classname\" \"{className}\"\n\"targetname\" \"{name}\"\n\"origin\" \"{origin}\"\n{extra}\n}}\n";
    internal static string Map(string solids = "", string entities = "") =>
        "versioninfo { \"mapversion\" \"7\" }\nworld\n{\n\"id\" \"1\"\n\"classname\" \"worldspawn\"\n" + solids + "}\n" + entities;
    internal static string Box(int id) => "solid { \"id\" \"" + id + "\"\n" + string.Concat(new[] {
        "(0 64 64) (64 64 64) (64 0 64)", "(0 0 0) (64 0 0) (64 64 0)",
        "(0 64 64) (0 0 64) (0 0 0)", "(64 64 0) (64 0 0) (64 0 64)",
        "(64 64 64) (0 64 64) (0 64 0)", "(64 0 0) (0 0 0) (0 0 64)"
    }.Select((p, i) => $"side {{ \"id\" \"{id * 10 + i}\" \"plane\" \"{p}\" \"material\" \"tools/toolsnodraw\" \"uaxis\" \"[1 0 0 0] 0.5\" \"vaxis\" \"[0 -1 0 0] 0.25\" }}\n")) + "}\n";
}
