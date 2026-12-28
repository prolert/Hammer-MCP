using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public class BrushGeometryTests
{
    [Fact]
    public void InspectIntersectsPlanesRatherThanReportingTheirSamplePoints()
    {
        var mesh = BrushGeometry.Inspect(Map(Box(10, 0, 64).Replace("(0 64 64) (64 64 64) (64 0 64)",
            "(-100 164 64) (164 164 64) (164 -100 64)")), 10);
        Assert.Equal(8, mesh.Vertices.Count);
        Assert.Equal(12, mesh.Edges.Count);
        Assert.Equal(6, mesh.Faces.Count);
        Assert.All(mesh.Faces, f => Assert.Equal(4, f.Vertices.Count));
        Assert.All(mesh.Vertices, v => Assert.True(v.Position.X is >= 0 and <= 64 &&
            v.Position.Y is >= 0 and <= 64 && v.Position.Z is >= 0 and <= 64));
        Assert.Equal(262144, mesh.Volume, 5);
    }

    [Fact]
    public void DeformMovesAWholeFaceAndRetainsIdsUvsAndUnknownMetadataVerbatim()
    {
        var text = Map(Box(10, 0, 64));
        var mesh = BrushGeometry.Inspect(text, 10);
        var moves = mesh.Vertices.Where(v => v.Position.Z == 64)
            .Select(v => new BrushVertexMove(10, v.Index, v.Position with { Z = 80 })).ToArray();
        var result = BrushGeometry.Deform(text, moves);
        var changed = BrushGeometry.Inspect(result.Text, 10);
        Assert.Equal(327680, changed.Volume, 5);
        Assert.Equal(mesh.Faces.Select(f => f.SideId), changed.Faces.Select(f => f.SideId));
        Assert.Equal(6, Count(result.Text, "\"uaxis\" \"[1 0 0 12] 0.25\""));
        Assert.Equal(6, Count(result.Text, "\"unknown_side_key\" \"keep me\""));
        Assert.Contains("// outside metadata survives exactly\ncustom\n{\n\"value\" \"x\\\"y\"\n}", result.Text);
        Assert.Contains("editor\n{\n\"color\" \"10 20 30\"\n}", result.Text);
    }

    [Fact]
    public void DeformRejectsANonplanarQuadWithoutChangingSource()
    {
        var text = Map(Box(10, 0, 64));
        var p = BrushGeometry.Inspect(text, 10).Vertices[0];
        Assert.Throws<InvalidOperationException>(() => BrushGeometry.Deform(text,
            [new(10, p.Index, p.Position with { X = 5, Y = 5, Z = 5 })]));
        Assert.Equal(262144, BrushGeometry.Inspect(text, 10).Volume, 5);
    }

    [Fact]
    public void DeformRejectsCollapsedOrInvertedBrushes()
    {
        var text = Map(Box(10, 0, 64));
        var mesh = BrushGeometry.Inspect(text, 10);
        foreach (var z in new[] { 0d, -5d })
            Assert.Throws<InvalidOperationException>(() => BrushGeometry.Deform(text,
                mesh.Vertices.Where(v => v.Position.Z == 64)
                    .Select(v => new BrushVertexMove(10, v.Index, v.Position with { Z = z })).ToArray()));
    }

    [Fact]
    public void EdgeBatchMovesBothSharedVerticesAndCanTranslateTheWholeBrush()
    {
        var text = Map(Box(10, 0, 64));
        var mesh = BrushGeometry.Inspect(text, 10);
        var edit = BrushGeometry.Deform(text, [], mesh.Edges.Select(e => new BrushEdgeMove(10, e.Index, new(3, 5, 7))).ToArray());
        var changed = BrushGeometry.Inspect(edit.Text, 10);
        Assert.Equal(new BrushGeometryPoint(3, 5, 7), changed.Vertices[0].Position);
        Assert.Equal(262144, changed.Volume, 5);
    }

    [Fact]
    public void InvalidSecondBrushRejectsTheEntireBatch()
    {
        var text = Map(Box(10, 0, 64) + Box(20, 128, 192));
        var first = BrushGeometry.Inspect(text, 10).Vertices;
        var moves = first.Select(v => new BrushVertexMove(10, v.Index, v.Position with { X = v.Position.X + 2 })).ToList();
        moves.Add(new(20, 999, new(0, 0, 0)));
        Assert.Throws<ArgumentException>(() => BrushGeometry.Deform(text, moves));
        Assert.Equal(new BrushGeometryPoint(0, 0, 0), BrushGeometry.Inspect(text, 10).Vertices[0].Position);
    }

    [Fact]
    public void SnapRoundsAllBrushVerticesOnRequestedAxes()
    {
        var text = Map(Box(10, 1, 63));
        var result = BrushGeometry.Snap(text, [new(10)], grid: 8, axes: "xz");
        var mesh = BrushGeometry.Inspect(result.Text, 10);
        Assert.Equal(new BrushGeometryPoint(0, 1, 0), mesh.Vertices[0].Position);
        Assert.Equal(new BrushGeometryPoint(64, 63, 64), mesh.Vertices[^1].Position);
    }

    [Fact]
    public void SmartSnapUsesNearestNeighborSurfaceAndLeavesNeighborUntouched()
    {
        var text = Map(Box(10, 0, 63) + Box(20, 64, 128));
        var source = BrushGeometry.Inspect(text, 10);
        // The entire right face should snap to the neighbor's x=64 support plane.
        var selection = new BrushVertexSelection(10, source.Vertices.Where(v => v.Position.X == 63).Select(v => v.Index).ToArray());
        var result = BrushGeometry.Snap(text, [selection], neighborBrushIds: [20], tolerance: 2, axes: "x");
        Assert.All(BrushGeometry.Inspect(result.Text, 10).Vertices.Where(v => v.Position.X > 0), v => Assert.Equal(64, v.Position.X));
        Assert.Contains(Box(20, 64, 128), result.Text);
    }

    [Fact]
    public void AlignProjectsSelectedVerticesOntoAnArbitraryPlane()
    {
        var text = Map(Box(10, 0, 64));
        var selection = new BrushVertexSelection(10, BrushGeometry.Inspect(text, 10).Vertices
            .Where(v => v.Position.Z == 64).Select(v => v.Index).ToArray());
        var result = BrushGeometry.Align(text, [selection], new(0, 0, 80), new(0, 0, 1));
        Assert.Equal(327680, BrushGeometry.Inspect(result.Text, 10).Volume, 5);
    }

    [Fact]
    public void SplitKeepsBothHalvesAndAllocatesUniqueIds()
    {
        var text = Map(Box(10, 0, 64));
        var result = BrushGeometry.Split(text, 10, new(32, 0, 0), new(1, 0, 0), "tools/toolsnodraw");
        Assert.Equal(2, result.Report.BrushIds.Count);
        var a = BrushGeometry.Inspect(result.Text, result.Report.BrushIds[0]);
        var b = BrushGeometry.Inspect(result.Text, result.Report.BrushIds[1]);
        Assert.Equal(131072, a.Volume, 5);
        Assert.Equal(131072, b.Volume, 5);
        Assert.Equal(10, a.BrushId);
        Assert.Empty(a.Faces.Select(f => f.SideId).Intersect(b.Faces.Select(f => f.SideId)));
        Assert.Equal(12, Count(result.Text, "\"unknown_side_key\" \"keep me\""));
        Assert.Contains("\"mapversion\" \"7\"", result.Text);
    }

    [Fact]
    public void ObliqueSplitConservesVolumeAndCreatesTriangularCaps()
    {
        var result = BrushGeometry.Split(Map(Box(10, 0, 64)), 10, new(32, 0, 0), new(1, 1, 1));
        var meshes = result.Report.BrushIds.Select(id => BrushGeometry.Inspect(result.Text, id)).ToArray();
        Assert.Equal(262144, meshes.Sum(m => m.Volume), 4);
        Assert.Contains(meshes.SelectMany(m => m.Faces), f => f.Vertices.Count == 3);
    }

    [Fact]
    public void SplitRejectsTangentPlane()
    {
        Assert.Throws<InvalidOperationException>(() => BrushGeometry.Split(Map(Box(10, 0, 64)), 10, new(64, 0, 0), new(1, 0, 0)));
    }

    [Fact]
    public void MergeAdjacentBoxesCreatesTheirExactUnion()
    {
        var result = BrushGeometry.Merge(Map(Box(10, 0, 64) + Box(20, 64, 128, 0, 64)), [10, 20]);
        var mesh = BrushGeometry.Inspect(result.Text, 10);
        Assert.Equal(524288, mesh.Volume, 4);
        Assert.Equal(6, mesh.Faces.Count);
        Assert.Single(result.Report.BrushIds);
        Assert.Throws<ArgumentException>(() => BrushGeometry.Inspect(result.Text, 20));
    }

    [Fact]
    public void MergeRejectsConcaveUnionAndSeparatedBrushes()
    {
        Assert.Throws<InvalidOperationException>(() => BrushGeometry.Merge(Map(Box(10, 0, 64) + Box(20, 64, 128)), [10, 20]));
        Assert.Throws<InvalidOperationException>(() => BrushGeometry.Merge(Map(Box(10, 0, 64) + Box(20, 65, 129, 0, 64)), [10, 20]));
        Assert.Throws<InvalidOperationException>(() => BrushGeometry.Merge(Map(Box(10, 0, 64) + Box(20, 64, 128, 32, 96)), [10, 20]));
    }

    [Fact]
    public void MergeAllowsOverlapWhenUnionIsConvex()
    {
        var result = BrushGeometry.Merge(Map(Box(10, 0, 64) + Box(20, 32, 96, 0, 64)), [10, 20]);
        Assert.Equal(393216, BrushGeometry.Inspect(result.Text, 10).Volume, 4);
    }

    [Fact]
    public void OperationsRejectDisplacementSolids()
    {
        var text = Map(Box(10, 0, 64).Replace("\"unknown_side_key\" \"keep me\"", "dispinfo\n{\n\"power\" \"2\"\n}"));
        Assert.Throws<InvalidOperationException>(() => BrushGeometry.Inspect(text, 10));
        Assert.Throws<InvalidOperationException>(() => BrushGeometry.Split(text, 10, new(32, 0, 0), new(1, 0, 0)));
    }

    [Fact]
    public void NoopReturnsOriginalTextWithoutReformatting()
    {
        var text = Map(Box(10, 0, 64));
        Assert.Equal(text, BrushGeometry.Deform(text, []).Text);
        Assert.Equal(text, BrushGeometry.Snap(text, [new(10)], grid: 8).Text);
    }

    [Fact]
    public void DuplicateIdsAndInvalidCoordinatesFailClosed()
    {
        Assert.Throws<ArgumentException>(() => BrushGeometry.Inspect(Map(Box(10, 0, 64) + Box(10, 128, 192)), 10));
        Assert.Throws<ArgumentException>(() => BrushGeometry.Deform(Map(Box(10, 0, 64)), [new(10, 0, new(double.NaN, 0, 0))]));
        Assert.Throws<ArgumentException>(() => BrushGeometry.Split(Map(Box(10, 0, 64)), 10, new(0, 0, 0), new(0, 0, 0)));
    }

    [Fact]
    public void DeformPreservesVerticesPlusOrderingCommentsAndUpdatesOnlyCornerValues()
    {
        var text = Map(Box(10, 0, 64)).Replace("\"id\" \"100\"\n", "\"id\" \"100\"\n" +
            "vertices_plus\n{\n// preserve this corner note\n\"v\" \"0 64 64\"\n\"v\" \"64 64 64\"\n\"v\" \"64 0 64\"\n\"v\" \"0 0 64\"\n}\n");
        var mesh = BrushGeometry.Inspect(text, 10);
        var edit = BrushGeometry.Deform(text, mesh.Vertices.Where(v => v.Position.Z == 64)
            .Select(v => new BrushVertexMove(10, v.Index, v.Position with { Z = 80 })).ToArray());
        Assert.Contains("vertices_plus\n{\n// preserve this corner note\n\"v\" \"0 64 80\"\n\"v\" \"64 64 80\"\n\"v\" \"64 0 80\"\n\"v\" \"0 0 80\"\n}", edit.Text);
    }

    [Fact]
    public void MergeRejectsCoplanarFacesWithDifferentUvs()
    {
        var second = Box(20, 64, 128, 0, 64).Replace("[1 0 0 12] 0.25", "[1 0 0 24] 0.25");
        Assert.Throws<InvalidOperationException>(() => BrushGeometry.Merge(Map(Box(10, 0, 64) + second), [10, 20]));
    }

    [Fact]
    public void DeformRejectsConflictingSharedEdgeTargets()
    {
        var text = Map(Box(10, 0, 64));
        Assert.Throws<ArgumentException>(() => BrushGeometry.Deform(text, [], [new(10, 0, new(1, 0, 0)), new(10, 0, new(2, 0, 0))]));
    }

    [Fact]
    public void SplitPreservesTheBrushEntityOwnerAndUnrelatedKeys()
    {
        var text = Map("") + "entity\n{\n\"id\" \"5\"\n\"classname\" \"func_detail\"\n\"custom_key\" \"untouched\"\n" + Box(10, 0, 64) + "}\n";
        var edit = BrushGeometry.Split(text, 10, new(32, 0, 0), new(1, 0, 0));
        Assert.All(edit.Report.BrushIds, id => Assert.Equal(5, BrushGeometry.Inspect(edit.Text, id).EntityId));
        Assert.Contains("\"custom_key\" \"untouched\"", edit.Text);
    }

    [Fact]
    public void MergeRejectsBrushesWithDifferentOwners()
    {
        var text = Map(Box(10, 0, 64)) + "entity\n{\n\"id\" \"5\"\n\"classname\" \"func_detail\"\n" + Box(20, 64, 128, 0, 64) + "}\n";
        Assert.Throws<InvalidOperationException>(() => BrushGeometry.Merge(text, [10, 20]));
    }

    [Fact]
    public void SplitAndMergeRestoreTheOriginalVolume()
    {
        var split = BrushGeometry.Split(Map(Box(10, 0, 64)), 10, new(32, 0, 0), new(1, 2, 3));
        // Newly generated cap UV do not affect the six original exterior planes.
        var merge = BrushGeometry.Merge(split.Text, split.Report.BrushIds);
        Assert.Equal(262144, BrushGeometry.Inspect(merge.Text, 10).Volume, 4);
    }

    [Fact]
    public void PlaneIntersectionIsAccurateAtLargeWorldCoordinates()
    {
        var text = Map(Box(10, 1000000, 1000064));
        var mesh = BrushGeometry.Inspect(text, 10);
        Assert.Equal(262144, mesh.Volume, 4);
        Assert.Equal(new BrushGeometryPoint(1000000, 1000000, 0), mesh.Vertices[0].Position);
    }

    [Fact]
    public void NumericIdsWithLeadingZeroesResolveAndCannotBypassAmbiguityChecks()
    {
        var first = Box(10, 0, 64).Replace("\"id\" \"10\"", "\"id\" \"0010\"");
        Assert.Equal(10, BrushGeometry.Inspect(Map(first), 10).BrushId);
        Assert.Throws<ArgumentException>(() => BrushGeometry.Inspect(Map(first + Box(10, 128, 192)), 10));
    }

    [Fact]
    public void DuplicateBrushIdKeysFailClosed()
    {
        var text = Map(Box(10, 0, 64).Replace("\"id\" \"10\"", "\"id\" \"10\"\n\"id\" \"10\""));
        Assert.Throws<InvalidOperationException>(() => BrushGeometry.Inspect(text, 10));
    }

    [Fact]
    public void ExcessiveVmfNestingFailsBeforeItCanExhaustTheProcessStack()
    {
        var text = Map(Box(10, 0, 64)) + string.Concat(Enumerable.Repeat("custom {\n", 300)) + string.Concat(Enumerable.Repeat("}\n", 300));
        Assert.Throws<InvalidOperationException>(() => BrushGeometry.Inspect(text, 10));
    }

    [Fact]
    public void MergeDetectsAnEnclosedHoleAndAcceptsItOnlyAfterTheHoleIsFilled()
    {
        string ring = Box(10, 0, 32, 0, 128) + Box(20, 96, 128, 0, 128) +
            Box(30, 32, 96, 0, 32) + Box(40, 32, 96, 96, 128);
        Assert.Throws<InvalidOperationException>(() => BrushGeometry.Merge(Map(ring), [10, 20, 30, 40]));
        var merged = BrushGeometry.Merge(Map(ring + Box(50, 32, 96, 32, 96)), [10, 20, 30, 40, 50]);
        Assert.Equal(1048576, BrushGeometry.Inspect(merged.Text, 10).Volume, 4);
    }

    internal static string Map(string solids) => "versioninfo\n{\n\"mapversion\" \"7\"\n}\nworld\n{\n\"id\" \"1\"\n\"classname\" \"worldspawn\"\n" + solids + "}\n// outside metadata survives exactly\ncustom\n{\n\"value\" \"x\\\"y\"\n}\n";

    internal static string Box(int id, int low, int high, int? yLow = null, int? yHigh = null)
    {
        int yl = yLow ?? low, yh = yHigh ?? high;
        string[] planes = [
            $"({low} {yh} 64) ({high} {yh} 64) ({high} {yl} 64)",
            $"({low} {yl} 0) ({high} {yl} 0) ({high} {yh} 0)",
            $"({low} {yh} 64) ({low} {yl} 64) ({low} {yl} 0)",
            $"({high} {yh} 0) ({high} {yl} 0) ({high} {yl} 64)",
            $"({high} {yh} 64) ({low} {yh} 64) ({low} {yh} 0)",
            $"({high} {yl} 0) ({low} {yl} 0) ({low} {yl} 64)"];
        return $"solid\n{{\n\"id\" \"{id}\"\n" + string.Concat(planes.Select((p, i) =>
            $"side\n{{\n\"id\" \"{id * 10 + i}\"\n\"plane\" \"{p}\"\n\"material\" \"brick/test\"\n\"uaxis\" \"[1 0 0 12] 0.25\"\n\"vaxis\" \"[0 0 -1 4] 0.5\"\n\"unknown_side_key\" \"keep me\"\n}}\n")) + "editor\n{\n\"color\" \"10 20 30\"\n}\n}\n";
    }

    private static int Count(string text, string value) => (text.Length - text.Replace(value, "").Length) / value.Length;
}
