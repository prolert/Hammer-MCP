using HammerMcp.Core.Images;

namespace HammerMcp.Tests;

public class ViewportFrameContentTests
{
    [Theory]
    [InlineData(0x000000u)]
    [InlineData(0xffffffu)]
    [InlineData(0x808080u)]
    public void UniformCameraSurfaceIsBlank(uint color) => Assert.True(Blank((_, _) => color));

    [Fact]
    public void WhiteDesktopWithTinyTopLeftAndBorderArtifactsIsBlank()
    {
        // Inactive desktop with a nearly empty camera pane.
        Assert.True(Blank((x, y) => x < 16 && y < 10 ? 0u :
            x < 4 || y < 2 || x >= 497 || y >= 307 ? 0xa1a1a1u : 0xffffffu));
        // One scaled chrome artifact inside the old 2px/32px crop must not make it a usable frame.
        Assert.True(Blank((x, y) => x == 3 && y == 45 ? 0u : 0xffffffu));
    }

    [Fact]
    public void NearWhiteCaptureNoiseDoesNotCountAsSceneContent() =>
        Assert.True(Blank((x, y) => (x + y) % 31 == 0 ? 0xfafafau : 0xffffffu));

    [Fact]
    public void AlmostWhiteSurfaceWithThinLeftoverGrayLineIsBlank()
    {
        // A stale horizontal desktop line is not enough rendered scene content to inspect.
        Assert.True(Blank((_, y) => y is >= 150 and <= 153 ? 0xa1a1a1u : 0xffffffu));
        Assert.True(Blank((_, y) => y is 135 or 136 or 159 or 160 or 194 or 195 ? 0xa1a1a1u : 0xffffffu));
        Assert.False(Blank((_, y) => y is >= 150 and <= 170 ? 0xa1a1a1u : 0xffffffu));
    }

    [Fact]
    public void BlackDesktopWithSparseEdgeArtifactsIsBlank() =>
        Assert.True(Blank((x, y) => x == 3 && y == 45 ? 0xffffffu : 0u));

    [Fact]
    public void DarkGeometryAndSinglePixelWireframesRemainUsable()
    {
        Assert.False(Blank((x, y) => x == 251 && y is > 60 and < 240 ? 0x010101u : 0u));
        Assert.False(Blank((x, y) => x == 10 && y is > 60 and < 240 ? 0x010101u : 0u));
        Assert.False(Blank((x, y) => x == 490 && y is > 60 and < 240 ? 0x010101u : 0u));
        Assert.False(Blank((x, y) => y == 40 && x is > 60 and < 240 ? 0x010101u : 0u));
        Assert.False(Blank((x, y) => (x + y) % 2 == 0 ? 0x010203u : 0x020304u));
        Assert.False(Blank((x, y) => x == 251 && y == 150 ? 0xff0000u : 0u));
    }

    [Fact]
    public void AlphaPaddingDoesNotTurnAFlatRgbFrameIntoContent() =>
        Assert.True(Blank((x, y) => ((uint)((x + y) & 255) << 24) | 0xffffffu));

    [Fact]
    public void OrthographicViewsBypassCameraBlanknessFilter()
    {
        Assert.False(Blank((_, _) => 0u, camera: false));
        Assert.False(Blank((_, _) => 0xffffffu, camera: false));
    }

    [Fact]
    public void IncompleteOrMalformedRowsCannotProduceAValidResult()
    {
        var content = new ViewportFrameContent(100, 100);
        Assert.Throws<InvalidOperationException>(() => content.IsBlank());
        Assert.Throws<ArgumentException>(() => content.AddRow(new uint[99]));
    }

    private static bool Blank(Func<int, int, uint> color, bool camera = true)
    {
        const int width = 500, height = 309;
        var content = new ViewportFrameContent(width, height);
        var row = new uint[width];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++) row[x] = color(x, y);
            content.AddRow(row);
        }
        return content.IsBlank(camera);
    }
}
