using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public class VisGroupVmfTests
{
    // Catch lost nested groups, overwritten memberships, and accidentally deleted geometry.
    [Fact]
    public void ExistingNumericIdsWithLeadingZeroesRemainAddressableAndAreRemoved()
    {
        var text = VisGroupVmf.Create(PrefabVmfTests.Map(PrefabVmfTests.Box(10)), "One", 1).Text;
        text = VisGroupVmf.Assign(text, 1, [10], true).Text.Replace("\"visgroupid\" \"1\"", "\"visgroupid\" \"01\"");
        text = VisGroupVmf.Rename(text, 1, "Renamed").Text;
        Assert.Equal([10], Assert.Single(VisGroupVmf.List(text)).ObjectIds);
        var deleted = VisGroupVmf.Delete(text, 1).Text;
        Assert.Empty(VisGroupVmf.List(deleted));
        Assert.DoesNotContain("\"visgroupid\"", deleted);
    }
    [Fact]
    public void CreateNestedGroupsRenameAndListTheirMemberships()
    {
        var text = VisGroupVmf.Create(PrefabVmfTests.Map(PrefabVmfTests.Box(10)), "Parent", 1).Text;
        text = VisGroupVmf.Create(text, "Child", 2, 1, "12 34 56").Text;
        text = VisGroupVmf.Rename(text, 2, "Renamed").Text;
        text = VisGroupVmf.Assign(text, 2, [10], true).Text;
        var list = VisGroupVmf.List(text);
        Assert.Equal(2, list.Count);
        var child = Assert.Single(list, v => v.Id == 2);
        Assert.Equal("Renamed", child.Name);
        Assert.Equal(1, child.ParentId);
        Assert.Equal("12 34 56", child.Color);
        Assert.Equal([10], child.ObjectIds);
    }

    [Fact]
    public void AssignAndUnassignPreserveOtherGroupsAndDeleteKeepsGeometry()
    {
        var map = PrefabVmfTests.Map(PrefabVmfTests.Box(10), PrefabVmfTests.Entity(30, "thing"));
        var text = VisGroupVmf.Create(map, "One", 1).Text;
        text = VisGroupVmf.Create(text, "Two", 2).Text;
        text = VisGroupVmf.Assign(text, 1, [10, 30], true).Text;
        text = VisGroupVmf.Assign(text, 2, [10], true).Text;
        text = VisGroupVmf.Assign(text, 1, [10], false).Text;
        Assert.Equal([30], Assert.Single(VisGroupVmf.List(text), v => v.Id == 1).ObjectIds);
        text = VisGroupVmf.Delete(text, 2).Text;
        Assert.Single(VisGroupVmf.List(text));
        Assert.Single(VmfBrushSnapshot.Parse(new StringReader(text)).Brushes);
        Assert.Single(VmfEntities.Parse(new StringReader(text)));
        Assert.DoesNotContain("\"visgroupid\" \"2\"", text);
    }

    [Fact]
    public void DeletingParentReparentsChildrenWithoutDeletingTheirMemberships()
    {
        var text = VisGroupVmf.Create(PrefabVmfTests.Map(), "Parent", 1).Text;
        text = VisGroupVmf.Create(text, "Child", 2, 1).Text;
        text = VisGroupVmf.Delete(text, 1).Text;
        Assert.Null(Assert.Single(VisGroupVmf.List(text)).ParentId);
    }

    [Fact]
    public void ManagerRefusesMissingObjectsInvalidGroupsAndDuplicateIds()
    {
        var map = PrefabVmfTests.Map(PrefabVmfTests.Box(10));
        var text = VisGroupVmf.Create(map, "One", 1).Text;
        Assert.Throws<ArgumentException>(() => VisGroupVmf.Create(map, "", 1));
        Assert.Throws<ArgumentException>(() => VisGroupVmf.Create(map, "One", 0));
        Assert.Throws<ArgumentException>(() => VisGroupVmf.Create(map, "One", 2, color: "999 0 0"));
        Assert.Throws<InvalidDataException>(() => VisGroupVmf.Create(text, "Duplicate", 1));
        Assert.Throws<InvalidDataException>(() => VisGroupVmf.Create(text, "Child", 2, 999));
        Assert.Throws<InvalidDataException>(() => VisGroupVmf.Assign(text, 1, [999], true));
        Assert.Throws<InvalidDataException>(() => VisGroupVmf.Assign(text, 1, [100], true));
        Assert.Throws<InvalidDataException>(() => VisGroupVmf.Rename(text, 999, "No"));
        Assert.Throws<InvalidDataException>(() => VisGroupVmf.Delete(text, 999));
    }
}
