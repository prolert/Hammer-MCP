using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public sealed class MaterialLivePlanTests
{
    [Fact]
    public void ReplacementReturnsOnlyChangedFacesWithOriginalPlaneAndCompleteUvs()
    {
        var source = Brushes();
        source[10].Faces[1] = source[10].Faces[1] with { Material = "new/floor" };
        var plan = MaterialLivePlan.Replace(source, [100, 101], "materials/new/floor.vmt");
        var changed = Assert.Single(plan.Changes);
        Assert.Equal(100, changed.Id);
        Assert.Equal("new/floor", changed.Material);
        Assert.Equal("[1 0 0 0] 0.25", changed.UAxis);
        Assert.Equal("[0 -1 0 0] 0.25", changed.VAxis);
        Assert.Equal(source[10].Faces[0].Plane, changed.Plane);
        Assert.Equal("old/floor", source[10].Faces[0].Material);
        Assert.Equal(2, plan.After.Count);
    }

    [Fact]
    public void RotationIsRelativeToObservedAxesAndAbsoluteScaleShiftOverrideIt()
    {
        var source = Brushes();
        source[10].Faces[0] = source[10].Faces[0] with { UAxis = "[0 1 0 12] 0.25", VAxis = "[1 0 0 16] 0.25" };
        var plan = MaterialLivePlan.Align(source, [100], rotateDegrees: 90, scaleU: .5f, shiftV: -4);
        var face = Assert.Single(plan.Changes);
        Assert.Equal("[-1 0 0 12] 0.5", face.UAxis);
        Assert.Equal("[0 1 0 -4] 0.25", face.VAxis);
        Assert.Equal("[0 1 0 12] 0.25", source[10].Faces[0].UAxis);
    }

    [Fact]
    public void ReferenceCopiesObservedMappingAndOptionallyMaterialWithoutChangingTheReference()
    {
        var source = Brushes();
        source[20].Faces[0] = source[20].Faces[0] with { Material = "sample/material", UAxis = "[0 1 0 7] 0.5", VAxis = "[1 0 0 8] 0.125" };
        var plan = MaterialLivePlan.Align(source, [100], referenceSideId: 200, copyMaterial: true, rotateToFace: false);
        var face = Assert.Single(plan.Changes);
        Assert.Equal("sample/material", face.Material);
        Assert.Equal("[0 1 0 7] 0.5", face.UAxis);
        Assert.Equal("[1 0 0 8] 0.125", face.VAxis);
        Assert.Equal(200, source[20].Faces[0].Id);
        Assert.Equal(new[] { 100 }, plan.After.Select(f => f.SideId));
    }

    [Fact]
    public void UnchangedMaterialAndAlignmentProduceNoNativeFaces()
    {
        Assert.Empty(MaterialLivePlan.Replace(Brushes(), [100], "old/floor").Changes);
        Assert.Empty(MaterialLivePlan.Align(Brushes(), [100], rotateDegrees: 0, scaleU: .25f, shiftU: 0).Changes);
    }

    [Fact]
    public void WholeDisplacementBrushHiddenAndBrushEntityTargetsAreRefused()
    {
        foreach (var brush in new[]
        {
            Brushes()[10] with { Hidden = true },
            Brushes()[10] with { EntityId = 99, ClassName = "func_detail" },
            Brushes()[10] with { Faces = Brushes()[10].Faces.Select((f, i) => i == 1 ? f with { HasDisplacement = true } : f).ToArray() },
        })
        {
            var source = new Dictionary<int, VmfBrush> { [10] = brush };
            Assert.Throws<ArgumentException>(() => MaterialLivePlan.Replace(source, [100], "new/floor"));
            Assert.Empty(MaterialLivePlan.Inspect(source));
        }
    }

    [Fact]
    public void InspectListsEligibleUnsavedFacesWithOwnershipAndExactUvs()
    {
        var faces = MaterialLivePlan.Inspect(Brushes(), [200, 100]);
        Assert.Equal(new[] { 200, 100 }, faces.Select(f => f.SideId));
        Assert.Equal(new[] { 20, 10 }, faces.Select(f => f.BrushId));
        Assert.All(faces, f => Assert.Equal("[1 0 0 0] 0.25", f.UAxis));
    }

    [Fact]
    public void ReadOnlyInspectionDoesNotRequireNativeWritableAsciiMaterialNames()
    {
        var source = Brushes();
        source[10].Faces[0] = source[10].Faces[0] with { Material = "custom/текстура" };
        Assert.Equal("custom/текстура", Assert.Single(MaterialLivePlan.Inspect(source, [100])).Material);
    }

    [Fact]
    public void InvalidSelectionsAxesAndNativeStringsFailBeforeAnyPlanIsReturned()
    {
        Assert.Throws<ArgumentException>(() => MaterialLivePlan.Replace(Brushes(), [100, 100], "new/floor"));
        Assert.Throws<ArgumentException>(() => MaterialLivePlan.Replace(Brushes(), [999], "new/floor"));
        Assert.Throws<ArgumentException>(() => MaterialLivePlan.Align(Brushes(), [100], scaleU: 0));
        Assert.Throws<ArgumentException>(() => MaterialLivePlan.Replace(Brushes(), [100], "new/текстура"));
        var source = Brushes();
        source[10].Faces[0] = source[10].Faces[0] with { UAxis = null };
        Assert.Throws<ArgumentException>(() => MaterialLivePlan.Replace(source, [100], "new/floor"));
        source = Brushes();
        source[20].Faces[0] = source[20].Faces[0] with { Id = 100 };
        Assert.Throws<ArgumentException>(() => MaterialLivePlan.Replace(source, [100], "new/floor"));
    }

    private static Dictionary<int, VmfBrush> Brushes() => new() { [10] = Box(10, 100, 0), [20] = Box(20, 200, 128) };
    private static VmfBrush Box(int id, int side, int x)
    {
        string[] planes = [$"({x} 0 64) ({x + 64} 0 64) ({x + 64} 64 64)", $"({x} 0 0) ({x + 64} 0 0) ({x + 64} 64 0)",
            $"({x} 64 64) ({x} 0 64) ({x} 0 0)", $"({x + 64} 64 0) ({x + 64} 0 0) ({x + 64} 0 64)",
            $"({x + 64} 64 64) ({x} 64 64) ({x} 64 0)", $"({x + 64} 0 0) ({x} 0 0) ({x} 0 64)"];
        return new(id, null, "worldspawn", false, planes.Select((p, i) => new VmfBrushFace(side + i, p, "old/floor")
            { UAxis = "[1 0 0 0] 0.25", VAxis = "[0 -1 0 0] 0.25" }).ToArray(), default, default);
    }
}
