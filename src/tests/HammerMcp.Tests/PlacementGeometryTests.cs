using System.Numerics;
using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public class PlacementGeometryTests
{
    private const string Source = "versioninfo\n{\n\"mapversion\" \"1\"\n}\nworld\n{\n\"id\" \"1\"\n\"classname\" \"worldspawn\"\n}\n";
    private static Vector3[] Ground(float z = 0) => [new(0, 0, z), new(1000, 0, z), new(1000, 1000, z), new(0, 0, z), new(1000, 1000, z), new(0, 1000, z)];

    [Fact]
    public void ConvexClipEnclosesConcaveContourAndUsesFreshIds()
    {
        Vector3[] cloud = [new(0, 0, 0), new(64, 0, 0), new(64, 64, 32), new(32, 32, 16), new(0, 64, 32)];
        var result = PlacementGeometry.GenerateClips(Source, [cloud]);
        var map = VmfBrushSnapshot.Parse(new StringReader(result.Text));
        var brush = Assert.Single(map.Brushes);
        Assert.Equal(6, brush.Faces.Length);
        Assert.All(brush.Faces, f => Assert.Equal("TOOLS/TOOLSPLAYERCLIP", f.Material));
        Assert.True(brush.Id > 1);
        Assert.Equal(7, brush.Faces.Select(f => f.Id).Append(brush.Id).Distinct().Count());
        Assert.Contains("\"classname\" \"worldspawn\"", result.Text);
        Assert.Throws<InvalidDataException>(() => PlacementGeometry.GenerateClips(Source, [[Vector3.Zero, Vector3.One]]));
    }

    [Fact]
    public void ScatterIsSeededSpacedAndAnchorsModelBottomToTheSurface()
    {
        var bottoms = new Dictionary<string, float> { { "models/test.mdl", -12 } };
        var a = PlacementGeometry.Scatter(Source, Ground(20), ["models/test.mdl"], 10, 123, minDistance: 100, modelBottoms: bottoms);
        var b = PlacementGeometry.Scatter(Source, Ground(20), ["models/test.mdl"], 10, 123, minDistance: 100, modelBottoms: bottoms);
        Assert.Equal(a.Text, b.Text);
        Assert.Equal(10, a.Placements.Count);
        foreach (var p in a.Placements) Assert.Equal(32, p.Origin.Z, 3);
        for (int i = 0; i < a.Placements.Count; i++) for (int j = i + 1; j < a.Placements.Count; j++) Assert.True(Vector3.Distance(a.Placements[i].Origin, a.Placements[j].Origin) >= 100);
        Assert.Equal(10, VmfEntities.Parse(new StringReader(a.Text)).Count);
        Assert.Throws<InvalidDataException>(() => PlacementGeometry.Scatter(Source, Ground(), ["bad\"model"], 1, 1));
    }

    [Fact]
    public void ScatterRejectsSteepAndDownwardSurfaces()
    {
        Vector3[] steep = [new(0, 0, 0), new(1, 0, 100), new(0, 100, 0)];
        Assert.Throws<InvalidDataException>(() => PlacementGeometry.Scatter(Source, steep, ["models/test.mdl"], 2, 5, maxSlope: 30));
        Assert.Throws<InvalidDataException>(() => PlacementGeometry.Scatter(Source, Ground().Reverse().ToArray(), ["models/test.mdl"], 2, 5));
    }

    [Fact]
    public void FloatingDetectionSeparatesContactGapAndMissingSupport()
    {
        PlacementMesh[] props = [new(1,"mesh",[new(10,10,0),new(12,10,0),new(10,12,10)]),
            new(2,"explicit fallback",[new(20,20,8),new(22,20,8),new(20,22,18)]),
            new(3,"mesh",[new(2000,2000,8),new(2002,2000,8),new(2000,2002,18)])];
        var result = PlacementGeometry.DetectFloating(Ground(), props, depth: 64, tolerance: 1);
        Assert.Equal("supported", result[0].Status); Assert.Equal("floating", result[1].Status); Assert.Equal(8, result[1].Gap);
        Assert.Equal("unknown", result[2].Status);
    }

    [Fact]
    public void GeneratedIdsDoNotReuseExistingEntitiesAndOriginalEntityMetadataSurvives()
    {
        string source = Source + "entity\n{\n\"id\" \"900\"\n\"classname\" \"info_target\"\n\"targetname\" \"retained\"\n}\n";
        var result = PlacementGeometry.GenerateClips(source, [[new(0, 0, 0), new(4, 0, 8), new(4, 4, 8), new(0, 4, 0)]]);
        Assert.All(result.BrushIds, id => Assert.True(id > 900));
        var entity = Assert.Single(VmfEntities.Parse(new StringReader(result.Text)));
        Assert.Equal(900, entity.Id); Assert.Equal("retained", entity.TargetName);
    }

    [Fact]
    public void ScatterRejectsImpossibleDistanceAndExplicitFallbackBoundsAreValidated()
    {
        string source = Source + "entity\n{\n\"id\" \"5\"\n\"classname\" \"prop_static\"\n\"origin\" \"500 500 0\"\n}\n";
        Assert.Throws<InvalidDataException>(() => PlacementGeometry.Scatter(source, Ground(), ["models/test.mdl"], 1, 1, minDistance: 2000));
        Assert.Equal(36, PlacementGeometry.Box(Vector3.Zero, new(1, 2, 3)).Length);
        Assert.Throws<InvalidDataException>(() => PlacementGeometry.Box(Vector3.One, Vector3.Zero));
    }

    [Fact]
    public void MissingPropAssetsAreNeverSilentlyReplacedByABoundsGuess()
    {
        var entity = new VmfEntity(7, "prop_static", Vector3.Zero, null, false, false, new Dictionary<string, string> { { "model", "models/missing.mdl" } });
        Assert.Throws<InvalidDataException>(() => PlacementGeometry.LoadProp(entity, new HammerMcp.Core.Assets.AssetResolver(Array.Empty<string>())));
    }

    [Fact]
    public void StaticFlagDoesNotOverridePhysicsPropDataWithoutAllowStatic()
    {
        byte[] Model(string? data)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(data ?? ""); var mdl = new byte[321 + bytes.Length];
            "IDST"u8.CopyTo(mdl); BitConverter.GetBytes(48).CopyTo(mdl, 4); BitConverter.GetBytes(16).CopyTo(mdl, 152);
            if (data is not null) { BitConverter.GetBytes(320).CopyTo(mdl, 312); BitConverter.GetBytes(bytes.Length + 1).CopyTo(mdl, 316); bytes.CopyTo(mdl, 320); }
            return mdl;
        }
        PlacementGeometry.RequireStaticModel(Model(null));
        Assert.Throws<InvalidDataException>(() => PlacementGeometry.RequireStaticModel(Model("prop_data { base Metal.Barrel }")));
        Assert.Throws<InvalidDataException>(() => PlacementGeometry.RequireStaticModel(Model("prop_data { allowstatic 0 }")));
        PlacementGeometry.RequireStaticModel(Model("prop_data { \"allowstatic\" \"1\" base Metal.Barrel }"));
        PlacementGeometry.RequireStaticModel(Model("\"Prop_Data\" { \"AllowStatic\" \"1\" }"));
        Assert.Throws<InvalidDataException>(() => PlacementGeometry.RequireStaticModel(Model("prop_data { nested { allowstatic 1 } }")));
        Assert.Throws<InvalidDataException>(() => PlacementGeometry.RequireStaticModel(Model("prop_data { allowstatic 1 allowstatic 0 }")));
        var malformed = Model("prop_data { allowstatic 1 }"); BitConverter.GetBytes(int.MaxValue).CopyTo(malformed, 316);
        Assert.Throws<InvalidDataException>(() => PlacementGeometry.RequireStaticModel(malformed));
    }
}
