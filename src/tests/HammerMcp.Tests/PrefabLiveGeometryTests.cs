using System.Numerics;
using System.Text;
using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public sealed class PrefabLiveGeometryTests
{
    [Fact]
    public void LiveSelectionCopiesOnlyRequestedWorldBrushesWithAnchorAndTextureLock()
    {
        var fixture = PrefabVmf.Export(PrefabVmfTests.Map(PrefabVmfTests.Box(10) + PrefabVmfTests.Box(20)), [10,20], Vector3.Zero).Text;
        var snapshot = VmfBrushSnapshot.Parse(new StringReader(fixture));
        var source = snapshot.Brushes.ToDictionary(b => b.Id);
        var originalFace = source[10].Faces[0];
        var prepared = PrefabLiveGeometry.FromLive(source, [10], new(10,20,30), new(100,200,300));
        var brush = Assert.Single(prepared.Solids);
        var bounds = VmfBrushBounds.FromFaces(brush.Faces)!.Value;
        Assert.Equal(new BrushPoint(90,180,270), bounds.Min);
        Assert.Equal(new BrushPoint(154,244,334), bounds.Max);
        Assert.Equal("[1 0 0 -180] 0.5", brush.Faces[0].UAxis);
        Assert.Equal("[0 -1 0 720] 0.25", brush.Faces[0].VAxis);
        Assert.Equal([10], prepared.Report.SourceBrushIds);
        Assert.Equal(new BrushPoint(90,180,270), prepared.Report.Translation);
        Assert.Equal(originalFace, source[10].Faces[0]);
        Assert.NotSame(source[10].Faces, brush.Faces);
    }

    [Fact]
    public void FragmentIdsCannotCollideWithWorldIdAndEachOther()
    {
        var ordinary = Read();
        var lowId = ordinary with { Id = 1 };
        var prepared = PrefabLiveGeometry.FromLive(new Dictionary<int,VmfBrush> { [1] = lowId }, [1], Vector3.Zero, Vector3.Zero);
        var fragment = WorkshopPlan.Fragment(prepared.Solids);
        Assert.Single(VmfBrushSnapshot.Parse(new StringReader(fragment)).Brushes);
        Assert.Equal(1, prepared.Report.SourceBrushIds[0]);
        Assert.NotEqual(1, prepared.Solids[0].Id);
    }

    [Fact]
    public void FilePrefabCreatesOnlyBrushGeometryAndValidatesItsSource()
    {
        var file = PrefabVmf.Export(PrefabVmfTests.Map(PrefabVmfTests.Box(10)), [10], Vector3.Zero).Text;
        var prepared = PrefabLiveGeometry.FromVmf(file, Vector3.Zero, new(3,5,7));
        var bounds = VmfBrushBounds.FromFaces(Assert.Single(prepared.Solids).Faces)!.Value;
        Assert.Equal(new BrushPoint(3,5,7), bounds.Min);
        Assert.Equal([10], prepared.Report.SourceBrushIds);
    }

    [Theory]
    [InlineData("entity")]
    [InlineData("group")]
    [InlineData("visgroup")]
    [InlineData("membership")]
    [InlineData("displacement")]
    [InlineData("unknown-container")]
    [InlineData("world-setting")]
    public void FileEntitiesGroupsAndUnsupportedGeometryAreExplicitlyRefused(string kind)
    {
        string text = PrefabVmfTests.Map(PrefabVmfTests.Box(10));
        text = kind switch {
            "entity" => text + PrefabVmfTests.Entity(30,"relay"),
            "group" => text.Replace("\"classname\" \"worldspawn\"", "\"classname\" \"worldspawn\" group { \"id\" \"500\" }"),
            "visgroup" => text + "visgroups { visgroup { \"name\" \"Detail\" \"visgroupid\" \"1\" } }",
            "membership" => text.Replace("solid {", "solid { editor { \"groupid\" \"500\" }"),
            "displacement" => text.Replace("\"material\" \"tools/toolsnodraw\"", "\"material\" \"tools/toolsnodraw\" dispinfo { \"power\" \"2\" }"),
            "unknown-container" => text + "custom { " + PrefabVmfTests.Box(20) + " }",
            _ => text.Replace("\"classname\" \"worldspawn\"", "\"classname\" \"worldspawn\" \"skyname\" \"sky_day\"")
        };
        Assert.Throws<InvalidDataException>(() => PrefabLiveGeometry.FromVmf(text, Vector3.Zero, Vector3.Zero));
    }

    [Fact]
    public void HiddenOwnedOrDisplacementLiveBrushesCannotBeFlattenedAccidentally()
    {
        var ordinary = Read();
        foreach (var brush in new[] {
            ordinary with { Hidden = true }, ordinary with { EntityId = 50 }, ordinary with { ClassName = "func_detail" },
            ordinary with { Faces = ordinary.Faces.Select(f => f with { HasDisplacement = true }).ToArray() }
        })
            Assert.Throws<InvalidDataException>(() => PrefabLiveGeometry.FromLive(new Dictionary<int,VmfBrush> { [10] = brush }, [10], Vector3.Zero, Vector3.Zero));
    }

    [Fact]
    public void SelectionAndNativeCoordinateLimitsFailWithoutPartialResults()
    {
        var source = new Dictionary<int,VmfBrush> { [10] = Read() };
        Assert.Throws<ArgumentException>(() => PrefabLiveGeometry.FromLive(source, [], Vector3.Zero, Vector3.Zero));
        Assert.Throws<ArgumentException>(() => PrefabLiveGeometry.FromLive(source, [10,10], Vector3.Zero, Vector3.Zero));
        Assert.Throws<InvalidDataException>(() => PrefabLiveGeometry.FromLive(source, [10,20], Vector3.Zero, Vector3.Zero));
        Assert.Throws<ArgumentException>(() => PrefabLiveGeometry.FromLive(source, [10], new(float.NaN,0,0), Vector3.Zero));
        Assert.Throws<InvalidDataException>(() => PrefabLiveGeometry.FromLive(source, [10], Vector3.Zero, new(65536,0,0)));
        Assert.Throws<InvalidDataException>(() => PrefabLiveGeometry.FromVmf(PrefabVmfTests.Map(), Vector3.Zero, Vector3.Zero));
    }

    [Fact]
    public void NativeStringAndTextureAxisRestrictionsAreValidatedBeforeDispatch()
    {
        var ordinary = Read();
        foreach (var face in new[] {
            ordinary.Faces[0] with { Material = "bad\"material" }, ordinary.Faces[0] with { Material = "unicode_é" },
            ordinary.Faces[0] with { UAxis = null }, ordinary.Faces[0] with { UAxis = "[1 0 0 0] 0" }
        })
        {
            var faces = ordinary.Faces.ToArray(); faces[0] = face;
            var source = new Dictionary<int,VmfBrush> { [10] = ordinary with { Faces = faces } };
            Assert.Throws<InvalidDataException>(() => PrefabLiveGeometry.FromLive(source, [10], Vector3.Zero, Vector3.Zero));
        }
    }

    [Fact]
    public void FileHashIsReturnedForPreviewAndRequiredForCommit()
    {
        var bytes = Encoding.ASCII.GetBytes("abc");
        const string expected = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
        Assert.Equal(expected, PrefabLiveGeometry.VerifyFileHash(bytes, null, requireHash:false));
        Assert.Equal(expected, PrefabLiveGeometry.VerifyFileHash(bytes, expected.ToUpperInvariant(), requireHash:true));
        Assert.Throws<ArgumentException>(() => PrefabLiveGeometry.VerifyFileHash(bytes, null, requireHash:true));
        Assert.Throws<ArgumentException>(() => PrefabLiveGeometry.VerifyFileHash(bytes, "invalid", requireHash:false));
        Assert.Throws<InvalidDataException>(() => PrefabLiveGeometry.VerifyFileHash(Encoding.ASCII.GetBytes("abd"), expected, requireHash:true));
    }

    private static VmfBrush Read() => Assert.Single(VmfBrushSnapshot.Parse(new StringReader(
        PrefabVmf.Export(PrefabVmfTests.Map(PrefabVmfTests.Box(10)), [10], Vector3.Zero).Text)).Brushes);
}
