using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.Versioning;
using System.Text.Json;
using HammerMcp.Core.Assets;
using HammerMcp.Core.Maps;
using HammerMcp.Server;
using HammerMcp.Server.Tools;

namespace HammerMcp.Tests;

[SupportedOSPlatform("windows")]
public sealed class ModelPickLiveTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("hammer-model-pick-assets").FullName;

    private (ModelPickLiveTools Tools, TerrainTools Terrain) Setup(bool wall = false, bool assets = true, bool changed = false,
        bool wrongDocument = false, bool coincident = false)
    {
        var (mdl, vvd, vtx) = Model();
        Asset("models/triangle.mdl", mdl); Asset("models/triangle.vvd", vvd); Asset("models/triangle.dx90.vtx", vtx);
        VmfEntity Prop(int id, float z) => new(id, "prop_static", new(0,0,z), null, false, false,
            new Dictionary<string, string> { ["model"] = "models/triangle.mdl" });
        var brushes = new Dictionary<int, VmfBrush>();
        if (wall)
        {
            const string empty = "versioninfo\n{\n\"mapversion\" \"1\"\n}\nworld\n{\n\"id\" \"1\"\n\"classname\" \"worldspawn\"\n}\n";
            var generated = PlacementGeometry.GenerateClips(empty, [PlacementGeometry.Box(new(-1,-1,2), new(1,1,3))]);
            foreach (var b in VmfBrushSnapshot.Parse(new StringReader(generated.Text)).Brushes) brushes.Add(b.Id, b);
        }
        var frame = new WorldRead(Path.Combine(Path.GetTempPath(), "model-pick-no-disk", "native.vmf"), 1, "pick-r1",
            new(brushes, new Dictionary<int, VmfEntity> { [10] = Prop(10,5), [20] = Prop(20,coincident ? 5 : 10) }));
        var terrain = new TerrainTools { Frame = frame, NextFrame = changed ? frame with { Revision = "pick-r2" } : null };
        var target = new HammerTarget { Editor = new(Environment.ProcessId, frame.Path, 123), Adapter = new() };
        target.Projections.Editor = wrongDocument ? target.Editor with { Document = 999 } : target.Editor;
        target.Projections.Value = EditorProjection.Parse([.25f,.25f,0, 1,0,0,.25f, 0,1,0,.25f, 0,0,1,1, 0,0,0,1]);
        return (new(target, new GameData { Resolver = new AssetResolver(assets ? [_root] : []) }, terrain), terrain);
    }

    [Fact]
    public void CapturedProjectionPicksNearestRealLoadedModelInCurrentNativeMap()
    {
        var (tools, terrain) = Setup();
        var json = JsonSerializer.SerializeToElement(tools.Pick("projection-r1"));
        Assert.True(json.GetProperty("ok").GetBoolean());
        Assert.Equal("picked", json.GetProperty("status").GetString());
        Assert.Equal(10, json.GetProperty("hit").GetProperty("entityId").GetInt32());
        Assert.Equal(5, json.GetProperty("hit").GetProperty("distance").GetSingle());
        Assert.True(json.GetProperty("nearestVerified").GetBoolean());
        Assert.False(json.GetProperty("selectionChanged").GetBoolean());
        Assert.False(json.TryGetProperty("sourceHash", out _));
        Assert.Equal(2, terrain.Reads);
    }

    [Fact]
    public void NearerNativeBrushSuppressesThePickWithoutHidingTheModelCandidate()
    {
        var (tools, _) = Setup(wall: true);
        var json = JsonSerializer.SerializeToElement(tools.Pick("projection-r1"));
        Assert.True(json.GetProperty("ok").GetBoolean());
        Assert.Equal("occluded", json.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("hit").ValueKind);
        Assert.Equal(10, json.GetProperty("candidates")[0].GetProperty("entityId").GetInt32());
        Assert.True(json.GetProperty("occlusion").GetProperty("occluded").GetBoolean());
        Assert.False(json.GetProperty("nearestVerified").GetBoolean());
    }

    [Fact]
    public void MissingAssetsAreUnknownAndNeverReplacedByABoundsPick()
    {
        var (tools, _) = Setup(assets: false);
        var json = JsonSerializer.SerializeToElement(tools.Pick("projection-r1"));
        Assert.True(json.GetProperty("ok").GetBoolean());
        Assert.Equal("unknown", json.GetProperty("status").GetString());
        Assert.False(json.GetProperty("complete").GetBoolean());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("hit").ValueKind);
        Assert.NotEmpty(json.GetProperty("warnings").EnumerateArray());
    }

    [Fact]
    public void UnknownProjectionAndChangedLiveGeometryAreRefused()
    {
        var (tools, terrain) = Setup();
        var unknown = JsonSerializer.SerializeToElement(tools.Pick("old-projection"));
        Assert.False(unknown.GetProperty("ok").GetBoolean());
        Assert.Equal(0, terrain.Reads);
        var (changed, _) = Setup(changed: true);
        var stale = JsonSerializer.SerializeToElement(changed.Pick("projection-r1"));
        Assert.False(stale.GetProperty("ok").GetBoolean());
        Assert.Contains("changed", stale.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ProjectionFromAnotherDocumentAndCoincidentPropsCannotChooseAnArbitraryModel()
    {
        var (wrong, terrain) = Setup(wrongDocument: true);
        var refused = JsonSerializer.SerializeToElement(wrong.Pick("projection-r1"));
        Assert.False(refused.GetProperty("ok").GetBoolean());
        Assert.Equal(0, terrain.Reads);
        var (coincident, _) = Setup(coincident: true);
        var ambiguous = JsonSerializer.SerializeToElement(coincident.Pick("projection-r1"));
        Assert.Equal("ambiguous", ambiguous.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, ambiguous.GetProperty("hit").ValueKind);
        Assert.False(ambiguous.GetProperty("nearestVerified").GetBoolean());
    }

    private void Asset(string path, byte[] bytes)
    {
        string file = Path.Combine(_root,path); Directory.CreateDirectory(Path.GetDirectoryName(file)!); File.WriteAllBytes(file,bytes);
    }
    private static (byte[] Mdl, byte[] Vvd, byte[] Vtx) Model()
    {
        var mdl = new byte[520]; var vvd = new byte[208]; var vtx = new byte[158];
        static void Int(byte[] b, int at, int value) => BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(at), value);
        static void Short(byte[] b, int at, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(at), value);
        "IDST"u8.CopyTo(mdl); Int(mdl,4,48); Int(mdl,152,16); Int(mdl,232,1); Int(mdl,236,240);
        Int(mdl,244,1); Int(mdl,248,1); Int(mdl,252,16); Int(mdl,328,1); Int(mdl,332,148); Int(mdl,412,3);
        "IDSV"u8.CopyTo(vvd); Int(vvd,4,4); Int(vvd,16,3); Int(vvd,56,64);
        Int(vvd,128,BitConverter.SingleToInt32Bits(1)); Int(vvd,180,BitConverter.SingleToInt32Bits(1));
        foreach (int vertex in new[] {64,112,160}) Int(vvd,vertex+36,BitConverter.SingleToInt32Bits(1));
        Int(vtx,0,7); Int(vtx,28,1); Int(vtx,32,36); Int(vtx,36,1); Int(vtx,40,8); Int(vtx,44,1);
        Int(vtx,48,8); Int(vtx,52,1); Int(vtx,56,12); Int(vtx,64,1); Int(vtx,68,9); Int(vtx,73,3);
        Int(vtx,77,25); Int(vtx,81,3); Int(vtx,85,52); Int(vtx,89,1); Int(vtx,93,58);
        Short(vtx,102,0); Short(vtx,111,1); Short(vtx,120,2); Short(vtx,125,0); Short(vtx,127,1); Short(vtx,129,2);
        Int(vtx,131,3); vtx[149] = 1;
        return (mdl,vvd,vtx);
    }
    public void Dispose() => Directory.Delete(_root,true);
}
