using System.Numerics;
using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public sealed class SpatialIndexTests
{
    [Fact]
    public void ExactBoxAndRadiusRejectEmptyCornersOfRotatedBrushBounds()
    {
        var index = SpatialIndex.FromPicker(Picker(Brush(2, Vector3.Zero, 45)));
        var lo = new Vector3(40, 80, 20); var hi = new Vector3(43, 83, 30);
        Assert.Single(index.QueryBox(lo, hi).Matches);
        Assert.Empty(index.QueryBox(lo, hi, exact: true).Matches);
        Assert.Single(index.QueryRadius(new(42, 82, 30), 2).Matches);
        Assert.Empty(index.QueryRadius(new(42, 82, 30), 2, exact: true).Matches);
        Assert.Single(index.QueryBox(new(-1), new(1), exact: true).Matches);
        Assert.Single(index.QueryRadius(new(0, 0, 32), 0, exact: true).Matches);
    }

    [Fact]
    public void ExactBoxFindsContainingBrushAndSheetButNeverSupportVolume()
    {
        var index = SpatialIndex.FromPicker(Picker(Brush(2, Vector3.Zero)));
        Assert.Single(index.QueryBox(new(10), new(12), exact: true).Matches);
        var brush = Brush(3, Vector3.Zero);
        var face = new MapPicking.Face(30, "terrain", true, [new(0, 0, 50), new(64, 0, 50), new(0, 64, 50)]);
        var sheet = SpatialIndex.FromSolids([new(brush, new(0, 0, 50), new(64, 64, 50), [face])]);
        Assert.Single(sheet.QueryBox(new(1, 1, 49), new(2, 2, 51), exact: true).Matches);
        Assert.Empty(sheet.QueryBox(new(1, 1, 10), new(2, 2, 12), exact: true).Matches);
    }

    [Fact]
    public void EntitiesUseBrushGeometryOrExplicitPointRepresentation()
    {
        var owner = new VmfEntity(100, "func_detail", null, null, false, true, new Dictionary<string, string>());
        var point = new VmfEntity(101, "prop_static", new(200, 0, 0), null, false, false, new Dictionary<string, string>());
        var brush = Brush(2, Vector3.Zero) with { EntityId = 100, ClassName = "func_detail" };
        var index = SpatialIndex.FromPicker(Picker(brush), [owner, point]);
        Assert.Equal([2, 100], index.QueryBox(new(10), new(12), exact: true).Matches.Select(x => x.Object.Id).Order());
        var hit = Assert.Single(index.QueryRadius(new(200, 0, 0), 0, exact: true).Matches);
        Assert.Equal(SpatialKind.Entity, hit.Object.Kind);
        Assert.Equal("origin-point", hit.Object.Geometry);
        Assert.Equal(101, hit.Object.Id);
    }

    [Fact]
    public void RayLayersKeepPickerTieOrderAndBvhAvoidsMostTriangles()
    {
        var picker = Picker([Brush(2,Vector3.Zero),Brush(3,Vector3.Zero),
            ..Enumerable.Range(4,200).Select(i=>Brush(i,new(i*256,0,0)))]);
        var index = SpatialIndex.FromPicker(picker);
        var origin = new Vector3(20, 20, 200);
        var expected = picker.PickLayers(origin, -Vector3.UnitZ, 500, 8);
        var actual = index.Raycast(origin, -Vector3.UnitZ, 500, 8);
        Assert.Equal(expected.Select(h => h.SideId), actual.Hits.Select(h => h.Surface!.SideId));
        Assert.Equal(expected.Select(h => h.Distance), actual.Hits.Select(h => h.Distance));
        Assert.True(actual.CandidateTests < 80);
        Assert.True(index.QueryBox(new(10), new(20)).CandidateTests < 20);
        Assert.Empty(index.Raycast(origin, Vector3.UnitX, 500).Hits);
    }

    [Fact]
    public void IntersectionsAndNeighborsUseGeometryAndSelfIsExcluded()
    {
        var index = SpatialIndex.FromPicker(Picker(Brush(2, Vector3.Zero), Brush(3, new(32, 0, 0)), Brush(4, new(200, 0, 0))));
        Assert.Equal([3], index.Intersections(SpatialKind.Brush, 2, exact: true).Matches.Select(x => x.Object.Id));
        Assert.Equal([3, 4], index.Neighbors(SpatialKind.Brush, 2, 500, exact: true).Matches.Select(x => x.Object.Id));
        Assert.Equal(136, index.Neighbors(SpatialKind.Brush, 2, 500, exact: true).Matches[1].Distance, .01);
    }

    [Fact]
    public void InvalidCoordinatesAndZeroRaysFailBeforeQuery()
    {
        var index = SpatialIndex.FromPicker(Picker(Brush(2, Vector3.Zero)));
        Assert.Throws<ArgumentException>(() => index.QueryBox(new(2), new(1)));
        Assert.Throws<ArgumentException>(() => index.QueryRadius(new(float.NaN), 5));
        Assert.Throws<ArgumentOutOfRangeException>(() => index.QueryRadius(Vector3.Zero, -1));
        Assert.Throws<ArgumentException>(() => index.Raycast(Vector3.Zero, Vector3.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => index.Raycast(Vector3.Zero, Vector3.UnitX, layers: 0));
        Assert.Throws<InvalidOperationException>(() => index.Intersections(SpatialKind.Brush, 999));
    }

    [Fact]
    public void RayBroadPhasePreservesPickerBarycentricEdgeTolerance()
    {
        var picker = Picker(Brush(2, Vector3.Zero));
        var origin = new Vector3(64.0005f, 20, 200);
        Assert.NotEmpty(picker.PickLayers(origin, -Vector3.UnitZ));
        var actual = SpatialIndex.FromPicker(picker).Raycast(origin, -Vector3.UnitZ);
        Assert.Equal(picker.PickLayers(origin, -Vector3.UnitZ).Select(h => h.SideId), actual.Hits.Select(h => h.Surface!.SideId));
    }

    [Fact]
    public void LiveNeighborhoodKeepsEntityOriginSeparateFromItsBrushBounds()
    {
        var entity = new VmfEntity(100, "func_detail", new(300, 0, 0), null, false, true, new Dictionary<string, string>());
        var brush = Brush(2, Vector3.Zero) with { EntityId = 100, ClassName = "func_detail" };
        var index = SpatialIndex.FromPicker(Picker(brush), [entity]);
        Assert.Equal([100], index.EntityOrigins(new(300, 0, 0), 0));
        Assert.Empty(index.EntityOrigins(new(20), 5));
        Assert.Empty(index.QueryRadius(new(300, 0, 0), 0).Matches);
    }

    internal static MapPicking Picker(params VmfBrush[] brushes) => MapPicking.Create(new(1, brushes), true);
    internal static VmfBrush Brush(int id, Vector3 offset, float angle = 0)
    {
        Vector3[][] faces = [
            [new(0,64,64),new(64,64,64),new(64,0,64)], [new(0,0,0),new(64,0,0),new(64,64,0)],
            [new(0,64,64),new(0,0,64),new(0,0,0)], [new(64,64,0),new(64,0,0),new(64,0,64)],
            [new(64,64,64),new(0,64,64),new(0,64,0)], [new(64,0,0),new(0,0,0),new(0,0,64)]];
        var transform = Matrix4x4.CreateRotationZ(angle * MathF.PI / 180);
        string P(Vector3 v) { v = Vector3.Transform(v, transform) + offset; return FormattableString.Invariant($"({v.X:G9} {v.Y:G9} {v.Z:G9})"); }
        return new(id, null, "worldspawn", false, faces.Select((f, i) => new VmfBrushFace(id * 10 + i, string.Join(' ', f.Select(P)), "brick/wall")).ToArray(), new(0, 0, 0), new(64, 64, 64));
    }
}
