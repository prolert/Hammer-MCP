using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public sealed class ProceduralGeometryTests
{
    private const string Empty = "versioninfo\n{\n\"mapversion\" \"1\"\n}\nworld\n{\n\"id\" \"1\"\n\"classname\" \"worldspawn\"\n}\ncameras\n{\n}\n";

    [Theory]
    [InlineData("box", "", 1)]
    [InlineData("stairs", ",\"steps\":4", 4)]
    [InlineData("arch", ",\"segments\":8", 8)]
    [InlineData("tunnel", ",\"segments\":8", 8)]
    [InlineData("pipe", ",\"segments\":8", 8)]
    [InlineData("rock", "", 1)]
    [InlineData("cliff", "", 1)]
    [InlineData("road", ",\"path\":[[0,0,16],[256,0,32],[256,256,64]],\"width\":32", 4)]
    public void ShapesProduceClosedConvexWorldBrushes(string kind, string options, int brushes)
    {
        var (text, report) = ProceduralGeometry.Generate(Empty, "[{\"kind\":\"" + kind + "\"" + options + "}]");
        var map = VmfBrushSnapshot.Parse(new StringReader(text));
        Assert.Equal(brushes, map.Brushes.Count);
        Assert.Equal(brushes, report.Brushes);
        Assert.Equal(1, report.Shapes);
        Assert.All(map.Brushes, brush =>
        {
            Assert.Null(brush.EntityId);
            Assert.DoesNotContain(brush.Faces, face => face.HasDisplacement);
            Assert.NotNull(VmfBrushBounds.FromFaces(brush.Faces));
        });
        Assert.Equal(map.Brushes.Sum(b => b.Faces.Length), report.Sides);
    }

    [Fact]
    public void BoxHasRequestedBoundsAndTopMaterialAfterYaw()
    {
        var (text, report) = ProceduralGeometry.Generate(Empty,
            "[{\"kind\":\"box\",\"origin\":[100,200,300],\"size\":[32,64,16],\"yaw\":90,\"material\":\"brick/wall\",\"topMaterial\":\"grass/top\"}]");
        Assert.Equal(new BrushPoint(36, 200, 300), report.Min);
        Assert.Equal(new BrushPoint(100, 232, 316), report.Max);
        var brush = Assert.Single(VmfBrushSnapshot.Parse(new StringReader(text)).Brushes);
        Assert.Single(brush.Faces, f => f.Material == "grass/top");
        Assert.Equal(5, brush.Faces.Count(f => f.Material == "brick/wall"));
        Assert.All(brush.Faces, face =>
        {
            Assert.Matches(@"^\[-?[0-9.]+ -?[0-9.]+ -?[0-9.]+ 0\] 0\.25$", face.UAxis!);
            Assert.Matches(@"^\[-?[0-9.]+ -?[0-9.]+ -?[0-9.]+ 0\] 0\.25$", face.VAxis!);
        });
    }

    [Fact]
    public void NewIdsAvoidAllExistingIdsAndPreserveUnrelatedTextExactly()
    {
        const string prefix = "// world { not a block\nversioninfo { \"mapversion\" \"1\" }\nworld { \"id\" \"1\" \"classname\" \"worldspawn\" ";
        const string suffix = "}\nentity { \"id\" \"900\" \"message\" \"literal } world {\" }\n";
        var (text, report) = ProceduralGeometry.Generate(prefix + suffix, "[{\"kind\":\"box\"}]");
        Assert.StartsWith(prefix, text);
        Assert.EndsWith(suffix, text);
        Assert.Equal(901, report.FirstId);
        Assert.Equal(907, report.LastId);
        var inserted = text[prefix.Length..^suffix.Length];
        Assert.Equal(Enumerable.Range(901, 7), Regex.Matches(inserted, "\\\"id\\\" \\\"([0-9]+)\\\"").Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void PipeCapsAddTwoClosedDisksAndRockIsSeeded()
    {
        var capped = ProceduralGeometry.Generate(Empty, "[{\"kind\":\"pipe\",\"segments\":8,\"capEnds\":true}]");
        Assert.Equal(10, capped.Report.Brushes);
        Assert.All(VmfBrushSnapshot.Parse(new StringReader(capped.Text)).Brushes, b => Assert.NotNull(VmfBrushBounds.FromFaces(b.Faces)));
        var one = ProceduralGeometry.Generate(Empty, "[{\"kind\":\"rock\",\"seed\":17}]");
        var two = ProceduralGeometry.Generate(Empty, "[{\"kind\":\"rock\",\"seed\":17}]");
        var three = ProceduralGeometry.Generate(Empty, "[{\"kind\":\"rock\",\"seed\":18}]");
        Assert.Equal(one.Text, two.Text);
        Assert.NotEqual(one.Text, three.Text);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("[{\"kind\":\"unknown\"}]")]
    [InlineData("[{\"kind\":\"box\",\"size\":[0,1,1]}]")]
    [InlineData("[{\"kind\":\"box\",\"origin\":[1,2]}]")]
    [InlineData("[{\"kind\":\"box\",\"materail\":\"typo\"}]")]
    [InlineData("[{\"kind\":\"box\",\"material\":\"x\\\" injected\"}]")]
    [InlineData("[{\"kind\":\"arch\",\"innerRadius\":64,\"radius\":64}]")]
    [InlineData("[{\"kind\":\"pipe\",\"segments\":200}]")]
    [InlineData("[{\"kind\":\"stairs\",\"steps\":0}]")]
    [InlineData("[{\"kind\":\"road\",\"path\":[[0,0,0],[0,0,128]]}]")]
    [InlineData("[{\"kind\":\"road\",\"path\":[[0,0,0],[128,0,0],[0,0,0]]}]")]
    [InlineData("[{\"kind\":\"rock\",\"roughness\":1}]")]
    public void InvalidShapesCannotProduceAnOutput(string json) =>
        Assert.ThrowsAny<ArgumentException>(() => ProceduralGeometry.Generate(Empty, json));

    [Fact]
    public void BoundsBrushBudgetAndVmfStructureAreValidatedBeforeInsertion()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ProceduralGeometry.Generate(Empty, "[{\"kind\":\"box\",\"origin\":[16380,0,0]}]"));
        Assert.Throws<ArgumentOutOfRangeException>(() => ProceduralGeometry.Generate(Empty, "[{\"kind\":\"stairs\",\"steps\":4}]", maxBrushes: 3));
        Assert.Throws<InvalidDataException>(() => ProceduralGeometry.Generate("world {", "[{\"kind\":\"box\"}]"));
        Assert.Throws<InvalidDataException>(() => ProceduralGeometry.Generate("world {} world {}", "[{\"kind\":\"box\"}]"));
        Assert.Throws<InvalidDataException>(() => ProceduralGeometry.Generate("entity {}", "[{\"kind\":\"box\"}]"));
        Assert.Throws<InvalidDataException>(() => ProceduralGeometry.Generate("world { \"id\" \"2147483647\" }", "[{\"kind\":\"box\"}]"));
    }

    [Fact]
    public void RoadSegmentsShareMiterCornersAndKeepTheirHeight()
    {
        var (text, report) = ProceduralGeometry.Generate(Empty,
            "[{\"kind\":\"road\",\"path\":[[0,0,16],[256,0,32],[256,256,64]],\"width\":32,\"thickness\":8}]");
        Assert.Equal(new BrushPoint(0, -16, 8), report.Min);
        Assert.Equal(new BrushPoint(272, 256, 64), report.Max);
        var brushes = VmfBrushSnapshot.Parse(new StringReader(text)).Brushes;
        var points = brushes.SelectMany(b => b.Faces).SelectMany(f => Regex.Matches(f.Plane, @"\(([^)]+)\)")
            .Select(m => VmfEntities.ParseVector(m.Groups[1].Value)!.Value)).ToArray();
        Assert.Contains(new Vector3(240, 16, 32), points);
        Assert.Contains(new Vector3(272, -16, 32), points);
    }

    [Theory]
    [InlineData("arch", 3)]
    [InlineData("arch", 64)]
    [InlineData("tunnel", 3)]
    [InlineData("tunnel", 64)]
    [InlineData("pipe", 3)]
    [InlineData("pipe", 64)]
    public void RotatedRingEndpointsStayWithinClosedPlaneBounds(string kind, int segments)
    {
        var (text, report) = ProceduralGeometry.Generate(Empty,
            FormattableString.Invariant($"[{{\"kind\":\"{kind}\",\"segments\":{segments},\"origin\":[1000,-1000,256],\"yaw\":37,\"radius\":192,\"innerRadius\":160}}]"));
        Assert.Equal(segments, report.Brushes);
        Assert.All(VmfBrushSnapshot.Parse(new StringReader(text)).Brushes, brush =>
        {
            var bounds = VmfBrushBounds.FromFaces(brush.Faces);
            Assert.NotNull(bounds);
            Assert.InRange(bounds.Value.Min.X, report.Min.X - 0.01, report.Max.X + 0.01);
            Assert.InRange(bounds.Value.Max.Y, report.Min.Y - 0.01, report.Max.Y + 0.01);
        });
    }

    [Fact]
    public void MixedPackageUsesUniqueIdsAndKeepsCrlf()
    {
        var (text, report) = ProceduralGeometry.Generate(Empty.Replace("\n", "\r\n"),
            "[{\"kind\":\"box\"},{\"kind\":\"stairs\",\"steps\":3,\"origin\":[256,0,0]},{\"kind\":\"rock\",\"origin\":[512,0,0]}]");
        Assert.Equal(3, report.Shapes);
        Assert.Equal(5, report.Brushes);
        Assert.DoesNotContain("\n", text.Replace("\r\n", ""));
        var ids = Regex.Matches(text, "\\\"id\\\" \\\"([0-9]+)\\\"").Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToArray();
        Assert.Equal(ids.Length, ids.Distinct().Count());
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[null]")]
    [InlineData("[{\"kind\":null}]")]
    [InlineData("[{\"kind\":\"pipe\",\"capEnds\":true,\"thickness\":64}]")]
    [InlineData("[{\"kind\":\"arch\",\"capEnds\":true}]")]
    [InlineData("[{\"kind\":\"arch\",\"sweepAngle\":0}]")]
    [InlineData("[{\"kind\":\"road\",\"width\":512,\"path\":[[0,0,0],[32,0,0],[32,32,0]]}]")]
    public void InvalidNullCapsAndFoldedRoadsAreRejected(string json) =>
        Assert.ThrowsAny<ArgumentException>(() => ProceduralGeometry.Generate(Empty, json));

    [Fact]
    public void ScannerDoesNotTreatQuotedBracesOrEscapedQuotesAsStructure()
    {
        const string prefix = "\uFEFFworld { \"id\" \"4\" \"classname\" \"worldspawn\" \"message\" \"escaped \\\" } \\\" slash \\\\ \" ";
        const string suffix = "} // { fake block\n";
        var (text, report) = ProceduralGeometry.Generate(prefix + suffix, "[{\"kind\":\"box\"}]");
        Assert.StartsWith(prefix, text);
        Assert.EndsWith(suffix, text);
        Assert.Equal(5, report.FirstId);
    }
}
