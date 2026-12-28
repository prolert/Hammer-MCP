using System.Numerics;
using System.Runtime.Versioning;
using System.Text.Json;
using HammerMcp.Core.Maps;
using HammerMcp.Server;
using HammerMcp.Server.Tools;

namespace HammerMcp.Tests;

[SupportedOSPlatform("windows")]
public sealed class ModelCollisionLiveTests
{
    private static (ModelCollisionTools Tools, TerrainTools Terrain, int Id) Setup()
    {
        const string empty = "versioninfo\n{\n\"mapversion\" \"1\"\n}\nworld\n{\n\"id\" \"1\"\n\"classname\" \"worldspawn\"\n}\n";
        string text = PlacementGeometry.GenerateClips(empty, [PlacementGeometry.Box(Vector3.Zero, new(8))]).Text;
        var brush = Assert.Single(VmfBrushSnapshot.Parse(new StringReader(text)).Brushes);
        var terrain = new TerrainTools
        {
            Frame = new("C:/a-map-that-is-not-on-disk/native.vmf", 1, "native-r1", new(
            new Dictionary<int, VmfBrush> { [brush.Id] = brush }, new Dictionary<int, VmfEntity>()))
        };
        return (new(new HammerTarget(), new GameData(), terrain), terrain, brush.Id);
    }

    [Fact]
    public void LiveCollisionUsesNativeGeometryWithoutSavedPathOrHash()
    {
        var (tools, terrain, id) = Setup();
        var json = JsonSerializer.SerializeToElement(tools.Inspect(brushIds: [id], points: [[4, 4, 4]], liveScene: true));
        Assert.True(json.GetProperty("ok").GetBoolean());
        Assert.Equal("native live scene", json.GetProperty("source").GetString());
        Assert.False(json.TryGetProperty("sourceHash", out _));
        Assert.True(json.GetProperty("report").GetProperty("rows")[0].GetProperty("points")[0].GetProperty("Inside").GetBoolean());
        Assert.Equal(2, terrain.Reads);
    }

    [Fact]
    public void LiveAutoclipProducesInMemoryProposalWithProvisionalIds()
    {
        var (tools, terrain, id) = Setup();
        var json = JsonSerializer.SerializeToElement(tools.Generate(brushIds: [id], liveScene: true));
        Assert.True(json.GetProperty("ok").GetBoolean());
        Assert.Equal("native live scene", json.GetProperty("source").GetString());
        Assert.False(json.TryGetProperty("sourceHash", out _));
        Assert.Equal(JsonValueKind.Null, json.GetProperty("copy").ValueKind);
        var report = json.GetProperty("report");
        Assert.True(report.GetProperty("provisionalIds").GetBoolean());
        Assert.Single(report.GetProperty("BrushIds").EnumerateArray());
        Assert.Single(report.GetProperty("Prisms").EnumerateArray());
        Assert.Equal(2, terrain.Reads);
    }

    [Fact]
    public void LiveAutoclipRejectsWritingBeforeAnyNativeOrFileRead()
    {
        var (tools, terrain, id) = Setup();
        var json = JsonSerializer.SerializeToElement(tools.Generate(brushIds: [id], liveScene: true, preview: false));
        Assert.False(json.GetProperty("ok").GetBoolean());
        Assert.Contains("preview-only", json.GetProperty("error").GetString());
        Assert.Equal(0, terrain.Reads);
    }

    [Fact]
    public void NativeAutoclipDefaultsToVerifiedWorkshopPreviewAndKeepsSourceBrush()
    {
        var (tools, terrain, id) = Setup();
        var json = JsonSerializer.SerializeToElement(new AutoClipLiveTools(tools).Generate("native-r1", brushIds: [id]));
        Assert.True(json.GetProperty("ok").GetBoolean());
        Assert.True(json.GetProperty("preview").GetBoolean());
        Assert.Equal("preview", json.GetProperty("mode").GetString());
        Assert.False(json.TryGetProperty("sourceHash", out _));
        var solid = Assert.Single(terrain.AppliedSolids!);
        Assert.All(solid.Faces, side => Assert.Equal("TOOLS/TOOLSPLAYERCLIP", side.Material));
        Assert.Equal(0, solid.PlanePointMin.X);
        Assert.Equal(8, solid.PlanePointMax.X);
        Assert.NotEqual(id, solid.Id);
        Assert.Single(terrain.Frame.Scene.Brushes);
        Assert.True(json.GetProperty("proposal").GetProperty("provisionalIds").GetBoolean());
    }

    [Fact]
    public void NativeAutoclipReturnsAssignedIdsAfterVerifiedNativeCommit()
    {
        var (tools, terrain, id) = Setup();
        var json = JsonSerializer.SerializeToElement(tools.GenerateLive("native-r1", brushIds: [id], preview: false));
        Assert.True(json.GetProperty("ok").GetBoolean());
        Assert.Equal("native", json.GetProperty("mode").GetString());
        Assert.Equal("native-r2", json.GetProperty("revision").GetString());
        Assert.Equal(10000, Assert.Single(json.GetProperty("createdBrushIds").EnumerateArray()).GetInt32());
        Assert.Equal(1, json.GetProperty("workshop").GetProperty("UndoSteps").GetInt32());
        Assert.NotNull(terrain.AppliedSolids);
    }

    [Fact]
    public void NativeAutoclipRefusesAStaleRevisionBeforeGeneratingOrApplying()
    {
        var (tools, terrain, id) = Setup();
        var json = JsonSerializer.SerializeToElement(tools.GenerateLive("old-native", brushIds: [id], preview: false));
        Assert.False(json.GetProperty("ok").GetBoolean());
        Assert.Contains("revision", json.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Null(terrain.AppliedSolids);
    }

    [Fact]
    public void NativeAutoclipRefusesAChangedFrameBeforeApplying()
    {
        var (_, original, id) = Setup();
        var terrain = new TerrainTools { Frame = original.Frame, NextFrame = original.Frame with { Revision = "changed" } };
        var tools = new ModelCollisionTools(new HammerTarget(), new GameData(), terrain);
        var json = JsonSerializer.SerializeToElement(tools.GenerateLive("native-r1", brushIds: [id], preview: false));
        Assert.False(json.GetProperty("ok").GetBoolean());
        Assert.Null(terrain.AppliedSolids);
        Assert.Contains("changed", json.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void NativeAutoclipPreservesWorkshopInspectFailureWithoutRetry()
    {
        var (_, original, id) = Setup();
        var terrain = new TerrainTools { Frame = original.Frame, ApplyResult = new(false, "inspect", "Inspect before editing again.") };
        var tools = new ModelCollisionTools(new HammerTarget(), new GameData(), terrain);
        var json = JsonSerializer.SerializeToElement(tools.GenerateLive("native-r1", brushIds: [id], preview: false));
        Assert.False(json.GetProperty("ok").GetBoolean());
        Assert.Equal("inspect", json.GetProperty("mode").GetString());
        Assert.Contains("Inspect", json.GetProperty("error").GetString());
        Assert.Equal(1, terrain.ApplyCalls);
    }
}
