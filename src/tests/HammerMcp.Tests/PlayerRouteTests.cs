using System.Numerics;
using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public class PlayerRouteTests
{
    [Fact]
    public void FlatSupportedRouteHasNoObstructions()
    {
        var result = Route(Map(Box(1, -128, -128, -32, 256, 128, 0)), [new(0, 0, 0), new(128, 0, 0)]);
        Assert.True(result.IsValid);
        Assert.All(result.Samples, s => Assert.True(s.Supported));
        Assert.All(result.Samples, s => Assert.InRange(s.Feet.Z, 0, .1f));
    }

    [Fact]
    public void SweptPlayerHullFindsThinClipBetweenSamples()
    {
        var map = Map(Box(1, -128, -128, -32, 256, 128, 0) + Box(2, 63, -128, 0, 64, 128, 100, "tools/toolsplayerclip"));
        var result = Route(map, [new(0, 0, 0), new(128, 0, 0)], new(SampleSpacing: 64));
        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, i => i.Code == "collision" && i.PlayerClip && i.SolidId == 2);
        Assert.True(Route(map, [new(0, 0, 0), new(128, 0, 0)], new(IncludePlayerClip: false)).IsValid);
    }

    [Fact]
    public void HullHeightControlsClearanceUnderCeiling()
    {
        var map = Map(Box(1, -128, -128, -32, 256, 128, 0) + Box(2, 32, -128, 60, 96, 128, 80));
        Assert.False(Route(map, [new(0, 0, 0), new(128, 0, 0)]).IsValid);
        Assert.True(Route(map, [new(0, 0, 0), new(128, 0, 0)], new(Height: 48, EyeHeight: 40)).IsValid);
    }

    [Fact]
    public void WalkingAcrossGapReportsMissingSupport()
    {
        var map = Map(Box(1, -128, -128, -32, 16, 128, 0) + Box(2, 96, -128, -32, 256, 128, 0));
        var result = Route(map, [new(-16, 0, 0), new(112, 0, 0)]);
        Assert.Contains(result.Issues, i => i.Code == "unsupported");
    }

    [Fact]
    public void BallisticJumpCrossesGapButRejectsUnreachableLanding()
    {
        var map = Map(Box(1, -128, -128, -32, 16, 128, 0) + Box(2, 96, -128, -32, 512, 128, 0));
        var result = Route(map, [new(-16, 0, 0), new(112, 0, 0)], jumpSegments: [0]);
        Assert.True(result.IsValid);
        Assert.InRange(result.Samples.Max(s => s.Feet.Z), 44, 46);
        Assert.Contains(Route(map, [new(-16, 0, 0), new(400, 0, 0)], jumpSegments: [0]).Issues, i => i.Code == "jump_unreachable");
    }

    [Fact]
    public void JumpReportsCeilingCollision()
    {
        var map = Map(Box(1, -128, -128, -32, 512, 128, 0) + Box(2, 0, -128, 90, 128, 128, 110));
        Assert.Contains(Route(map, [new(-16, 0, 0), new(112, 0, 0)], jumpSegments: [0]).Issues, i => i.Code == "collision");
    }

    [Fact]
    public void VisibilityUsesEyePositionAndIgnoresPlayerClip()
    {
        var map = Map(Box(1, -128, -128, -32, 256, 128, 0) + Box(2, 48, -128, 0, 52, 128, 128, "tools/toolsplayerclip"));
        var visible = Route(map, [new(0, 0, 0), new(16, 0, 0)], visibilityTargets: [new(100, 0, 64)]);
        Assert.All(visible.Visibility, v => Assert.True(v.Visible));
        var blocked = Map(Box(1, -128, -128, -32, 256, 128, 0) + Box(2, 48, -128, 0, 52, 128, 128));
        Assert.All(Route(blocked, [new(0, 0, 0), new(16, 0, 0)], visibilityTargets: [new(100, 0, 64)]).Visibility, v => Assert.False(v.Visible));
    }

    [Fact]
    public void ClipValidationIdentifiesBlockingClipAndRejectsBadParameters()
    {
        var map = Map(Box(1, -128, -128, -32, 256, 128, 0) + Box(2, 63, -128, 0, 64, 128, 100, "tools/toolsplayerclip"));
        var result = PlayerRoute.ValidateClip(map, [new(0, 0, 0), new(128, 0, 0)], cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1, result.ClipSolids);
        Assert.False(result.IsValid);
        Assert.Throws<ArgumentOutOfRangeException>(() => Route(map, [new(0, 0, 0), new(1, 0, 0)], new(Gravity: 0)));
        Assert.Throws<ArgumentException>(() => Route(map, [new(0, 0, 0)]));
    }

    [Fact]
    public void ActualSlopedBrushSupportReportsItsInclination()
    {
        var solid = Box(1, -128, -128, -128, 256, 128, 128).Replace("(-128 128 128) (256 128 128) (256 -128 128)", "(-128 128 -64) (256 128 128) (256 -128 128)", StringComparison.Ordinal);
        var result = Route(Map(solid), [new(0, 0, 0), new(128, 0, 64)], new(MaxSlopeDegrees: 20));
        Assert.Contains(result.Issues, i => i.Code == "steep_slope");
        Assert.All(result.Samples, s => Assert.InRange(s.SlopeDegrees!.Value, 26, 27));
    }

    [Fact]
    public void DisplacementSupportUsesFinalTrianglesInsteadOfItsBaseBrush()
    {
        var solid = Box(1, -128, -128, -32, 256, 128, 0);
        var rows = string.Concat(Enumerable.Range(0, 5).Select(r => $"\"row{r}\" \"0 0 1 0 0 1 0 0 1 0 0 1 0 0 1\"\n"));
        var distances = string.Concat(Enumerable.Range(0, 5).Select(r => $"\"row{r}\" \"20 20 20 20 20\"\n"));
        var displacement = "dispinfo\n{\n\"power\" \"2\"\n\"startposition\" \"[-128 -128 0]\"\nnormals\n{\n" + rows + "}\ndistances\n{\n" + distances + "}\n}\n";
        solid = solid.Replace("\"material\" \"dev/dev_measuregeneric01\"", displacement + "\"material\" \"dev/dev_measuregeneric01\"", StringComparison.Ordinal);
        // Only the top face has displacement; the other five sides keep ordinary brush metadata.
        var first = solid.IndexOf(displacement, StringComparison.Ordinal) + displacement.Length;
        solid = solid[..first] + solid[first..].Replace(displacement, "", StringComparison.Ordinal);
        var result = Route(Map(solid), [new(0, 0, 20), new(128, 0, 20)]);
        Assert.True(result.IsValid);
        Assert.All(result.Samples, s => Assert.InRange(s.Feet.Z, 19.99f, 20.01f));
        Assert.Contains(Route(Map(solid), [new(0, 0, 0), new(128, 0, 0)]).Issues, i => i.Code == "unsupported" || i.Code == "collision");
    }

    [Fact]
    public void StepHeightAllowsSmallRiserAndRefusesTallWall()
    {
        var floor = Box(1, -128, -128, -32, 256, 128, 0);
        Assert.True(Route(Map(floor + Box(2, 48, -128, 0, 128, 128, 12)), [new(0, 0, 0), new(160, 0, 0)]).IsValid);
        Assert.False(Route(Map(floor + Box(2, 48, -128, 0, 128, 128, 40)), [new(0, 0, 0), new(160, 0, 0)]).IsValid);
    }

    private static PlayerRouteResult Route(MapPicking map, IReadOnlyList<Vector3> points, PlayerRouteOptions? options = null, IReadOnlyCollection<int>? jumpSegments = null, IReadOnlyList<Vector3>? visibilityTargets = null) => PlayerRoute.Analyze(map, points, options, jumpSegments, visibilityTargets, TestContext.Current.CancellationToken);
    private static MapPicking Map(string solids) => MapPicking.Create(VmfBrushSnapshot.Parse(new StringReader("versioninfo\n{\n\"mapversion\" \"1\"\n}\nworld\n{\n\"id\" \"999\"\n\"classname\" \"worldspawn\"\n" + solids + "}\n")));
    private static string Box(int id, int x, int y, int z, int X, int Y, int Z, string material = "dev/dev_measuregeneric01")
    {
        string[] planes = [$"({x} {Y} {Z}) ({X} {Y} {Z}) ({X} {y} {Z})", $"({x} {y} {z}) ({X} {y} {z}) ({X} {Y} {z})", $"({x} {Y} {Z}) ({x} {y} {Z}) ({x} {y} {z})", $"({X} {Y} {z}) ({X} {y} {z}) ({X} {y} {Z})", $"({X} {Y} {Z}) ({x} {Y} {Z}) ({x} {Y} {z})", $"({X} {y} {z}) ({x} {y} {z}) ({x} {y} {Z})"];
        return $"solid\n{{\n\"id\" \"{id}\"\n" + string.Concat(planes.Select((p, i) => $"side\n{{\n\"id\" \"{id * 10 + i}\"\n\"plane\" \"{p}\"\n\"material\" \"{material}\"\n}}\n")) + "}\n";
    }
}
