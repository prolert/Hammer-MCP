using System.Buffers.Binary;
using System.Numerics;
using HammerMcp.Core.Assets;
using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public sealed class LiveSceneModelsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("hammer-live-models").FullName;

    [Fact]
    public void LiveEntitiesSupplyUnsavedPositionRotationScaleAndVisibility()
    {
        WriteModel();
        var assets = new AssetResolver([_root]);
        var visible = Entity(10, new(20, 30, 40), "0 90 0", "2");
        var hidden = Entity(11, new(999, 999, 999), "0 0 0", "1") with { Hidden = true };
        var source = new[] { visible, hidden, visible with { Id = 12, ClassName = "light" } };
        var frame = SceneAssets.Models(source, assets);
        var triangle = Assert.Single(frame.Triangles);
        Assert.Empty(frame.Warnings);
        Assert.Equal(10, triangle.EntityId);
        Assert.Equal([10, 11], SceneAssets.Models(source, assets, includeHidden: true)
            .Triangles.Select(t => t.EntityId.GetValueOrDefault()).Order());
        Near(new(20, 30, 40), triangle.A);
        Near(new(20, 32, 40), triangle.B);
        Near(new(18, 30, 40), triangle.C);
        var moved = SceneAssets.Models([visible with { Origin = new(50, 60, 70) }], assets);
        Near(new(50, 60, 70), Assert.Single(moved.Triangles).A);
        Near(new(20, 30, 40), triangle.A);
        Assert.Equal(new Vector3(20, 30, 40), visible.Origin);
    }

    [Fact]
    public void EntityInputAndSavedFileProduceIdenticalModelsAndRetainFailureReporting()
    {
        WriteModel();
        var path = Path.Combine(_root, "saved.vmf");
        File.WriteAllText(path, "world\n{\n\"id\" \"1\"\n}\nentity\n{\n\"id\" \"10\"\n\"classname\" \"prop_static\"\n\"origin\" \"1 2 3\"\n\"angles\" \"0 0 0\"\n\"model\" \"models/triangle.mdl\"\n}\n");
        var assets = new AssetResolver([_root]);
        var saved = SceneAssets.Models(path, assets);
        var live = SceneAssets.Models(VmfEntities.Read(path), assets);
        Assert.Equal(saved.Triangles, live.Triangles);
        Assert.Empty(live.Warnings);
        var duplicate = Entity(10, Vector3.Zero, "0 0 0", "1");
        var failed = SceneAssets.Models([duplicate, duplicate], assets);
        Assert.Empty(failed.Triangles);
        Assert.All(failed.Warnings, warning => Assert.Contains("Duplicate entity ID", warning));
        var missing = SceneAssets.Models([duplicate], null);
        Assert.Empty(missing.Triangles);
        Assert.Single(missing.Warnings);
        Assert.Empty(SceneAssets.Models([duplicate with { Hidden = true }], null).Warnings);
        Assert.Throws<ArgumentOutOfRangeException>(() => SceneAssets.Models([duplicate], assets, 0));
    }

    private static VmfEntity Entity(int id, Vector3 origin, string angles, string scale) =>
        new(id, "prop_static", origin, null, false, false, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["model"] = "models/triangle.mdl", ["angles"] = angles, ["uniformscale"] = scale,
        });

    private static void Near(Vector3 expected, Vector3 actual) => Assert.True(Vector3.Distance(expected, actual) < .0001f);

    private void WriteModel()
    {
        var mdl = new byte[520];
        var vvd = new byte[208];
        var vtx = new byte[158];
        static void Int(byte[] b, int at, int value) => BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(at), value);
        static void Short(byte[] b, int at, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(at), value);
        "IDST"u8.CopyTo(mdl); Int(mdl, 4, 48); Int(mdl, 152, 16); Int(mdl, 232, 1); Int(mdl, 236, 240);
        Int(mdl, 244, 1); Int(mdl, 248, 1); Int(mdl, 252, 16); Int(mdl, 328, 1); Int(mdl, 332, 148); Int(mdl, 412, 3);
        "IDSV"u8.CopyTo(vvd); Int(vvd, 4, 4); Int(vvd, 16, 3); Int(vvd, 56, 64);
        Int(vvd, 128, BitConverter.SingleToInt32Bits(1)); Int(vvd, 180, BitConverter.SingleToInt32Bits(1));
        foreach (var vertex in new[] { 64, 112, 160 }) Int(vvd, vertex + 36, BitConverter.SingleToInt32Bits(1));
        Int(vtx, 0, 7); Int(vtx, 28, 1); Int(vtx, 32, 36);
        Int(vtx, 36, 1); Int(vtx, 40, 8); Int(vtx, 44, 1); Int(vtx, 48, 8); Int(vtx, 52, 1); Int(vtx, 56, 12);
        Int(vtx, 64, 1); Int(vtx, 68, 9); Int(vtx, 73, 3); Int(vtx, 77, 25); Int(vtx, 81, 3); Int(vtx, 85, 52);
        Int(vtx, 89, 1); Int(vtx, 93, 58);
        Short(vtx, 102, 0); Short(vtx, 111, 1); Short(vtx, 120, 2);
        Short(vtx, 125, 0); Short(vtx, 127, 1); Short(vtx, 129, 2); Int(vtx, 131, 3); vtx[149] = 1;
        var dir = Directory.CreateDirectory(Path.Combine(_root, "models")).FullName;
        File.WriteAllBytes(Path.Combine(dir, "triangle.mdl"), mdl);
        File.WriteAllBytes(Path.Combine(dir, "triangle.vvd"), vvd);
        File.WriteAllBytes(Path.Combine(dir, "triangle.dx90.vtx"), vtx);
    }

    public void Dispose() => Directory.Delete(_root, true);
}
