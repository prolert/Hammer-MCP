using System.Numerics;
using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public class PrefabSafetyTests
{
    [Fact]
    public void LiteralClassAndFlagValuesAreNotMistakenForEntityReferences()
    {
        var source = PrefabVmfTests.Map("", PrefabVmfTests.Entity(10, "logic_relay", extra: "\"target\" \"1\"") +
            PrefabVmfTests.Entity(20, "1", extra: "\"spawnflags\" \"1\""));
        var prefab = PrefabVmf.Export(source, [10, 20], Vector3.Zero);
        var inserted = PrefabVmf.Insert(PrefabVmfTests.Map(), prefab.Text, Vector3.Zero, "p");
        var entities = VmfEntities.Parse(new StringReader(inserted.Text));
        Assert.Equal("p_1", Assert.Single(entities, e => e.TargetName == "p_logic_relay").KeyValues["target"]);
        Assert.Equal("1", Assert.Single(entities, e => e.TargetName == "p_1").KeyValues["spawnflags"]);
    }
    [Fact]
    public void ExportUsesTheSourceWorldIdWhenOneIsAlreadyASelectedObjectId()
    {
        var map = PrefabVmfTests.Map("", PrefabVmfTests.Entity(1, "a")).Replace("\"id\" \"1\"\n\"classname\" \"worldspawn\"", "\"id\" \"2\"\n\"classname\" \"worldspawn\"");
        var exported = PrefabVmf.Export(map, [1], Vector3.Zero);
        var inserted = PrefabVmf.Insert(PrefabVmfTests.Map(), exported.Text, Vector3.Zero, "p");
        Assert.Equal("p_a", Assert.Single(VmfEntities.Parse(new StringReader(inserted.Text))).TargetName);
    }
    [Fact]
    public void UnrelatedDynamicNamesInSourceAndDestinationDoNotPreventAClosedPrefab()
    {
        var source = PrefabVmfTests.Map("", PrefabVmfTests.Entity(10, "door") + PrefabVmfTests.Entity(20, "wild*"));
        var prefab = PrefabVmf.Export(source, [10], Vector3.Zero);
        var inserted = PrefabVmf.Insert(source, prefab.Text, Vector3.Zero, "p");
        Assert.Contains("p_door", inserted.Text);
        Assert.Contains("wild*", inserted.Text);
    }

    [Fact]
    public void ReferenceToSharedTargetnameRequiresEveryNamedEntityInTheSelection()
    {
        var map = PrefabVmfTests.Map("", PrefabVmfTests.Entity(10, "shared") + PrefabVmfTests.Entity(20, "shared") +
            PrefabVmfTests.Entity(30, "relay", extra: "\"target\" \"shared\""));
        Assert.Throws<InvalidDataException>(() => PrefabVmf.Export(map, [10, 30], Vector3.Zero));
        var prefab = PrefabVmf.Export(map, [10, 20, 30], Vector3.Zero);
        var inserted = PrefabVmf.Insert(PrefabVmfTests.Map(), prefab.Text, Vector3.Zero, "p");
        Assert.Equal(2, VmfEntities.Parse(new StringReader(inserted.Text)).Count(e => e.TargetName == "p_shared"));
    }

    [Fact]
    public void InsertRefusesObjectsInUnrecognizedContainersAndDoesNotSilentlyDropWorldSettings()
    {
        var prefab = PrefabVmfTests.Map("", PrefabVmfTests.Entity(10, "door"));
        Assert.Throws<InvalidDataException>(() => PrefabVmf.Insert(PrefabVmfTests.Map(), prefab.Replace("\"classname\" \"worldspawn\"", "\"classname\" \"worldspawn\" \"skyname\" \"sky_day\""), Vector3.Zero, "p"));
        Assert.Throws<InvalidDataException>(() => PrefabVmf.Insert(PrefabVmfTests.Map(), prefab + "hidden { custom { " + PrefabVmfTests.Entity(20, "lost") + " } }", Vector3.Zero, "p"));
    }

    [Fact]
    public void NamespaceRewritesEntityParametersAndPreservesSelfTargets()
    {
        var prefab = PrefabVmf.Export(PrefabVmfTests.Map("", PrefabVmfTests.Entity(10, "parent") + PrefabVmfTests.Entity(20, "child", extra:
            "connections { \"OnTrigger\" \"!self,SetParent,parent,0,-1\" }")), [10, 20], Vector3.Zero);
        var inserted = PrefabVmf.Insert(PrefabVmfTests.Map(), prefab.Text, Vector3.Zero, "p");
        var connection = Assert.Single(Assert.Single(VmfEntities.Parse(new StringReader(inserted.Text)), e => e.TargetName == "p_child").Connections);
        Assert.Equal("!self", connection.Target);
        Assert.Equal("p_parent", connection.Parameter);
    }

    [Fact]
    public void VisgroupsPreserveHiddenMembershipsAndRejectDuplicateHierarchyIds()
    {
        var map = PrefabVmfTests.Map("", "hidden { " + PrefabVmfTests.Entity(10, "a") + " }");
        var created = VisGroupVmf.Create(map, "One", 1).Text;
        var assigned = VisGroupVmf.Assign(created, 1, [10], true).Text;
        Assert.Equal([10], Assert.Single(VisGroupVmf.List(assigned)).ObjectIds);
        Assert.Throws<InvalidDataException>(() => VisGroupVmf.List(assigned + "visgroups { visgroup { \"name\" \"Duplicate\" \"visgroupid\" \"1\" } }"));
    }
}
