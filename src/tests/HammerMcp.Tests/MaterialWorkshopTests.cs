using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Text;
using HammerMcp.Core.Assets;
using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public sealed class MaterialWorkshopTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "material-workshop-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void ReplacingFaceMaterialPreservesEveryOtherByteIncludingDisplacementAndComments()
    {
        string source = Map();
        var result = MaterialWorkshop.ReplaceMaterial(source, [11], "materials/new/floor.vmt");
        Assert.Equal(source.Replace("\"old/floor\"", "\"new/floor\"", StringComparison.Ordinal), result.Text);
        Assert.Equal(new[] { 11 }, result.Report.SideIds);
        Assert.Equal(1, result.Report.ChangedFaces);
    }

    [Fact]
    public void AbsoluteRotationScaleAndShiftChangeOnlySelectedTextureFields()
    {
        var result = MaterialWorkshop.Align(Map(), [11], rotation: 90, scaleU: .5f, scaleV: .125f, shiftU: 8, shiftV: -4);
        var face = Assert.Single(MaterialWorkshop.Inspect(result.Text), f => f.SideId == 11);
        Assert.Equal("[0 1 0 8] 0.5", face.UAxis);
        Assert.Equal("[1 0 0 -4] 0.125", face.VAxis);
        Assert.Equal("90", face.Rotation);
        Assert.Equal(Map().Replace("\"[1 0 0 0] 0.25\"", "\"[0 1 0 8] 0.5\"", StringComparison.Ordinal)
            .Replace("\"[0 -1 0 0] 0.25\"", "\"[1 0 0 -4] 0.125\"", StringComparison.Ordinal)
            .Replace("\"rotation\" \"0\"", "\"rotation\" \"90\"", StringComparison.Ordinal), result.Text);
    }

    [Fact]
    public void SampleAlignmentCopiesWorldUvAndCanCopyMaterial()
    {
        var result = MaterialWorkshop.Align(Map(), [12], referenceSideId: 11, copyMaterial: true, rotateToFace: false);
        var face = Assert.Single(MaterialWorkshop.Inspect(result.Text), f => f.SideId == 12);
        Assert.Equal("[1 0 0 0] 0.25", face.UAxis);
        Assert.Equal("[0 -1 0 0] 0.25", face.VAxis);
        Assert.Equal("old/floor", face.Material);
        Assert.Equal(2, MaterialWorkshop.Inspect(result.Text).Count);
    }

    [Fact]
    public void FaceAlignmentRotatesTheSampleAxesOntoPerpendicularTarget()
    {
        var result = MaterialWorkshop.Align(Map(), [12], referenceSideId: 11, rotateToFace: true);
        var face = Assert.Single(MaterialWorkshop.Inspect(result.Text), f => f.SideId == 12);
        Assert.Equal("[0 0 -1 0] 0.25", face.UAxis);
        Assert.Equal("[0 -1 0 0] 0.25", face.VAxis);
    }

    [Fact]
    public void BatchRejectsUnknownDuplicateIdsAndInvalidNumbersWithoutReturningPartialEdits()
    {
        Assert.Throws<ArgumentException>(() => MaterialWorkshop.Align(Map(), [11, 999], rotation: 45));
        Assert.Throws<ArgumentException>(() => MaterialWorkshop.Align(Map(), [11, 11], rotation: 45));
        Assert.Throws<ArgumentException>(() => MaterialWorkshop.Align(Map(), [11], scaleU: 0));
        Assert.Throws<ArgumentException>(() => MaterialWorkshop.Align(Map(), [11], shiftV: float.NaN));
        Assert.Throws<ArgumentException>(() => MaterialWorkshop.ReplaceMaterial(Map(), [11], "../private"));
        Assert.Throws<ArgumentException>(() => MaterialWorkshop.ReplaceMaterial(Map(), [11], "materials/a.vtf"));
        Assert.Throws<InvalidDataException>(() => MaterialWorkshop.ReplaceMaterial(Map().Replace("\"12\"", "\"11\"", StringComparison.Ordinal), [11], "new/floor"));
    }

    [Fact]
    public void NoOpAlignmentRetainsOriginalFormatting()
    {
        var result = MaterialWorkshop.Align(Map(), [11], rotation: 0, scaleU: .25f, shiftU: 0);
        Assert.Equal(Map(), result.Text);
        Assert.Equal(0, result.Report.ChangedFaces);
    }

    [Fact]
    public void SmallExplicitShiftsAreNotRoundedToZero()
    {
        var result = MaterialWorkshop.Align(Map(), [11], shiftU: .0000005f);
        string axis = Assert.Single(MaterialWorkshop.Inspect(result.Text), f => f.SideId == 11).UAxis!;
        Assert.Equal(.0000005f, float.Parse(axis.Replace('[', ' ').Replace(']', ' ').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[3], CultureInfo.InvariantCulture));
    }

    [Fact]
    public void RotationRetainsNonzeroShortTextureAxes()
    {
        string source = Map().Replace("[1 0 0 0]", "[0.0000011 0 0 0]", StringComparison.Ordinal);
        var result = MaterialWorkshop.Align(source, [11], rotation: 45);
        string axis = Assert.Single(MaterialWorkshop.Inspect(result.Text), f => f.SideId == 11).UAxis!;
        var values = axis.Replace('[', ' ').Replace(']', ' ').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(s => float.Parse(s, CultureInfo.InvariantCulture)).ToArray();
        Assert.InRange(new Vector3(values[0], values[1], values[2]).Length(), .00000109f, .00000111f);
    }

    [Fact]
    public void BrowserPagesHaveStablePathIdsAndTexturePngWithBoundedScan()
    {
        Asset("materials/z.vmt", Encoding.UTF8.GetBytes("UnlitGeneric { \"$basetexture\" \"pixels\" }"));
        Asset("materials/a.vmt", Encoding.UTF8.GetBytes("UnlitGeneric { \"$basetexture\" \"pixels\" }"));
        Asset("materials/pixels.vtf", Vtf());
        var resolver = new AssetResolver([_root]);
        var page = MaterialWorkshopBrowser.Browse(resolver, kind: "materials", limit: 1, thumbnailSize: 64, columns: 1, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("materials/a.vmt", Assert.Single(page.Entries).Id);
        Assert.False(page.Entries[0].Fallback);
        Assert.Equal(1, page.NextOffset);
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, page.Png[..8]);
        Assert.Equal(page.Width, BinaryPrimitives.ReadInt32BigEndian(page.Png.AsSpan(16)));
        var next = MaterialWorkshopBrowser.Browse(resolver, kind: "materials", offset: 1, limit: 1, thumbnailSize: 64, columns: 1, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("materials/z.vmt", Assert.Single(next.Entries).Id);
        Assert.Null(next.NextOffset);
        Assert.True(MaterialWorkshopBrowser.Browse(resolver, maxScan: 1, cancellationToken: TestContext.Current.CancellationToken).Truncated);
    }

    [Fact]
    public void BrowserDecodesStandaloneVtfAndReportsUnsupportedModelsExplicitly()
    {
        Asset("materials/pixels.vtf", Vtf());
        Asset("models/missing.mdl", [1, 2, 3]);
        var resolver = new AssetResolver([_root]);
        var texture = SceneAssets.TextureFile("materials/pixels.vtf", resolver);
        Assert.False(texture.Fallback);
        Assert.Equal(0xff0000u, texture.Sample(0, 0));
        var page = MaterialWorkshopBrowser.Browse(resolver, limit: 2, thumbnailSize: 64, columns: 2, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, page.Entries.Count);
        Assert.False(page.Entries[0].Fallback);
        Assert.True(page.Entries[1].Fallback);
        Assert.NotEmpty(page.Entries[1].Warnings);
        Assert.Throws<ArgumentOutOfRangeException>(() => MaterialWorkshopBrowser.Browse(resolver, limit: 1000, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentOutOfRangeException>(() => MaterialWorkshopBrowser.Browse(resolver, thumbnailSize: 1000, cancellationToken: TestContext.Current.CancellationToken));
    }

    private static string Map() => """
        // side { "material" "do/not/change" }
        world
        {
            "id" "1"
            solid
            {
                "id" "10"
                side
                {
                    "id" "11"
                    "plane" "(0 0 0) (128 0 0) (128 128 0)"
                    "material" "old/floor"
                    "uaxis" "[1 0 0 0] 0.25"
                    "vaxis" "[0 -1 0 0] 0.25"
                    "rotation" "0"
                    dispinfo { "power" "2" offsets { "row0" "0 0 0 1 2 3" } unknown { "quoted" "brace } and \" quote" } }
                }
                side
                {
                    "id" "12"
                    "plane" "(0 0 0) (0 128 0) (0 128 128)"
                    "material" "old/wall"
                    "uaxis" "[0 1 0 16] 0.5"
                    "vaxis" "[0 0 -1 32] 0.5"
                    "rotation" "15"
                }
            }
        }
        """;

    private void Asset(string path, byte[] bytes)
    {
        var file = Path.Combine(_root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, bytes);
    }

    private static byte[] Vtf()
    {
        var bytes = new byte[84];
        "VTF\0"u8.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), 7);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8), 2);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(12), 80);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(16), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(18), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(24), 1);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(57), -1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(63), 1);
        bytes[56] = 1;
        bytes[80] = 255; bytes[83] = 255;
        return bytes;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
