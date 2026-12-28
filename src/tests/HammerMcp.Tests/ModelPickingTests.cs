using System.Numerics;
using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public sealed class ModelPickingTests
{
    private static EditorProjection Projection() => EditorProjection.Parse([0,0,0, 1,0,0,0, 0,1,0,0, 0,0,1,1, 0,0,0,1]);
    private static SceneTriangle Triangle(int id, float z) => new(0, 0, id, "models/tree.mdl", new(-1,-1,z), new(1,-1,z), new(0,1,z));
    private static MapPicking.Hit Brush(float distance) => new(40, 41, null, "worldspawn", "brick/wall", false,
        new(0,0,distance), -Vector3.UnitZ, distance, 0, null, Vector3.UnitX);

    [Fact]
    public void ActualMeshTrianglesDetermineTheNearestModelAndWorldDistance()
    {
        var result = ModelPicking.Cast(Projection(), .5f, .5f, [Triangle(20, 10), Triangle(10, 5)]);
        Assert.Equal(10, result.Hit!.EntityId);
        Assert.Equal(5, result.Hit.Distance);
        Assert.Equal(new Vector3(0,0,5), result.Hit.Position);
        Assert.Equal(-Vector3.UnitZ, result.Hit.Normal);
        Assert.Equal([10,20], result.Candidates.Select(h => h.EntityId).ToArray());
        Assert.Null(result.Occluded);
    }

    [Fact]
    public void AModelBoxCannotInventAHitThroughARealTriangleGap()
    {
        var triangle = new SceneTriangle(0, 0, 5, "models/open.mdl", new(0,2,5), new(2,0,5), new(2,2,5));
        var result = ModelPicking.Cast(Projection(), .5f, .5f, [triangle]);
        Assert.Null(result.Hit);
        Assert.Empty(result.Candidates);
    }

    [Fact]
    public void NormalizedPixelUsesCapturedProjectionIncludingTopLeftConvention()
    {
        var triangle = new SceneTriangle(0, 0, 7, "models/leaf.mdl", new(4,4,5), new(6,4,5), new(5,6,5));
        var result = ModelPicking.Cast(Projection(), 1, 0, [triangle]);
        Assert.Equal(7, result.Hit!.EntityId);
        Assert.Equal(new Vector3(5,5,5), result.Hit.Position);
        Assert.Equal(MathF.Sqrt(75), result.Hit.Distance, .0001);
        Assert.Null(ModelPicking.Cast(Projection(), 1, 1, [triangle]).Hit);
    }

    [Fact]
    public void NearerBrushOccludesTheCandidateButRetainsItsIdentityForInspection()
    {
        var result = ModelPicking.Cast(Projection(), .5f, .5f, [Triangle(10, 5)], Brush(3), true);
        Assert.True(result.Occluded);
        Assert.Null(result.Hit);
        Assert.Equal(10, Assert.Single(result.Candidates).EntityId);
        Assert.False(ModelPicking.Cast(Projection(), .5f, .5f, [Triangle(10, 5)], Brush(8), true).Occluded);
        Assert.NotNull(ModelPicking.Cast(Projection(), .5f, .5f, [Triangle(10, 5)], Brush(4.99f), true).Hit);
    }

    [Fact]
    public void CoincidentModelsAreAmbiguousButDuplicateTrianglesOfOnePropAreNot()
    {
        var result = ModelPicking.Cast(Projection(), .5f, .5f, [Triangle(20, 5), Triangle(10, 5), Triangle(10, 5)]);
        Assert.Null(result.Hit);
        Assert.Equal([10,20], result.CoincidentIds);
        Assert.Equal(2, result.Candidates.Count);
        Assert.NotNull(ModelPicking.Cast(Projection(), .5f, .5f, [Triangle(10, 5), Triangle(10, 5)]).Hit);
    }

    [Fact]
    public void PickingRejectsInvalidPixelsBudgetsAndUnownedTriangles()
    {
        Assert.ThrowsAny<ArgumentException>(() => ModelPicking.Cast(Projection(), float.NaN, .5f, []));
        Assert.ThrowsAny<ArgumentException>(() => ModelPicking.Cast(Projection(), .5f, -1, []));
        Assert.ThrowsAny<ArgumentException>(() => ModelPicking.Cast(Projection(), .5f, .5f, [], maxDistance: 0));
        Assert.ThrowsAny<ArgumentException>(() => ModelPicking.Cast(Projection(), .5f, .5f, [], limit: 0));
        Assert.Throws<InvalidDataException>(() => ModelPicking.Cast(Projection(), .5f, .5f,
            [Triangle(10,5) with { EntityId = null }]));
        Assert.Throws<InvalidDataException>(() => ModelPicking.Cast(Projection(), .5f, .5f,
            [Triangle(10,5) with { A = new(float.NaN, 0, 0) }]));
    }

    [Fact]
    public void BehindCameraAndOutOfRangeTrianglesAreNotPicked()
    {
        Assert.Null(ModelPicking.Cast(Projection(), .5f, .5f, [Triangle(10,-5)]).Hit);
        Assert.Null(ModelPicking.Cast(Projection(), .5f, .5f, [Triangle(10,5)], maxDistance: 4).Hit);
        Assert.NotNull(ModelPicking.Cast(Projection(), .5f, .5f, [Triangle(10,5)], maxDistance: 5).Hit);
    }
}
