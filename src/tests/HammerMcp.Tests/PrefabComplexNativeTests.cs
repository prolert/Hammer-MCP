using System.Numerics;
using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public sealed class PrefabComplexNativeTests
{
    [Fact]
    public void UngroupedBrushAndPointIoBecomeTypedNativeObjects()
    {
        var plan = Plan();
        var native = PrefabComplexNative.Prepare(plan);
        Assert.Single(native.Solids);
        Assert.Equal(2, native.Points.Length);
        var relay = Assert.Single(native.Points, e => e.TargetName == "p_relay");
        Assert.Equal("p_door", Assert.Single(relay.Connections).Target);
        Assert.Equal(new Vector3(3,5,7), relay.Origin);
        Assert.False(relay.HasBrushes);
    }

    [Theory]
    [InlineData("groups")]
    [InlineData("visibility")]
    [InlineData("editor-color")]
    [InlineData("side-metadata")]
    [InlineData("lightmap")]
    [InlineData("rotation")]
    [InlineData("unicode")]
    [InlineData("quotes")]
    public void UnsupportedNativeAttributesRefuseWithoutRemovingTheFullPreview(string kind)
    {
        var source = Source();
        source = kind switch {
            "groups" => source.Replace("\"classname\" \"worldspawn\"", "\"classname\" \"worldspawn\" group { \"id\" \"500\" editor { \"color\" \"1 2 3\" } }"),
            "visibility" => source.Replace("entity\n{\n\"id\" \"30\"", "hidden { entity\n{\n\"id\" \"30\"") + "}",
            "editor-color" => source.Replace("\"targetname\" \"relay\"", "\"targetname\" \"relay\" editor { \"color\" \"1 2 3\" }"),
            "side-metadata" => source.Replace("\"material\" \"tools/toolsnodraw\"", "\"material\" \"tools/toolsnodraw\" \"custom_side\" \"retain\""),
            "lightmap" => source.Replace("\"material\" \"tools/toolsnodraw\"", "\"material\" \"tools/toolsnodraw\" \"lightmapscale\" \"32\""),
            "rotation" => source.Replace("\"material\" \"tools/toolsnodraw\"", "\"material\" \"tools/toolsnodraw\" \"rotation\" \"90\""),
            "unicode" => source.Replace("\"targetname\" \"relay\"", "\"targetname\" \"relay\" \"message\" \"café\""),
            _ => source.Replace("\"targetname\" \"relay\"", "\"targetname\" \"relay\" \"message\" \"hello \\\"world\\\"\"")
        };
        var plan = PrefabComplexPlan.Create(source,"p",Vector3.Zero,Vector3.Zero);
        Assert.NotEmpty(plan.Vmf);
        Assert.Throws<InvalidDataException>(() => PrefabComplexNative.Prepare(plan));
    }

    [Fact]
    public void StandardBrushDefaultsAndDecodedPointBackslashesArePreserved()
    {
        var source = Source().Replace("\"material\" \"tools/toolsnodraw\"", "\"material\" \"tools/toolsnodraw\" \"rotation\" \"0\" \"lightmapscale\" \"16\" \"smoothing_groups\" \"0\"")
            .Replace("\"targetname\" \"relay\"", "\"targetname\" \"relay\" \"message\" \"one\\\\two\"");
        var native = PrefabComplexNative.Prepare(PrefabComplexPlan.Create(source,"p",Vector3.Zero,Vector3.Zero));
        Assert.Equal("one\\two", Assert.Single(native.Points,e=>e.TargetName=="p_relay").KeyValues["message"]);
    }

    [Fact]
    public void PreviewHashIsOptionalForInspectionAndMandatoryForCommit()
    {
        var plan = Plan();
        Assert.Equal(plan.PreviewHash, PrefabComplexNative.VerifyPreviewHash(plan,null,false));
        Assert.Equal(plan.PreviewHash, PrefabComplexNative.VerifyPreviewHash(plan,plan.PreviewHash.ToUpperInvariant(),true));
        Assert.Throws<ArgumentException>(()=>PrefabComplexNative.VerifyPreviewHash(plan,null,true));
        Assert.Throws<ArgumentException>(()=>PrefabComplexNative.VerifyPreviewHash(plan,"invalid",false));
        Assert.Throws<InvalidDataException>(()=>PrefabComplexNative.VerifyPreviewHash(plan,new string('0',64),true));
        Assert.Throws<InvalidDataException>(()=>PrefabComplexNative.Prepare(plan with { Vmf = plan.Vmf.Replace("p_relay","changed") }));
    }

    private static PrefabComplexPrepared Plan() => PrefabComplexPlan.Create(Source(),"p",Vector3.Zero,new(3,5,7));
    private static string Source() => PrefabVmfTests.Map(PrefabVmfTests.Box(10),
        PrefabVmfTests.Entity(30,"door") + PrefabVmfTests.Entity(40,"relay", extra:"connections { \"OnTrigger\" \"door,Enable,,0,-1\" }"));
}
