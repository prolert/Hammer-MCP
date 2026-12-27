using System.Buffers.Binary;
using System.Numerics;
using HammerMcp.Core.Assets;
using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public sealed class SceneAssetsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("hammer-scene-assets").FullName;

    [Fact]
    public void MissingModelsAreReportedWithoutInventingGeometry()
    {
        var path = Path.Combine(_root, "scene.vmf");
        File.WriteAllText(path, "world\n{\n\"id\" \"1\"\n\"classname\" \"worldspawn\"\n}\nentity\n{\n\"id\" \"10\"\n\"classname\" \"prop_static\"\n\"origin\" \"1 2 3\"\n\"model\" \"models/missing.mdl\"\n}\n");
        var result = SceneAssets.Models(path, new AssetResolver([_root]));
        Assert.Empty(result.Triangles);
        Assert.NotEmpty(result.Warnings);
    }

    [Fact]
    public void ModelTrianglesUseRealStudioGeometryWorldTransformAndEntityIds()
    {
        var (mdl, vvd, vtx) = Model();
        Asset("models/triangle.mdl", mdl);
        Asset("models/triangle.vvd", vvd);
        Asset("models/triangle.dx90.vtx", vtx);
        var path = Path.Combine(_root, "scene.vmf");
        var entity = "entity\n{\n\"id\" \"10\"\n\"classname\" \"prop_static\"\n\"origin\" \"10 20 30\"\n\"modelscale\" \"2\"\n\"model\" \"models/triangle.mdl\"\n}\n";
        File.WriteAllText(path, "world\n{\n\"id\" \"1\"\n\"classname\" \"worldspawn\"\n}\n" + entity);
        var result = SceneAssets.Models(path, new AssetResolver([_root]));
        var triangle = Assert.Single(result.Triangles);
        Assert.Empty(result.Warnings);
        Assert.Equal(10, triangle.EntityId);
        Assert.Equal(new Vector3(10, 20, 30), triangle.A);
        Assert.Equal(new Vector3(12, 20, 30), triangle.B);
        Assert.Equal(new Vector3(10, 22, 30), triangle.C);
        File.AppendAllText(path, entity.Replace("\"10\"", "\"11\""));
        result = SceneAssets.Models(path, new AssetResolver([_root]), maxTriangles: 1);
        Assert.Single(result.Triangles);
        Assert.NotEmpty(result.Warnings);
    }

    [Fact]
    public void OverflowingModelTransformCannotAddNonfiniteSceneGeometry()
    {
        var (mdl, vvd, vtx) = Model();
        BinaryPrimitives.WriteInt32LittleEndian(vvd.AsSpan(128), BitConverter.SingleToInt32Bits(2));
        Asset("models/triangle.mdl", mdl); Asset("models/triangle.vvd", vvd); Asset("models/triangle.dx90.vtx", vtx);
        var path = Path.Combine(_root, "huge.vmf");
        File.WriteAllText(path, "world\n{\n\"id\" \"1\"\n}\nentity\n{\n\"id\" \"10\"\n\"classname\" \"prop_static\"\n\"origin\" \"0 0 0\"\n\"modelscale\" \"3.4E+38\"\n\"model\" \"models/triangle.mdl\"\n}\n");
        var result = SceneAssets.Models(path, new AssetResolver([_root]));
        Assert.Empty(result.Triangles);
        Assert.NotEmpty(result.Warnings);
    }

    [Fact]
    public void TextureReadsVmtBaseTextureAndRepeatsRgbSamples()
    {
        Asset("materials/test.vmt", System.Text.Encoding.UTF8.GetBytes("LightmappedGeneric\n{\n\"$basetexture\" \"pixels\"\n}\n"));
        Asset("materials/pixels.vtf", Vtf(2, 2, 0, [255, 0, 0, 255, 0, 255, 0, 255, 0, 0, 255, 255, 255, 255, 255, 255]));
        var texture = SceneAssets.Texture("test", new AssetResolver([_root]));
        Assert.False(texture.Fallback);
        Assert.Equal(0xff0000u, texture.Sample(0, 0));
        Assert.Equal(0x00ff00u, texture.Sample(.75f, 0));
        Assert.Equal(0x0000ffu, texture.Sample(0, .75f));
        Assert.Equal(0x00ff00u, texture.Sample(-.25f, 0));
    }

    [Fact]
    public void Dxt1BlockDecodesItsEndpointColor()
    {
        Asset("materials/block.vmt", System.Text.Encoding.UTF8.GetBytes("UnlitGeneric { \"$basetexture\" \"block\" }"));
        Asset("materials/block.vtf", Vtf(4, 4, 13, [0, 248, 0, 0, 0, 0, 0, 0]));
        var texture = SceneAssets.Texture("block", new AssetResolver([_root]));
        Assert.False(texture.Fallback);
        Assert.All(texture.Rgb, p => Assert.Equal(0xff0000u, p));
    }

    [Fact]
    public void UnsupportedOrMalformedTexturesReturnVisibleFallbacks()
    {
        var resolver = new AssetResolver([_root]);
        var missing = SceneAssets.Texture("missing", resolver);
        Assert.True(missing.Fallback);
        Assert.NotEqual(0u, missing.Rgb[0]);
        Asset("materials/bad.vmt", System.Text.Encoding.UTF8.GetBytes("UnlitGeneric { \"$basetexture\" \"bad\" }"));
        Asset("materials/bad.vtf", [1, 2, 3]);
        Assert.True(SceneAssets.Texture("bad", resolver).Fallback);
        Assert.True(SceneAssets.Texture("../private", resolver).Fallback);
        Assert.True(SceneAssets.Texture("C:/private", resolver).Fallback);
    }

    [Fact]
    public void TextureDownsamplingRetainsOriginalUvDimensions()
    {
        Asset("materials/large.vmt", System.Text.Encoding.UTF8.GetBytes("UnlitGeneric { \"$basetexture\" \"large\" }"));
        Asset("materials/large.vtf", Vtf(8, 8, 0, Enumerable.Repeat((byte)255, 8 * 8 * 4).ToArray()));
        var texture = SceneAssets.Texture("large", new AssetResolver([_root]), maxSize: 2);
        Assert.Equal(2, texture.Width);
        Assert.Equal(2, texture.Height);
        Assert.Equal(8, texture.SourceWidth);
        Assert.Equal(8, texture.SourceHeight);
        Assert.Equal(4, texture.Rgb.Length);
    }

    private void Asset(string path, byte[] bytes)
    {
        var file = Path.Combine(_root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, bytes);
    }

    private static byte[] Vtf(int width, int height, int format, byte[] image)
    {
        var bytes = new byte[80 + image.Length];
        "VTF\0"u8.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), 7);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8), 2);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(12), 80);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(16), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(18), (ushort)height);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(24), 1);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(52), format);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(57), -1);
        bytes[56] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(63), 1);
        image.CopyTo(bytes, 80);
        return bytes;
    }

    private static (byte[] Mdl, byte[] Vvd, byte[] Vtx) Model()
    {
        var mdl = new byte[520];
        var vvd = new byte[208];
        var vtx = new byte[158];
        static void Int(byte[] b, int at, int value) => BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(at), value);
        static void Short(byte[] b, int at, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(at), value);
        "IDST"u8.CopyTo(mdl); Int(mdl, 4, 48); Int(mdl, 152, 16); Int(mdl, 232, 1); Int(mdl, 236, 240);
        Int(mdl, 244, 1); Int(mdl, 248, 1); Int(mdl, 252, 16); Int(mdl, 328, 1); Int(mdl, 332, 148); Int(mdl, 412, 3);
        "IDSV"u8.CopyTo(vvd); Int(vvd, 4, 4); Int(vvd, 16, 3); Int(vvd, 56, 64);
        Int(vvd, 128, BitConverter.SingleToInt32Bits(1));
        Int(vvd, 180, BitConverter.SingleToInt32Bits(1));
        foreach (var vertex in new[] { 64, 112, 160 }) Int(vvd, vertex + 36, BitConverter.SingleToInt32Bits(1));
        Int(vtx, 0, 7); Int(vtx, 28, 1); Int(vtx, 32, 36);
        Int(vtx, 36, 1); Int(vtx, 40, 8); Int(vtx, 44, 1); Int(vtx, 48, 8); Int(vtx, 52, 1); Int(vtx, 56, 12);
        Int(vtx, 64, 1); Int(vtx, 68, 9); Int(vtx, 73, 3); Int(vtx, 77, 25); Int(vtx, 81, 3); Int(vtx, 85, 52);
        Int(vtx, 89, 1); Int(vtx, 93, 58);
        Short(vtx, 102, 0); Short(vtx, 111, 1); Short(vtx, 120, 2);
        Short(vtx, 125, 0); Short(vtx, 127, 1); Short(vtx, 129, 2); Int(vtx, 131, 3); vtx[149] = 1;
        return (mdl, vvd, vtx);
    }

    public void Dispose() => Directory.Delete(_root, true);
}
