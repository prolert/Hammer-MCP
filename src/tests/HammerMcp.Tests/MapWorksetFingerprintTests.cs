using System.Numerics;
using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public sealed class MapWorksetFingerprintTests
{
    private static readonly VmfBrush Brush = new(10, 20, "func_detail", false,
        [new(30, "(0 0 0) (0 1 0) (1 1 0)", "dev/grid") { UAxis = "[1 0 0 0] 0.25", VAxis = "[0 -1 0 0] 0.25", HasDisplacement = true }], default, default);
    private static readonly VmfEntity Entity = new(20, "func_detail", Vector3.Zero, "target", false, true,
        new Dictionary<string, string> { ["password"] = "sensitive raw data", ["targetname"] = "target" });
    private static TerrainFace Terrain(float alpha) => new(30, 10, "dev/grid", 2, new Vector3[25], new Vector3[25], Enumerable.Repeat(alpha, 25).ToArray());

    [Fact]
    public void CapturesOnlyRequestedExistingIdsAndNeverReturnsRawEntityData()
    {
        var result = Capture();
        Assert.Equal(["entity:20", "side:30", "solid:10"], result.Keys.Order());
        Assert.All(result.Values, digest => Assert.Matches("^[0-9a-f]{64}$", digest));
        Assert.DoesNotContain("sensitive", string.Join(' ', result.Values));
    }

    [Fact]
    public void TextureGeometryTerrainAndOwnedEntityChangesInvalidateFingerprints()
    {
        var original = Capture();
        var painted = Capture(alpha: 64);
        Assert.All(original.Keys, key => Assert.NotEqual(original[key], painted[key]));
        var moved = Capture(brush: Brush with { Hidden = true });
        Assert.All(original.Keys, key => Assert.NotEqual(original[key], moved[key]));
        var keyed = Capture(entity: Entity with { KeyValues = new Dictionary<string, string> { ["password"] = "changed", ["targetname"] = "target" } });
        Assert.NotEqual(original["entity:20"], keyed["entity:20"]);
        Assert.Equal(original["solid:10"], keyed["solid:10"]);
    }

    [Fact]
    public void DictionaryOrderDoesNotChangeAnEntityFingerprint()
    {
        var reordered = Entity with { KeyValues = new Dictionary<string, string> { ["targetname"] = "target", ["password"] = "sensitive raw data" } };
        Assert.Equal(Capture()["entity:20"], Capture(entity: reordered)["entity:20"]);
    }

    [Fact]
    public void CompositeHammerSceneAndTerrainRevisionIsAnOpaqueSnapshotToken()
    {
        var scene = LiveScene.Decode(null, "s1726555574849-7", false, 0, 0, 0, "", "");
        var grids = NativeTerrain.Decode(null, "1725408268659-2", false, 0, 0, "", "");
        Assert.Empty(MapWorksetFingerprint.Capture(scene, grids, [], "s1726555574849-7/1725408268659-2"));
        Assert.Throws<InvalidOperationException>(() => MapWorksetFingerprint.Capture(scene, grids, [], "s1726555574849-8/1725408268659-2"));
    }

    [Fact]
    public void AnUnavailableDisplacementGridCannotProduceAnUnchangedFingerprint()
    {
        Assert.Throws<InvalidDataException>(() => MapWorksetFingerprint.Capture(
            new Dictionary<int, VmfBrush> { [10] = Brush }, new Dictionary<int, VmfEntity>(), new Dictionary<int, Vector3[]>(),
            new Dictionary<int, TerrainFace>(), ["solid:10"]));
    }

    private static IReadOnlyDictionary<string, string> Capture(VmfBrush? brush = null, VmfEntity? entity = null, float alpha = 0) =>
        MapWorksetFingerprint.Capture(new Dictionary<int, VmfBrush> { [10] = brush ?? Brush },
            new Dictionary<int, VmfEntity> { [20] = entity ?? Entity }, new Dictionary<int, Vector3[]> { [30] = [Vector3.Zero, Vector3.UnitX, Vector3.UnitY] },
            new Dictionary<int, TerrainFace> { [30] = Terrain(alpha) }, ["solid:10", "entity:20", "side:30", "entity:999"]);
}
