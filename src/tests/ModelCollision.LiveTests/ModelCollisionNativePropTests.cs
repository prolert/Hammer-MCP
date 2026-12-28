using System.Numerics;
using System.Runtime.Versioning;
using System.Text.Json;
using HammerMcp.Core.Assets;
using HammerMcp.Core.Maps;
using HammerMcp.Server;
using HammerMcp.Server.Tools;

namespace HammerMcp.Tests;

[SupportedOSPlatform("windows")]
public sealed class ModelCollisionNativePropTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("hammer-native-autoclip-phy").FullName;

    [Fact]
    public void LivePropPhysicsBecomesHeightBandedWorldPlayerclipsWithoutMovingTheProp()
    {
        var mdl = new byte[240];
        "IDST"u8.CopyTo(mdl); BitConverter.GetBytes(48).CopyTo(mdl, 4);
        BitConverter.GetBytes(1234).CopyTo(mdl, 8); BitConverter.GetBytes(16).CopyTo(mdl, 152);
        string models = Directory.CreateDirectory(Path.Combine(_root, "models")).FullName;
        File.WriteAllBytes(Path.Combine(models, "tree.mdl"), mdl);
        File.WriteAllBytes(Path.Combine(models, "tree.phy"), PhysicsBox());
        var prop = new VmfEntity(77, "prop_static", new(100, 200, 300), null, false, false,
            new Dictionary<string, string> { ["model"] = "models/tree.mdl", ["modelscale"] = "2" });
        var frame = new WorldRead("C:/not-read/native.vmf", 1, "native-prop-r1",
            new(new Dictionary<int, VmfBrush>(), new Dictionary<int, VmfEntity> { [prop.Id] = prop }));
        var terrain = new TerrainTools { Frame = frame };
        var tools = new ModelCollisionTools(new HammerTarget(), new GameData { Resolver = new AssetResolver([_root]) }, terrain);
        var json = JsonSerializer.SerializeToElement(new AutoClipLiveTools(tools).Generate(frame.Revision, propIds: [prop.Id], sliceHeight: 8));
        Assert.True(json.GetProperty("ok").GetBoolean());
        Assert.Equal("preview", json.GetProperty("mode").GetString());
        var clips = terrain.AppliedSolids!;
        Assert.Equal(2, clips.Length);
        Assert.All(clips, b =>
        {
            Assert.Null(b.EntityId);
            Assert.All(b.Faces, f => Assert.Equal("TOOLS/TOOLSPLAYERCLIP", f.Material));
            Assert.Equal(100, b.PlanePointMin.X, .01);
            Assert.Equal(116, b.PlanePointMax.X, .01);
            Assert.Equal(200, b.PlanePointMin.Y, .01);
            Assert.Equal(216, b.PlanePointMax.Y, .01);
        });
        Assert.Equal(300, clips.Min(b => b.PlanePointMin.Z), .01);
        Assert.Equal(316, clips.Max(b => b.PlanePointMax.Z), .01);
        Assert.Same(prop, terrain.Frame.Scene.Entities[prop.Id]);
        Assert.Empty(terrain.Frame.Scene.Brushes);
    }

    private static byte[] PhysicsBox()
    {
        var triangles = PlacementGeometry.Box(Vector3.Zero, new(8));
        const int header = 16, vphy = 28, surface = 48, node = 28;
        int count = triangles.Length / 3, ledge = surface + node, points = ledge + 16 + count * 16;
        int size = vphy + points + triangles.Length * 16;
        var bytes = new byte[header + 4 + size];
        void Int(int at, int value) => BitConverter.GetBytes(value).CopyTo(bytes, at);
        Int(0, header); Int(8, 1); Int(12, 1234); Int(header, size); "VPHY"u8.CopyTo(bytes.AsSpan(header + 4));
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
