using System.Numerics;
using HammerMcp.Core.Assets;
using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public sealed class ModelCollisionTests
{
    private const string Source = "versioninfo\n{\n\"mapversion\" \"1\"\n}\nworld\n{\n\"id\" \"1\"\n\"classname\" \"worldspawn\"\n}\n";
    private static Vector3[] Box(float x0, float x1, float z0 = 0, float z1 = 8) =>
        PlacementGeometry.Box(new(x0, 0, z0), new(x1, 8, z1));

    // A single enclosing AABB would falsely fill the gap between physical pieces.
    [Fact]
    public void SlicesOfRotatedBoxHaveNoSpuriousEdgesFromInterpolation()
    {
        foreach (int angle in new[] { 5, 15, 30, 45, 70, 135 })
        {
            var matrix = Matrix4x4.CreateRotationZ(angle * MathF.PI / 180) * Matrix4x4.CreateTranslation(430, 224, 80);
            var triangles = Box(0, 8).Select(p => Vector3.Transform(p, matrix)).ToArray();
            var body = new ModelCollisionBody(1, "physics", [triangles], true);
            var result = ModelCollisionClips.Generate(Source, [body], sliceHeight: 3);
            Assert.Equal(3, result.BrushIds.Count);
            Assert.All(result.Prisms, prism => Assert.Equal(4, prism.Vertices));
            foreach (int id in result.BrushIds)
                Assert.Equal(6, BrushGeometry.Inspect(result.Text, id).Faces.Count);
        }
    }

    [Fact]
    public void PhysicsPointsAndRaysKeepGapsBetweenConvexPieces()
    {
        var body = new ModelCollisionBody(10, "physics", [Box(0, 8), Box(24, 32)], true);
        Assert.True(ModelCollisionGeometry.Point(body, new(4, 4, 4)).Inside);
        Assert.False(ModelCollisionGeometry.Point(body, new(16, 4, 4)).Inside);
        Assert.Equal(8, ModelCollisionGeometry.Point(body, new(16, 4, 4)).SurfaceDistance, 3);
        var hit = ModelCollisionGeometry.Ray(body, new(16, 4, 4), new(10, 0, 0), 100);
        Assert.True(hit.Hit);
        Assert.Equal(8, hit.Distance);
        Assert.Equal(16, hit.ExitDistance);
        Assert.False(ModelCollisionGeometry.Ray(body, new(16, 4, 4), Vector3.UnitZ, 100).Hit);
    }

    // Overlapping pieces are a union: an internal face is not the body's exit.
    [Fact]
    public void RayFromInsideMergesOverlappingPieceIntervals()
    {
        var body = new ModelCollisionBody(10, "physics", [Box(0, 8), Box(4, 16)], true);
        var hit = ModelCollisionGeometry.Ray(body, new(2, 4, 4), Vector3.UnitX, 100);
        Assert.True(hit.StartInside);
        Assert.Equal(0, hit.Distance);
        Assert.Equal(14, hit.ExitDistance);
        Assert.Throws<InvalidDataException>(() => ModelCollisionGeometry.Ray(body, Vector3.Zero, Vector3.Zero, 100));
    }

    // A render triangle cannot provide evidence for volume containment.
    [Fact]
    public void OpenMeshHasExactSurfaceHitsButUnknownInterior()
    {
        var body = new ModelCollisionBody(1, "mesh", [[new(0, 0, 0), new(8, 0, 0), new(0, 8, 0)]], false);
        Assert.Null(ModelCollisionGeometry.Point(body, new(1, 1, -1)).Inside);
        Assert.Equal("surface", ModelCollisionGeometry.Point(body, new(1, 1, 0)).Status);
        Assert.Equal(5, ModelCollisionGeometry.Ray(body, new(1, 1, 5), -Vector3.UnitZ, 10).Distance);
        Assert.False(ModelCollisionGeometry.Ray(body, new(7, 7, 5), -Vector3.UnitZ, 10).Hit);
    }

    [Fact]
    public void ClosedRenderMeshUsesParityInsteadOfConvexHullContainment()
    {
        var body = new ModelCollisionBody(1, "mesh", [Box(0, 8)], false);
        Assert.True(ModelCollisionGeometry.Point(body, new(4, 4, 4)).Inside);
        Assert.False(ModelCollisionGeometry.Point(body, new(9, 4, 4)).Inside);
    }

    // Slicing must intersect triangles at slab planes; using the full cloud bloats every level.
    [Fact]
    public void AutoclipSlicesRealTaperedContourAndAllocatesFreshIds()
    {
        Vector3[] cone = [new(-8, -8, 0), new(8, -8, 0), new(0, 0, 16),
            new(8, -8, 0), new(8, 8, 0), new(0, 0, 16),
            new(8, 8, 0), new(-8, 8, 0), new(0, 0, 16),
            new(-8, 8, 0), new(-8, -8, 0), new(0, 0, 16),
            new(-8, -8, 0), new(-8, 8, 0), new(8, 8, 0),
            new(-8, -8, 0), new(8, 8, 0), new(8, -8, 0)];
        var body = new ModelCollisionBody(10, "physics", [cone], true);
        var result = ModelCollisionClips.Generate(Source, [body], sliceHeight: 8);
        Assert.Equal(2, result.BrushIds.Count);
        var brushes = VmfBrushSnapshot.Parse(new StringReader(result.Text)).Brushes;
        var upper = brushes.Single(b => b.PlanePointMin.Z > 7);
        Assert.Equal(-4, upper.PlanePointMin.X, 3);
        Assert.Equal(4, upper.PlanePointMax.X, 3);
        Assert.All(brushes, b => Assert.All(b.Faces, f => Assert.Equal("TOOLS/TOOLSPLAYERCLIP", f.Material)));
        Assert.Equal(brushes.Sum(b => b.Faces.Length + 1), brushes.SelectMany(b => b.Faces.Select(f => f.Id).Append(b.Id)).Distinct().Count());
        Assert.All(result.BrushIds, id => Assert.True(id > 1));
    }

    [Fact]
    public void AutoclipPreservesDisconnectedPartsAndOffsetsFacesByPadding()
    {
        var body = new ModelCollisionBody(10, "physics", [Box(0, 8), Box(24, 32)], true);
        var result = ModelCollisionClips.Generate(Source, [body], sliceHeight: 8, padding: 2);
        Assert.Equal(2, result.BrushIds.Count);
        var brushes = VmfBrushSnapshot.Parse(new StringReader(result.Text)).Brushes;
        Assert.Equal(-2, brushes[0].PlanePointMin.X, 3);
        Assert.Equal(10, brushes[0].PlanePointMax.X, 3);
        Assert.Equal(-2, brushes[0].PlanePointMin.Y, 3);
        Assert.Equal(10, brushes[0].PlanePointMax.Y, 3);
        Assert.Equal(-2, brushes[0].PlanePointMin.Z, 3);
        Assert.Equal(10, brushes[0].PlanePointMax.Z, 3);
        Assert.DoesNotContain(brushes, b => b.PlanePointMin.X <= 16 && b.PlanePointMax.X >= 16);
        Assert.Throws<InvalidDataException>(() => ModelCollisionClips.Generate(Source, [body], sliceHeight: 8, maxBrushes: 1));
    }

    [Fact]
    public void MissingPhysicsRequiresAnExplicitFallbackAndNeverInventsABoundsBox()
    {
        var prop = new VmfEntity(7, "prop_static", Vector3.Zero, null, false, false,
            new Dictionary<string, string> { ["model"] = "models/missing.mdl" });
        var empty = new AssetResolver(Array.Empty<string>());
        Assert.Throws<InvalidDataException>(() => ModelCollisionGeometry.LoadProp(prop, empty));
        Assert.Throws<InvalidDataException>(() => ModelCollisionGeometry.LoadProp(prop, empty, fallback: "mesh"));
        Assert.Throws<InvalidDataException>(() => ModelCollisionClips.Generate(Source, [new(1, "physics", [Box(0, 8)], true)], sliceHeight: float.NaN));
    }

    [Fact]
    public void OpenTriangleSoupCannotMasqueradeAsVerifiedPhysics()
    {
        Assert.Throws<InvalidDataException>(() => new ModelCollisionBody(1, "physics", [Box(0, 8).Skip(3).ToArray()], true));
    }

    [Fact]
    public void TwoSidedFlatMeshIsNotMistakenForAVolume()
    {
        Vector3[] sheet = [new(0, 0, 8), new(8, 0, 8), new(0, 8, 8), new(0, 8, 8), new(8, 0, 8), new(0, 0, 8)];
        var body = new ModelCollisionBody(1, "mesh", [sheet], false);
        Assert.False(body.Closed);
        Assert.Null(ModelCollisionGeometry.Point(body, new(1, 1, 7)).Inside);
    }

    [Fact]
    public void MeshFallbackSplitsIslandsWithinEachHeightBand()
    {
        var body = new ModelCollisionBody(10, "mesh", [Box(0, 8).Concat(Box(24, 32)).ToArray()], false);
        var result = ModelCollisionClips.Generate(Source, [body], sliceHeight: 4);
        Assert.Equal(4, result.BrushIds.Count);
        Assert.DoesNotContain(result.Prisms, p => p.Min[0] <= 16 && p.Max[0] >= 16);
    }

    [Fact]
    public void BrushPlaneGeometrySupportsRotatedContoursFarFromTheOrigin()
    {
        var transform = Matrix4x4.CreateRotationZ(.371f) * Matrix4x4.CreateTranslation(12345, -5432, 123);
        var cloud = Box(0, 8).Select(p => Vector3.Transform(p, transform)).ToArray();
        var generated = PlacementGeometry.GenerateClips(Source, [cloud]);
        var brush = Assert.Single(VmfBrushSnapshot.Parse(new StringReader(generated.Text)).Brushes);
        var body = ModelCollisionGeometry.FromBrush(brush);
        Assert.True(ModelCollisionGeometry.Point(body, Vector3.Transform(new(4, 4, 4), transform)).Inside);
        var result = ModelCollisionClips.Generate(generated.Text, [body], sliceHeight: 4);
        Assert.Equal(2, result.BrushIds.Count);
    }

    [Fact]
    public void AutoclipRetainsTheLastSliverOfHeightAtThePrecisionBoundary()
    {
        var body = new ModelCollisionBody(1, "physics", [Box(0, 8, 0, 8.005f)], true);
        var generated = ModelCollisionClips.Generate(Source, [body], sliceHeight: 8, precision: .01f);
        Assert.True(generated.Prisms.Max(p => p.MaxZ) >= 8.005f);
    }
}

