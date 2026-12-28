using System.Numerics;
using System.Text;
using HammerMcp.Core.Maps;
using HammerMcp.Server.Tools;

namespace HammerMcp.Tests;

public sealed class SpatialLiveTests
{
    [Fact]
    public void ActualLivePipelineAdoptsPrebuiltManualChangeAndKeepsHistoricalReuseUntilQuery()
    {
        var tool=new TerrainTools();
        var first=Frame("one",Vector3.Zero);
        tool.NativeFrame(first);
        var observed=tool.LiveSpatial(first,false);
        Assert.Equal(1,tool.PickerBuilds);
        var second=Frame("two",new(256,0,0));
        tool.NativeFrame(second);
        var warmed=tool.WarmSpatial(second,false,out bool rebuilt);
        Assert.True(rebuilt);
        Assert.Equal(2,tool.PickerBuilds);
        var historical=tool.ReuseSpatial(observed.Revision,false);
        Assert.Same(first,historical.Frame);
        Assert.Single(historical.Snapshot.Index.QueryRadius(Vector3.Zero,1).Matches);
        Assert.Empty(warmed.Index.QueryRadius(Vector3.Zero,1).Matches);
        Assert.Single(warmed.Index.QueryRadius(new(256,0,0),1).Matches);
        var latest=tool.LiveSpatial(second,false);
        Assert.Same(warmed.Index,latest.Index);
        Assert.Equal(2,tool.PickerBuilds);
        Assert.Throws<InvalidOperationException>(()=>tool.ReuseSpatial(observed.Revision,false));
    }

    [Fact]
    public void NativeNoChangeFramesReuseTheBVHAndWrongObservationRefuses()
    {
        var tool=new TerrainTools();
        var first=Frame("one",Vector3.Zero);
        tool.NativeFrame(first);
        var observed=tool.LiveSpatial(first,false);
        var delta=first with {Grids=NativeTerrain.Decode(first.Grids,first.Grids.Revision,true,0,0,"","")};
        tool.NativeFrame(delta);
        Assert.Same(observed.Index,tool.WarmSpatial(delta,false,out bool rebuilt).Index);
        Assert.False(rebuilt);
        Assert.Equal(1,tool.PickerBuilds);
        Assert.Throws<InvalidOperationException>(()=>tool.WarmSpatial(first,false,out _));
        Assert.Same(observed,tool.LiveSpatial(delta,false));
    }

    [Fact]
    public void MdiSwitchWithIdenticalContentRebuildsScopeAndDoesNotMislabelHistoricalFrame()
    {
        var tool=new TerrainTools();
        var frame=Frame("one",Vector3.Zero);
        tool.NativeFrame(frame);
        var observed=tool.LiveSpatial(frame,false);
        tool.NativeFrame(frame,document:987);
        var warmed=tool.WarmSpatial(frame,false,out bool rebuilt);
        Assert.True(rebuilt);
        Assert.NotSame(observed.Index,warmed.Index);
        Assert.Same(observed,tool.ReuseSpatial(observed.Revision,false).Snapshot);
        var current=tool.LiveSpatial(frame,false);
        Assert.NotEqual(observed.Revision,current.Revision);
        tool.InvalidateSpatial();
        Assert.Throws<InvalidOperationException>(()=>tool.ReuseSpatial(current.Revision,false));
    }

    private static WorldRead Frame(string revision,Vector3 position)
    {
        using var buffer=new MemoryStream();
        using var writer=new BinaryWriter(buffer,Encoding.UTF8,true);
        void Text(string s){var bytes=Encoding.UTF8.GetBytes(s);writer.Write(bytes.Length);writer.Write(bytes);}
        writer.Write(2);writer.Write(10);writer.Write(0);writer.Write(1);
        writer.Write(position.X);writer.Write(position.Y);writer.Write(position.Z);
        Text("info_target");writer.Write(0);
        var scene=LiveScene.Decode(null,revision,false,0,1,1,"",Convert.ToHexString(buffer.ToArray()));
        return new(Path.GetFullPath("room.vmf"),1,NativeTerrain.Decode(null,"grids",false,0,0,"",""),scene);
    }
}
