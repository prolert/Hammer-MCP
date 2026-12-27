using System.Numerics;
using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public class TerrainDabTests
{
    [Theory]
    [InlineData("x", 16)]
    [InlineData("y", -12)]
    [InlineData("z", 95)]
    [InlineData("alpha", 86)]
    public void SingleVertexDabRetainsIdsAndOwnsItsArrays(string channel, float amount)
    {
        var source = Floor();
        var dab = new TerrainDab(45, 4, 4, channel, amount);
        var edited = dab.Apply(source);
        Assert.Equal(45, edited.SideId);
        Assert.Equal(44, edited.BrushId);
        Assert.Equal(3, edited.Power);
        Assert.NotSame(source.Base, edited.Base);
        Assert.NotSame(source.Points, edited.Points);
        Assert.NotSame(source.Alpha, edited.Alpha);
        for (int i = 0; i < 81; i++)
        {
            var delta = edited.Points[i] - source.Points[i];
            Assert.Equal(i == 40 && channel != "alpha" ? Axis(channel) * amount : Vector3.Zero, delta);
            Assert.Equal(i == 40 && channel == "alpha" ? amount : 0, edited.Alpha[i]);
        }
        Assert.Equal(dab, TerrainDab.Match(source, edited));
        edited.Base[0] = Vector3.One;
        Assert.Equal(Vector3.Zero, source.Base[0]);
    }

    [Theory]
    [InlineData(3, 5)]
    [InlineData(5, 13)]
    [InlineData(7, 25)]
    public void DiamondBrushMatchesNativeAddFilter(int size, int changed)
    {
        var source = Floor();
        var dab = new TerrainDab(45, 4, 4, "z", 64, size);
        var output = dab.Apply(source);
        Assert.Equal(changed, output.Points.Zip(source.Points).Count(p => p.First != p.Second));
        Assert.Equal(64, output.Points[40].Z);
        Assert.Equal(32, output.Points[41].Z);
        if (size >= 5) Assert.Equal(16, output.Points[42].Z);
        if (size == 7) Assert.Equal(8, output.Points[43].Z);
        Assert.Equal(0, output.Points[0].Z);
        Assert.Equal(dab, TerrainDab.Match(source, output));
    }

    [Fact]
    public void AlphaClampsAndRecognizesTheEquivalentSaturatedStroke()
    {
        var original = Floor() with { Alpha = Enumerable.Repeat(200f, 81).ToArray() };
        var dab = new TerrainDab(45, 4, 4, "alpha", 100, 3);
        var output = dab.Apply(original);
        Assert.Equal(255, output.Alpha[40]);
        Assert.Equal(250, output.Alpha[41]);
        Assert.Equal(dab, TerrainDab.Match(original, output));
        var lowered = new TerrainDab(45, 4, 4, "alpha", -255).Apply(original);
        Assert.Equal(0, lowered.Alpha[40]);
        var equivalent = TerrainDab.Match(original, lowered);
        Assert.NotNull(equivalent);
        Assert.Equal(lowered.Alpha, equivalent.Apply(original).Alpha);
    }

    [Theory]
    [InlineData(int.MaxValue, 4, 3)]
    [InlineData(4, int.MinValue, 3)]
    [InlineData(0, 4, 1)]
    [InlineData(1, 4, 3)]
    [InlineData(2, 4, 5)]
    [InlineData(4, 7, 3)]
    public void RefusesAnyWeightedBoundaryVertex(int row, int column, int size)
    {
        var face = Floor();
        Assert.Throws<ArgumentException>(() => new TerrainDab(45, row, column, "z", 16, size).Apply(face));
        Assert.All(face.Points, p => Assert.Equal(0, p.Z));
    }

    [Fact]
    public void RejectsUnsupportedAndMalformedRequests()
    {
        var face = Floor();
        foreach (var dab in new[]
        {
            new TerrainDab(999, 4, 4, "z", 16), new TerrainDab(45, 4, 4, "q", 16),
            new TerrainDab(45, 4, 4, "z", 0), new TerrainDab(45, 4, 4, "z", float.NaN),
            new TerrainDab(45, 4, 4, "z", 129), new TerrainDab(45, 4, 4, "alpha", 256),
            new TerrainDab(45, 4, 4, "z", 16, 2), new TerrainDab(45, 4, 4, "z", 16, 9),
            new TerrainDab(45, -1, 4, "z", 16), new TerrainDab(45, 4, 9, "z", 16)
        }) Assert.Throws<ArgumentException>(() => dab.Apply(face));
        Assert.Throws<ArgumentException>(() => new TerrainDab(45, 4, 4, "z", 16).Apply(face with { Points = new Vector3[80] }));
    }

    [Fact]
    public void MatchRejectsMultipleStrokesMixedChannelsAndMetadataChanges()
    {
        var before = Floor();
        var first = new TerrainDab(45, 3, 3, "z", 16).Apply(before);
        Assert.Null(TerrainDab.Match(before, before));
        Assert.Null(TerrainDab.Match(before, new TerrainDab(45, 5, 5, "z", 16).Apply(first)));
        Assert.Null(TerrainDab.Match(before, new TerrainDab(45, 3, 3, "alpha", 16).Apply(first)));
        Assert.Null(TerrainDab.Match(before, first with { SideId = 99 }));
        Assert.Null(TerrainDab.Match(before, first with { BrushId = 99 }));
        Assert.Null(TerrainDab.Match(before, first with { Material = "different" }));
        Assert.Null(TerrainDab.Match(before, first with { Power = 2 }));
        var shiftedBase = first.Base.ToArray(); shiftedBase[0].X += 1;
        Assert.Null(TerrainDab.Match(before, first with { Base = shiftedBase }));
    }

    [Fact]
    public void VerifyChecksEverySideAndOnlyAllowsExpectedTargetRounding()
    {
        var before = new Dictionary<int, TerrainFace> { [45] = Floor(), [52] = Floor(52, 51) };
        var target = new TerrainDab(45, 4, 4, "z", 16).Apply(before[45]);
        var after = new Dictionary<int, TerrainFace>(before) { [45] = target };
        Assert.True(TerrainDab.Verify(before, after, target));
        var rounded = target.Points.ToArray(); rounded[40].Z += .005f;
        after[45] = target with { Points = rounded };
        Assert.True(TerrainDab.Verify(before, after, target));
        rounded[40].Z += .02f;
        Assert.False(TerrainDab.Verify(before, after, target));
        after[45] = target;
        after[52] = new TerrainDab(52, 4, 4, "alpha", 1).Apply(before[52]);
        Assert.False(TerrainDab.Verify(before, after, target));
        after[52] = before[52] with { BrushId = 77 };
        Assert.False(TerrainDab.Verify(before, after, target));
        after.Remove(52);
        Assert.False(TerrainDab.Verify(before, after, target));
        after[99] = Floor(99);
        Assert.False(TerrainDab.Verify(before, after, target));
    }

    [Fact]
    public void MatchAndVerifyRejectMalformedFacesWithoutThrowing()
    {
        var face = Floor();
        var expected = new TerrainDab(45, 4, 4, "z", 16).Apply(face);
        var broken = face with { Alpha = new float[0] };
        Assert.Null(TerrainDab.Match(broken, expected));
        Assert.Null(TerrainDab.Match(face, broken));
        Assert.False(TerrainDab.Verify(new Dictionary<int, TerrainFace> { [45] = broken },
            new Dictionary<int, TerrainFace> { [45] = expected }, expected));
        var changed = expected.Points.ToArray(); changed[0] = new(float.NaN, 0, 0);
        Assert.False(TerrainDab.Verify(new Dictionary<int, TerrainFace> { [45] = face },
            new Dictionary<int, TerrainFace> { [45] = expected with { Points = changed } }, expected));
    }

    [Fact]
    public void MissingTinyDabOrChangedUntouchedVertexNeverCountsAsSuccess()
    {
        var face = Floor();
        var before = new Dictionary<int, TerrainFace> { [45] = face };
        var tiny = new TerrainDab(45, 4, 4, "z", .005f).Apply(face);
        Assert.False(TerrainDab.Verify(before, before, tiny));
        var target = new TerrainDab(45, 4, 4, "z", 8).Apply(face);
        var extra = new TerrainDab(45, 5, 5, "alpha", .002f).Apply(target);
        Assert.False(TerrainDab.Verify(before, new Dictionary<int, TerrainFace> { [45] = extra }, target));
    }

    private static Vector3 Axis(string channel) => channel switch { "x" => Vector3.UnitX, "y" => Vector3.UnitY, _ => Vector3.UnitZ };
    private static TerrainFace Floor(int id = 45, int brush = 44)
    {
        var points = Enumerable.Range(0, 81).Select(i => new Vector3(i % 9 * 56, i / 9 * 56, 0)).ToArray();
        return new(id, brush, "dev/dev_measuregeneric01", 3, points.ToArray(), points, new float[81]);
    }
}
