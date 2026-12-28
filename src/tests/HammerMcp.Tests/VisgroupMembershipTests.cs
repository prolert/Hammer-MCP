using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public sealed class VisgroupMembershipTests
{
    [Fact]
    public void AdditiveAssignmentVerifiesOnlyRequestedBrushAndKeepsExistingMemberships()
    {
        string source = Source();
        var plan = VisgroupMembershipPlan.Prepare(source, 2, "Existing", false);
        var after = VisGroupVmf.Assign(source, 1000, [2], true).Text;
        var result = plan.Verify(after);
        Assert.Equal(1000, result.GroupId);
        Assert.Equal(new[] { 1000, 1001 }, result.Memberships);
        Assert.Equal(2, result.BrushId);
    }

    [Fact]
    public void CreationRequiresOneFreshRootGroupAssignedOnlyToTarget()
    {
        string source = Source();
        var plan = VisgroupMembershipPlan.Prepare(source, 2, "New manual", true);
        string after = VisGroupVmf.Assign(VisGroupVmf.Create(source, "New manual", 1010).Text, 1010, [2], true).Text;
        Assert.Equal(1010, plan.Verify(after).GroupId);
        Assert.Throws<InvalidDataException>(() => plan.Verify(VisGroupVmf.Assign(after, 1010, [9], true).Text));
        Assert.Throws<InvalidDataException>(() => plan.Verify(VisGroupVmf.Create(after, "Unexpected", 1011).Text));
    }

    [Fact]
    public void WrongTargetRemovedMembershipRenamedGroupAndOtherObjectChangesAreRejected()
    {
        string source = Source();
        var plan = VisgroupMembershipPlan.Prepare(source, 2, "Existing", false);
        string assigned = VisGroupVmf.Assign(source, 1000, [2], true).Text;
        Assert.Throws<InvalidDataException>(() => plan.Verify(VisGroupVmf.Assign(source, 1000, [9], true).Text));
        Assert.Throws<InvalidDataException>(() => plan.Verify(VisGroupVmf.Assign(assigned, 1001, [2], false).Text));
        Assert.Throws<InvalidDataException>(() => plan.Verify(VisGroupVmf.Rename(assigned, 1001, "Renamed").Text));
        Assert.Throws<InvalidDataException>(() => plan.Verify(assigned.Replace("old/material", "changed/material", StringComparison.Ordinal)));
    }

    [Fact]
    public void NoopAndAmbiguousNamesAreResolvedBeforeAnyUiAssignment()
    {
        string source = Source();
        Assert.True(VisgroupMembershipPlan.Prepare(source, 2, "Keep", false).Unchanged);
        Assert.Throws<ArgumentException>(() => VisgroupMembershipPlan.Prepare(source, 2, "Keep", true));
        Assert.Throws<ArgumentException>(() => VisgroupMembershipPlan.Prepare(source, 2, "Missing", false));
        Assert.Throws<ArgumentException>(() => VisgroupMembershipPlan.Prepare(VisGroupVmf.Create(source, "existing", 1010).Text, 2, "Existing", false));
        Assert.Throws<ArgumentException>(() => VisgroupMembershipPlan.Prepare(source, 999, "Existing", false));
    }

    [Fact]
    public void DirectSelectionRequiresExactBrushIdAndFaceCountWithoutBoundsInference()
    {
        var exact = new BrushSelection(6, 2, default, default);
        VisgroupMembershipPlan.RequireSelection(exact, 2, 6);
        Assert.Throws<InvalidOperationException>(() => VisgroupMembershipPlan.RequireSelection(null, 2, 6));
        Assert.Throws<InvalidOperationException>(() => VisgroupMembershipPlan.RequireSelection(exact with { Id = null }, 2, 6));
        Assert.Throws<InvalidOperationException>(() => VisgroupMembershipPlan.RequireSelection(exact with { Id = 9 }, 2, 6));
        Assert.Throws<InvalidOperationException>(() => VisgroupMembershipPlan.RequireSelection(exact, 2, 8));
    }

    private static string Source()
    {
        string text = ProceduralGeometry.Generate("versioninfo { \"mapversion\" \"1\" } world { \"id\" \"1\" \"classname\" \"worldspawn\" }",
            """[{"kind":"box","origin":[0,0,0],"size":[64,64,64],"material":"old/material"},{"kind":"box","origin":[128,0,0],"size":[64,64,64],"material":"old/material"}]""").Text;
        text = VisGroupVmf.Create(text, "Existing", 1000).Text;
        text = VisGroupVmf.Create(text, "Keep", 1001).Text;
        return VisGroupVmf.Assign(text, 1001, [2], true).Text;
    }
}