public sealed class ModelCollisionAssetTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("hammer-model-collision").FullName;

    [Fact]
    public void PhysicsLoadsInHammerUnitsAndAppliesScaleRotationAndOrigin()
    {
        WriteModel(1234); Write("models/test.phy", Phy(1234));
        var prop = Prop(new() { ["angles"] = "0 90 0", ["modelscale"] = "2" });
        var body = ModelCollisionGeometry.LoadProp(prop, new AssetResolver([_root]));
        Assert.True(body.ConvexParts);
        // Local [0,8]^3 -> world X [-6,10], Y [20,36], Z [30,46].
        Assert.True(ModelCollisionGeometry.Point(body, new(2, 28, 38)).Inside);
        Assert.False(ModelCollisionGeometry.Point(body, new(18, 28, 38)).Inside);
        var hit = ModelCollisionGeometry.Ray(body, new(-10, 28, 38), Vector3.UnitX, 100);
        Assert.Equal(4, hit.Distance!.Value, .01);
        Assert.Equal(20, hit.ExitDistance!.Value, .01);
        Assert.Throws<InvalidDataException>(() => ModelCollisionGeometry.LoadProp(Prop(new() { ["solid"] = "0" }), new AssetResolver([_root])));
    }

    [Fact]
    public void PhysicsChecksumMustMatchItsStudioModel()
    {
        WriteModel(1234); Write("models/test.phy", Phy(4321));
        Assert.Throws<InvalidDataException>(() => ModelCollisionGeometry.LoadProp(Prop([]), new AssetResolver([_root])));
    }

    private static VmfEntity Prop(Dictionary<string, string> keys)
    {
        keys["model"] = "models/test.mdl";
        return new(7, "prop_static", new(10, 20, 30), null, false, false, keys);
    }
    private void WriteModel(int checksum)
    {
        var bytes = new byte[240]; "IDST"u8.CopyTo(bytes);
        BitConverter.GetBytes(48).CopyTo(bytes, 4); BitConverter.GetBytes(checksum).CopyTo(bytes, 8); BitConverter.GetBytes(16).CopyTo(bytes, 152);
        Write("models/test.mdl", bytes);
    }
    private void Write(string path, byte[] bytes)
    {
        string file = Path.Combine(_root, path); Directory.CreateDirectory(Path.GetDirectoryName(file)!); File.WriteAllBytes(file, bytes);
    }
    private static byte[] Phy(int checksum)
    {
        var triangles = PlacementGeometry.Box(Vector3.Zero, new(8));
        const int header = 16, vphy = 28, surface = 48, node = 28;
        int count = triangles.Length / 3, ledge = surface + node, points = ledge + 16 + count * 16;
        int size = vphy + points + triangles.Length * 16;
        var bytes = new byte[header + 4 + size];
        void Int(int at, int value) => BitConverter.GetBytes(value).CopyTo(bytes, at);
        Int(0, header); Int(8, 1); Int(12, checksum); Int(header, size); "VPHY"u8.CopyTo(bytes.AsSpan(header + 4));
        int s = header + 4 + vphy;
        Int(s + 32, surface); "IVPS"u8.CopyTo(bytes.AsSpan(s + 44)); Int(s + surface + 4, node); Int(s + ledge, points - ledge);
        BitConverter.GetBytes((short)count).CopyTo(bytes, s + ledge + 12);
        for (int i = 0; i < triangles.Length; i++)
        {
            Int(s + ledge + 16 + i / 3 * 16 + 4 + i % 3 * 4, i);
            var p = triangles[i] * .0254f;
            BitConverter.GetBytes(p.X).CopyTo(bytes, s + points + i * 16);
            BitConverter.GetBytes(-p.Z).CopyTo(bytes, s + points + i * 16 + 4);
            BitConverter.GetBytes(p.Y).CopyTo(bytes, s + points + i * 16 + 8);
        }
        return bytes;
    }
    public void Dispose() => Directory.Delete(_root, true);
}
