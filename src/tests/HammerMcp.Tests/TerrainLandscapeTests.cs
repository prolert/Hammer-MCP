using System.Numerics;
using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public class TerrainLandscapeTests
{
    private static readonly TerrainBrush Brush = new(new(8, 8, 0), 100, Falloff: "constant", PreserveBorders: true, MaxMove: 100);

    [Fact]
    public void RoadInterpolatesPolylineHeightWidthTransitionAndBankWithoutChangingInput()
    {
        var face = Face(1);
        var result = TerrainLandscape.FitRoad([face], [new(0, 8, 2), new(16, 8, 6)], 4, 4, Brush);
        Assert.Equal(4, result.Faces[0].Points[12].Z, 4);
        Assert.Equal(2, result.Faces[0].Points[7].Z, 4);
        Assert.Equal(0, result.Faces[0].Points[2].Z);
        Assert.All(face.Points, p => Assert.Equal(0, p.Z));
        var banked = TerrainLandscape.FitRoad([face], [new(0, 8, 4), new(16, 8, 4)], 16, 0,
            Brush, bankDegrees: 45);
        Assert.Equal(8, banked.Faces[0].Points[17].Z, 3);
        Assert.Equal(0, banked.Faces[0].Points[7].Z, 3);
    }

    [Fact]
    public void PropFitsActualTrianglesInBothDirectionsAndReportsMisses()
    {
        var face = Face(1);
        Vector3[] triangles = [new(0, 0, 5), new(16, 0, 5), new(16, 16, 5), new(0, 0, 5), new(16, 16, 5), new(0, 16, 5)];
        var result = TerrainLandscape.FitProp([face], triangles, Brush, offset: -1);
        Assert.Equal(4, result.Faces[0].Points[12].Z, 4);
        Assert.Equal(0, result.MissedVertices);
        var down = TerrainLandscape.FitProp([face], triangles, Brush, ray: "down");
        Assert.Equal(9, down.MissedVertices);
        Assert.Empty(down.Deltas);
        Assert.Throws<InvalidDataException>(() => TerrainLandscape.FitProp([face], triangles, Brush, ray: "down", requireAll: true));
    }

    [Fact]
    public void ErosionIsDeterministicConservesDiscreteHeightAndKeepsProtectedBorders()
    {
        var face = Face(1); face.Points[12].Z = 20;
        var a = TerrainLandscape.Erode([face], Brush, iterations: 4, talusDegrees: 0);
        var b = TerrainLandscape.Erode([face], Brush, iterations: 4, talusDegrees: 0);
        Assert.Equal(a.Faces[0].Points, b.Faces[0].Points);
        Assert.InRange(a.Faces[0].Points[12].Z, 0, 19.99f);
        Assert.Equal(20, a.Faces[0].Points.Sum(p => p.Z), 3);
        Assert.Equal(0, a.Faces[0].Points[0].Z);
        Assert.Equal(20, face.Points[12].Z);
    }

    [Fact]
    public void BlendUsesHeightSlopeAndEnvironmentAndChangesOnlyAlpha()
    {
        var face = Face(1);
        var height = TerrainLandscape.AutoBlend([face], Brush, heightMin: -10, heightMax: 10, slopeWeight: 0, heightWeight: 1);
        Assert.Equal(127.5f, height.Faces[0].Alpha[12], 3);
        var environment = TerrainLandscape.AutoBlend([face], Brush, slopeWeight: 0,
            environmentPoints: [new(8, 8, 0)], environmentRadius: 4, environmentWeight: 1);
        Assert.Equal(255, environment.Faces[0].Alpha[12]);
        Assert.Equal(0, environment.Faces[0].Alpha[7]);
        Assert.Equal(face.Points, environment.Faces[0].Points);
        var sloped = face with { Points = face.Points.Select(p => p with { Z = p.X }).ToArray() };
        var slope = TerrainLandscape.AutoBlend([sloped], Brush, slopeMin: 0, slopeMax: 90);
        Assert.Equal(127.5f, slope.Faces[0].Alpha[12], 2);
    }

    [Fact]
    public void ContinuousSmoothSharesInteriorSeamNeighborhoodAndProtectsExternalBoundary()
    {
        var a = Face(1); var b = Face(2, 16);
        a.Points[14].Z = b.Points[10].Z = 8;
        var result = TerrainLandscape.ContinuousSmooth([a, b], Brush with { Center = new(16, 8, 0) }, iterations: 2);
        Assert.InRange(TerrainSeams.Analyze(result.Faces).MaxGap, 0, .001f);
        Assert.InRange(result.Faces[0].Points[14].Z, 0, 7.99f);
        Assert.Equal(a.Points[0], result.Faces[0].Points[0]);
        Assert.Equal(b.Points[4], result.Faces[1].Points[4]);
    }

    [Fact]
    public void ContinuousSmoothKeepsDifferentPowerSeamsSewn()
    {
        var a = Face(1);
        var grid = Enumerable.Range(0, 81).Select(i => new Vector3(16 + i % 9 * 2, i / 9 * 2, 0)).ToArray();
        var b = new TerrainFace(2, 20, "nature/ground", 3, grid, (Vector3[])grid.Clone(), new float[81]);
        a.Points[13].Z = 10;
        b.Points[37].Z = 6;
        var result = TerrainLandscape.ContinuousSmooth([a, b], Brush with { Center = new(16, 8, 0) }, iterations: 3);
        Assert.InRange(TerrainSeams.Analyze(result.Faces).MaxGap, 0, .001f);
        Assert.Equal(a.Points[0], result.Faces[0].Points[0]);
        Assert.Equal(b.Points[8], result.Faces[1].Points[8]);
    }

    [Fact]
    public void InvalidParametersAndTotalMovementCapRejectAtomically()
    {
        var face = Face(1);
        Assert.Throws<InvalidDataException>(() => TerrainLandscape.FitRoad([face], [new(0, 8, 20), new(16, 8, 20)], 16, 0, Brush with { MaxMove = 1 }));
        Assert.Throws<InvalidDataException>(() => TerrainLandscape.Erode([face], Brush, iterations: 129));
        Assert.Throws<InvalidDataException>(() => TerrainLandscape.AutoBlend([face], Brush, slopeWeight: 0));
        Assert.Throws<InvalidDataException>(() => TerrainLandscape.FitRoad([face], [Vector3.Zero, Vector3.UnitZ], 4, 1, Brush));
        Assert.All(face.Points, p => Assert.Equal(0, p.Z));
    }

    private static TerrainFace Face(int id, float x = 0)
    {
        var grid = Enumerable.Range(0, 25).Select(i => new Vector3(x + i % 5 * 4, i / 5 * 4, 0)).ToArray();
        return new(id, id * 10, "nature/ground", 2, grid, (Vector3[])grid.Clone(), new float[25]);
    }
}
