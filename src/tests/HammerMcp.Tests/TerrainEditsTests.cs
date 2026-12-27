using System.Numerics;
using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public class TerrainEditsTests
{
    private static TerrainFace Face(int id = 1, float z = 0, float x = 0)
    {
        var points = (from r in Enumerable.Range(0, 5)
                      from c in Enumerable.Range(0, 5)
                      select new Vector3(x + c, r, z)).ToArray();
        return new(id, id + 100, "nature/blend", 2, (Vector3[])points.Clone(), points, new float[25]);
    }

    private static readonly TerrainBrush Brush = new(new(2, 2, 0), 10, Falloff: "constant");

    private static Vector3[] Plane(float z) =>
        [new(-10, -10, z), new(10, -10, z), new(10, 10, z),
         new(-10, -10, z), new(10, 10, z), new(-10, 10, z)];

    [Fact]
    public void SculptReturnsCopiesExactDeltasAndPreservesBorders()
    {
        var original = Face();
        var result = TerrainEdits.Sculpt([original], "raise", Brush, 4);
        Assert.All(original.Points, p => Assert.Equal(0, p.Z));
        Assert.NotSame(original.Points, result.Faces[0].Points);
        Assert.Equal(9, result.Deltas.Count);
        Assert.Equal(4, result.Faces[0].Points[12].Z);
        Assert.Equal(0, result.Faces[0].Points[0].Z);
        var delta = Assert.Single(result.Deltas, d => d.Index == 12);
        Assert.Equal(original.Points[12], delta.Before);
        Assert.Equal(result.Faces[0].Points[12], delta.After);
        Assert.Equal(0, delta.AlphaAfter);
        Assert.Equal(-2, TerrainEdits.Sculpt([original], "lower", Brush, 2).Faces[0].Points[12].Z);
    }

    [Fact]
    public void AlphaPaintingChangesOnlyAlphaAndHasFalloff()
    {
        var original = Face(z: 7);
        var result = TerrainEdits.PaintAlpha([original], Brush with { Radius = 2, Strength = .5f, Falloff = "linear" }, 255);
        Assert.Equal(original.Points, result.Faces[0].Points);
        Assert.Equal(original.Base, result.Faces[0].Base);
        Assert.All(original.Alpha, a => Assert.Equal(0, a));
        Assert.Equal(127.5f, result.Faces[0].Alpha[12]);
        Assert.Equal(63.75f, result.Faces[0].Alpha[13]);
        Assert.All(result.Deltas, d => Assert.Equal(d.Before, d.After));
        Assert.Throws<InvalidDataException>(() => TerrainEdits.PaintAlpha([original], Brush, 256));
    }

    [Fact]
    public void SmoothingIsSynchronousAndFlattenUsesRequestedHeight()
    {
        var original = Face();
        original.Points[12] += new Vector3(0, 0, 12);
        var smooth = TerrainEdits.Sculpt([original], "smooth", Brush with { Strength = .5f });
        Assert.Equal(6, smooth.Faces[0].Points[12].Z);
        Assert.Equal(1.5f, smooth.Faces[0].Points[13].Z);
        var flat = TerrainEdits.Sculpt([original], "flatten", Brush with { Strength = .5f }, flattenHeight: 2);
        Assert.Equal(7, flat.Faces[0].Points[12].Z);
        Assert.Equal(12, original.Points[12].Z);
    }

    [Fact]
    public void BatchMovementGuardRejectsWithoutChangingAnyInput()
    {
        var first = Face();
        var second = Face(2);
        Assert.Throws<InvalidDataException>(() => TerrainEdits.Sculpt([first, second], "raise", Brush with { MaxMove = 2 }, 3));
        Assert.All(first.Points.Concat(second.Points), p => Assert.Equal(0, p.Z));
        Assert.Throws<InvalidDataException>(() => TerrainEdits.Sculpt([first], "raise", Brush with { Radius = 0 }));
        Assert.Throws<InvalidDataException>(() => TerrainEdits.Sculpt([first], "raise", Brush with { Center = new(float.NaN) }));
    }

    [Fact]
    public void ConformSelectsNearestHitHonorsDepthAndOffset()
    {
        var original = Face(z: 10);
        var mesh = Plane(0).Concat(Plane(3)).ToArray();
        var result = TerrainEdits.Conform([original], mesh, Brush, depth: 8, offset: 1);
        Assert.Equal(4, result.Faces[0].Points[12].Z);
        Assert.Equal(9, result.Deltas.Count);
        var miss = TerrainEdits.Conform([original], mesh, Brush, depth: 6);
        Assert.Empty(miss.Deltas);
        Assert.Equal(9, miss.MissedVertices);
        Assert.Throws<InvalidDataException>(() => TerrainEdits.Conform([original], mesh, Brush, depth: 6, requireAll: true));
        Assert.Throws<InvalidDataException>(() => TerrainEdits.Conform([original], mesh, Brush with { MaxMove = 2 }, depth: 8));
        Assert.All(original.Points, p => Assert.Equal(10, p.Z));
    }

    [Fact]
    public void ConformDoesNotExtrapolateAcrossMeshGaps()
    {
        var face = Face(z: 10);
        Vector3[] triangle = [new(0, 0, 3), new(1, 0, 3), new(0, 1, 3)];
        var result = TerrainEdits.Conform([face], triangle, Brush, depth: 20);
        Assert.Empty(result.Deltas);
        Assert.Equal(9, result.MissedVertices);
    }

    [Fact]
    public void SuppliedTargetsAreValidatedAndCopiedWithoutReadingAMap()
    {
        var supplied = Plane(2);
        var target = TerrainEdits.BuildTarget("missing.vmf", null, triangles: supplied);
        Assert.Equal(supplied, target);
        Assert.NotSame(supplied, target);
        Assert.Throws<InvalidDataException>(() => TerrainEdits.BuildTarget("missing.vmf", null, triangles: [Vector3.Zero]));
    }

    [Fact]
    public void ConformTraversesTheIndexAndSupportsHorizontalProjection()
    {
        var face = Face(z: 10);
        var planes = Enumerable.Range(0, 20).SelectMany(i => Plane(-i)).ToArray();
        Assert.Equal(0, TerrainEdits.Conform([face], planes, Brush, depth: 30).Faces[0].Points[12].Z);
        Vector3[] wall = [new(10, -20, -20), new(10, 20, -20), new(10, 20, 20),
                          new(10, -20, -20), new(10, 20, 20), new(10, -20, 20)];
        var result = TerrainEdits.Conform([face], wall, Brush with { Radius = 50 }, Vector3.UnitX, depth: 20);
        Assert.Equal(new Vector3(10, 2, 10), result.Faces[0].Points[12]);
    }

    [Fact]
    public void TargetIdsUseRealSavedBrushPolygonsAndRejectMissingTargets()
    {
        string path = Path.Combine(Path.GetTempPath(), "terrain-target-" + Guid.NewGuid().ToString("N") + ".vmf");
        string[] planes = ["(0 4 3) (4 4 3) (4 0 3)", "(0 0 0) (4 0 0) (4 4 0)",
            "(0 4 3) (0 0 3) (0 0 0)", "(4 4 0) (4 0 0) (4 0 3)",
            "(4 4 3) (0 4 3) (0 4 0)", "(4 0 0) (0 0 0) (0 0 3)"];
        string brush = "solid\n{\n\"id\" \"12\"\n" + string.Concat(planes.Select((p, i) =>
            $"side\n{{\n\"id\" \"{120 + i}\"\n\"plane\" \"{p}\"\n\"material\" \"concrete\"\n}}\n")) + "}\n";
        try
        {
            File.WriteAllText(path, "versioninfo\n{\n\"mapversion\" \"1\"\n}\nworld\n{\n\"id\" \"1\"\n\"classname\" \"worldspawn\"\n" + brush + "}\n");
            var whole = TerrainEdits.BuildTarget(path, [12]);
            var top = TerrainEdits.BuildTarget(path, [120]);
            Assert.Equal(36, whole.Length);
            Assert.Equal(6, top.Length);
            Assert.All(top, p => Assert.Equal(3, p.Z));
            Assert.Equal(3, TerrainEdits.Conform([Face(z: 10)], whole, Brush, depth: 20).Faces[0].Points[12].Z);
            Assert.Throws<InvalidDataException>(() => TerrainEdits.BuildTarget(path, [999]));
            Assert.Throws<InvalidDataException>(() => TerrainEdits.BuildTarget(path, [12, 12]));
        }
        finally { File.Delete(path); }
    }
}
