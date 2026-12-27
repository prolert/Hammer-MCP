using System.Numerics;
using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public class TerrainSeamsTests
{
    [Fact]
    public void FindsFullReversedAndPartialEdgesWithoutMatchingParallelEdges()
    {
        var a = Face(1, 0, 0, 16, 16);
        var b = Face(2, 16, 0, 32, 16, z: 3, alpha: 30);
        var c = Face(3, 0, 16, 8, 24);
        var separate = Face(4, 33, 0, 49, 16);

        var result = TerrainSeams.Analyze([a, b, c, separate]);

        Assert.Equal(2, result.Seams.Count);
        var full = Assert.Single(result.Seams, x => x.SideB == 2);
        Assert.False(full.Partial);
        Assert.True(full.Reversed);
        Assert.Equal(3, full.MaxGap, 4);
        Assert.Equal(30, full.MaxAlphaGap, 4);
        Assert.True(Assert.Single(result.Seams, x => x.SideB == 3).Partial);
        Assert.Equal([2, 3], TerrainSeams.Neighbors([a, b, c, separate], 1));
    }

    [Fact]
    public void MetricsSampleBothPowerGridsAndKeepAllThreeCoordinateGaps()
    {
        var a = Face(1, 0, 0, 16, 16);
        var b = Face(2, 16, 0, 32, 16, power: 3);
        b.Points[3 * b.Size] += new Vector3(2, 3, 4);
        b.Alpha[3 * b.Size] = 100;

        var seam = Assert.Single(TerrainSeams.Analyze([a, b]).Seams);

        Assert.Equal(2, seam.MaxXGap, 4);
        Assert.Equal(3, seam.MaxYGap, 4);
        Assert.Equal(4, seam.MaxZGap, 4);
        Assert.Equal(MathF.Sqrt(29), seam.MaxGap, 4);
        Assert.Equal(100, seam.MaxAlphaGap, 4);
    }

    [Fact]
    public void AverageSewClonesInputsAndOptionallySewsAlpha()
    {
        var a = Face(1, 0, 0, 16, 16, alpha: 10);
        var b = Face(2, 16, 0, 32, 16, z: 4, alpha: 30);

        var result = TerrainSeams.Sew([a, b], [1, 2], new(SewAlpha: true));

        Assert.Equal([1, 2], result.ChangedSideIds);
        Assert.Equal(10, result.ChangedVertices);
        Assert.Equal(0, result.After.MaxGap, 4);
        Assert.Equal(0, result.After.MaxAlphaGap, 4);
        Assert.Equal(2, result.Faces[0].Points[4].Z, 4);
        Assert.Equal(20, result.Faces[1].Alpha[0], 4);
        Assert.Equal(0, a.Points[4].Z);
        Assert.Equal(4, b.Points[0].Z);
        Assert.Equal(10, a.Alpha[4]);
        Assert.True(result.Validation.IsValid);

        var geometryOnly = TerrainSeams.Sew([a, b], [1, 2]);
        Assert.Equal(10, geometryOnly.Faces[0].Alpha[4]);
        Assert.Equal(30, geometryOnly.Faces[1].Alpha[0]);
    }

    [Theory]
    [InlineData(TerrainSeamAnchor.Source, 0)]
    [InlineData(TerrainSeamAnchor.Target, 4)]
    public void AnchorUsesExplicitSourceRatherThanIdOrder(TerrainSeamAnchor anchor, float expected)
    {
        var source = Face(20, 0, 0, 16, 16);
        var target = Face(10, 16, 0, 32, 16, z: 4);

        var result = TerrainSeams.Sew([source, target], [20, 10],
            new(Anchor: anchor, SourceSideId: 20));

        Assert.Equal(0, result.After.MaxGap, 4);
        Assert.Equal(expected, result.Faces[0].Points[4].Z, 4);
        Assert.Equal(expected, result.Faces[1].Points[0].Z, 4);
    }

    [Fact]
    public void DifferentPowersProduceOneSharedPolylineEvenWhenTheFineSourceIsCurved()
    {
        var fine = Face(1, 0, 0, 16, 16, power: 3);
        var coarse = Face(2, 16, 0, 32, 16);
        for (var row = 0; row < fine.Size; row++)
            fine.Points[row * fine.Size + fine.Size - 1].Z = row % 2 == 0 ? 2 : 5;

        var result = TerrainSeams.Sew([fine, coarse], [1, 2],
            new(Anchor: TerrainSeamAnchor.Source, SourceSideId: 1));

        Assert.InRange(result.After.MaxGap, 0, 0.0001f);
        Assert.All(Enumerable.Range(0, fine.Size), row =>
            Assert.Equal(2, result.Faces[0].Points[row * fine.Size + fine.Size - 1].Z, 4));
    }

    [Fact]
    public void PartialEdgesWithDifferentPowersAreSewn()
    {
        var a = Face(1, 0, 0, 16, 16, z: 2);
        var b = Face(2, 16, 0, 24, 8, power: 3, z: 4);

        var result = TerrainSeams.Sew([a, b], [1, 2]);

        Assert.True(Assert.Single(result.After.Seams).Partial);
        Assert.InRange(result.After.MaxGap, 0, 0.0001f);
        Assert.Equal(2, result.Faces[0].Points[4 * a.Size + 4].Z, 4);
    }

    [Fact]
    public void NonDyadicPartialEdgesAtLargeMapOffsetsConvergeWithoutFloatCancellation()
    {
        var a = Face(1, 16384, 8192, 16400, 8208, z: 2, alpha: 30);
        var b = Face(2, 16400, 8195, 16416, 8205, power: 3, z: 4, alpha: 70);

        var result = TerrainSeams.Sew([a, b], [1, 2], new(SewAlpha: true));

        Assert.InRange(result.After.MaxGap, 0, 0.004f);
        Assert.InRange(result.After.MaxAlphaGap, 0, 0.001f);
        Assert.True(result.Validation.IsValid);
    }

    [Fact]
    public void CornersUseOneConsistentValueAcrossFourFaces()
    {
        var faces = new[]
        {
            Face(1, 0, 0, 16, 16, z: 0), Face(2, 16, 0, 32, 16, z: 2),
            Face(3, 0, 16, 16, 32, z: 4), Face(4, 16, 16, 32, 32, z: 6)
        };

        var result = TerrainSeams.Sew(faces, [1, 2, 3, 4]);

        Assert.InRange(result.After.MaxGap, 0, 0.0001f);
        Assert.Equal(3, result.Faces[0].Points[^1].Z, 4);
        Assert.Equal(3, result.Faces[1].Points[20].Z, 4);
        Assert.Equal(3, result.Faces[2].Points[4].Z, 4);
        Assert.Equal(3, result.Faces[3].Points[0].Z, 4);
    }

    [Fact]
    public void MovementCapRejectsTheWholeOperationWithoutChangingInput()
    {
        var a = Face(1, 0, 0, 16, 16);
        var b = Face(2, 16, 0, 32, 16, z: 10);

        Assert.Throws<InvalidOperationException>(() => TerrainSeams.Sew([a, b], [1, 2], new(MaxMovement: 4)));

        Assert.Equal(0, a.Points[4].Z);
        Assert.Equal(10, b.Points[0].Z);
    }

    [Fact]
    public void ValidationDetectsDegenerateAndInvertedTriangles()
    {
        var degenerate = Face(1, 0, 0, 16, 16);
        degenerate.Points[1] = degenerate.Points[0];
        var inverted = Face(2, 32, 0, 48, 16);
        inverted.Points[1] = inverted.Points[1] with { X = 28 };

        var result = TerrainSeams.Validate([degenerate, inverted]);

        Assert.True(result.DegenerateTriangles > 0);
        Assert.True(result.InvertedTriangles > 0);
        Assert.False(result.IsValid);
    }

    [Fact]
    public void SewingCannotRegressAnUnselectedNeighborSeam()
    {
        var a = Face(1, 0, 0, 16, 16);
        var b = Face(2, 16, 0, 32, 16, z: 4);
        var c = Face(3, 0, 16, 16, 32);

        Assert.Throws<InvalidOperationException>(() => TerrainSeams.Sew([a, b, c], [1, 2]));
    }

    [Fact]
    public void RegressionChecksEverySharedSampleEvenWhenTheMaximumGapDoesNotIncrease()
    {
        var a = Face(1, 0, 0, 16, 16);
        var b = Face(2, 16, 0, 32, 16, z: 4);
        var c = Face(3, 0, 16, 16, 32);
        c.Points[0].Z = 10;

        Assert.Throws<InvalidOperationException>(() => TerrainSeams.Sew([a, b, c], [1, 2]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ValidationDetectsBetweenKnotRegressionAcrossAnOldGapZeroCrossing(bool alpha)
    {
        var a = Face(1, 0, 0, 16, 16, alpha: 100);
        var b = Face(2, 16, 0, 32, 16, alpha: 100);
        if (alpha) { b.Alpha[0] = 102; b.Alpha[b.Size] = 98; }
        else { b.Points[0].Z = 2; b.Points[b.Size].Z = -2; }
        var changed = b with { Points = (Vector3[])b.Points.Clone(), Alpha = (float[])b.Alpha.Clone() };
        if (alpha) changed.Alpha[0] = 101;
        else changed.Points[0].Z = 1;

        var result = TerrainSeams.Validate([a, changed], [a, b]);

        Assert.Equal(1, result.RegressedSeams);
        Assert.False(result.IsValid);
    }

    [Fact]
    public void IndexHandlesFourThousandFacesWithoutAllPairsEdgeMatching()
    {
        const int rows = 54;
        const int columns = 76;
        var faces = Enumerable.Range(0, rows * columns).Select(i =>
            Face(i + 1, i % columns * 16, i / columns * 16, (i % columns + 1) * 16,
                (i / columns + 1) * 16)).ToArray();

        var result = TerrainSeams.Analyze(faces);

        Assert.Equal(rows * (columns - 1) + columns * (rows - 1), result.Seams.Count);
        Assert.Equal(0, result.MaxGap);
    }

    private static TerrainFace Face(int id, float x0, float y0, float x1, float y1,
        int power = 2, float z = 0, float alpha = 0)
    {
        var size = (1 << power) + 1;
        var basis = new Vector3[size * size];
        for (var row = 0; row < size; row++)
            for (var col = 0; col < size; col++)
                basis[row * size + col] = new(x0 + (x1 - x0) * col / (size - 1),
                    y0 + (y1 - y0) * row / (size - 1), 0);
        return new(id, id * 10, "nature/ground", power, basis,
            basis.Select(p => p + new Vector3(0, 0, z)).ToArray(),
            Enumerable.Repeat(alpha, basis.Length).ToArray());
    }
}
