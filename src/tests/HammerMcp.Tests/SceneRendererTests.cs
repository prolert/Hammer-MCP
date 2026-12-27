using System.Numerics;
using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public class SceneRendererTests
{
    private static SceneTriangle Plane(int id, float z) => new(id, id + 1, null, "test", new(-6, -6, z), new(6, -6, z), new(0, 6, z));
    private static SceneView View() => new(new(0, 0, 10), Vector3.Zero, 101, 101, 90, .1f, 100);

    [Fact]
    public void NearestRenderedPixelHasExactWorldCoordinatesAndOriginalIds()
    {
        var image = SceneRenderer.Render([Plane(10, 0), Plane(20, 5)], View(), cancellationToken: TestContext.Current.CancellationToken);
        var hit = image.Pick(50, 50)!;
        Assert.Equal(20, hit.SolidId);
        Assert.Equal(21, hit.SideId);
        Assert.True(Vector3.Distance(new(0, 0, 5), hit.Position) < .001f);
        Assert.Equal(5, hit.Depth, .001);
        Assert.Null(image.Pick(0, 0));
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, image.Png[..8]);
    }

    [Fact]
    public void WorldSlabClipsOnlyTheVisibleFragment()
    {
        var image = SceneRenderer.Render([Plane(10, 0), Plane(20, 5)], View() with { ClipMax = new(100, 100, 1) }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(10, image.Pick(50, 50)!.SolidId);
        image = SceneRenderer.Render([Plane(10, 0)], View() with { ClipMin = new(1, -100, -100) }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Null(image.Pick(50, 50));
        Assert.NotNull(image.Pick(65, 50));
    }

    [Fact]
    public void TrianglesCrossingNearPlaneAreClippedWithoutLosingTheirIds()
    {
        var triangle = new SceneTriangle(4, 7, null, "crossing", new(-2, -2, 0), new(2, -2, 0), new(0, 2, 10));
        var image = SceneRenderer.Render([triangle], View() with { Near = 2 }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(image.Pick(50, 60));
        Assert.Equal(7, image.Pick(50, 60)!.SideId);
    }

    [Fact]
    public void LightingAndHighlightingAffectColorWithoutChangingPixelIdentity()
    {
        var normal = SceneRenderer.Render([Plane(10, 0)], View(), cancellationToken: TestContext.Current.CancellationToken);
        var selected = SceneRenderer.Render([Plane(10, 0)], View() with { HighlightIds = [11] }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotEqual(normal.Colors[50 * 101 + 50], selected.Colors[50 * 101 + 50]);
        Assert.Equal(normal.Pick(50, 50)!.Position, selected.Pick(50, 50)!.Position);
    }

    [Fact]
    public void InvalidCamerasAndOversizedBuffersAreRejected()
    {
        Assert.Throws<ArgumentException>(() => SceneRenderer.Render([], View() with { Target = new(0, 0, 10) }, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentOutOfRangeException>(() => SceneRenderer.Render([], View() with { Width = 100000 }, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentException>(() => SceneRenderer.Render([], View() with { Near = 4, Far = 2 }, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void FiniteCameraCoordinatesThatOverflowTheDirectionAreRejected() =>
        Assert.Throws<ArgumentException>(() => SceneRenderer.Render([], View() with { Eye = new(1e38f), Target = new(-1e38f) },
            cancellationToken: TestContext.Current.CancellationToken));

    [Fact]
    public void PerspectiveTextureSamplesUseWorldCoordinatesAndOriginalTextureDimensions()
    {
        var triangle = Plane(10, 0) with
        {
            Texture = new SceneTexture(2, 1, [0xff0000u, 0x00ff00u]) { SourceWidth = 2 },
            UAxis = Vector3.UnitX,
            UScale = 1,
            UOffset = 1.5f
        };
        var frame = SceneRenderer.Render([triangle], View(), cancellationToken: TestContext.Current.CancellationToken);
        var color = frame.Colors[50 * 101 + 50];
        Assert.True(((color >> 8) & 255) > 0);
        Assert.Equal(0u, color & 0xff00ffu);
        Assert.Equal(11, frame.Pick(50, 50)!.SideId);
    }
}
