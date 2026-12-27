using System.Numerics;
using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public sealed class SceneCullingTests
{
    private static SceneView View(int size = 65) => new(new(0, 0, 10), Vector3.Zero, size, size, 90, 1, 100);
    private static SceneTriangle Triangle(Vector3 offset) => new(10, 11, 12, "test/material",
        new Vector3(-2, -2, 0) + offset, new Vector3(2, -2, 0) + offset, new Vector3(0, 2, 0) + offset);

    [Theory]
    [InlineData(-100, 0, 0)]
    [InlineData(100, 0, 0)]
    [InlineData(0, -100, 0)]
    [InlineData(0, 100, 0)]
    [InlineData(0, 0, 11)]
    [InlineData(0, 0, -100)]
    public void FullyOutsideTrianglesPreserveVisibleIdsAndDepth(float x, float y, float z)
    {
        var image = SceneRenderer.Render([Triangle(new(x, y, z)), Triangle(Vector3.Zero)], View(),
            cancellationToken: TestContext.Current.CancellationToken);
        var center = image.Pick(32, 32)!;
        Assert.Equal(10, center.SolidId);
        Assert.Equal(11, center.SideId);
        Assert.Equal(12, center.EntityId);
        Assert.Equal(1, center.TriangleIndex);
        Assert.Equal(10, center.Depth, .001);
        Assert.True(center.Position.Length() < .001f);
        Assert.Null(image.Pick(0, 0));
    }

    [Fact]
    public void MultiPlaneClipKeepsTheVisibleCenterAndOriginalSurfaceNormal()
    {
        var triangle = new SceneTriangle(20, 21, null, "cut", new(-100, -100, 0), new(100, -100, 0), new(0, 100, 0));
        var image = SceneRenderer.Render([triangle], View() with { ClipMin = new(-2, -2, -1), ClipMax = new(2, 2, 1) },
            cancellationToken: TestContext.Current.CancellationToken);
        var center = image.Pick(32, 32)!;
        Assert.Equal(21, center.SideId);
        Assert.Equal(Vector3.UnitZ, center.Normal);
        Assert.Equal(10, center.Depth, .001);
        Assert.Null(image.Pick(22, 32));
        Assert.Null(image.Pick(42, 32));
        Assert.Null(image.Pick(32, 22));
        Assert.Null(image.Pick(32, 42));
        Assert.NotNull(image.Pick(27, 32));
        Assert.NotNull(image.Pick(37, 32));
    }

    [Fact]
    public void OffscreenMapGeometryDoesNotAllocatePerTriangleClippingBuffers()
    {
        var source = Enumerable.Repeat(Triangle(new(1000, 0, 0)), 8192).ToArray();
        var view = View(16);
        _ = SceneRenderer.Render(source, view, cancellationToken: TestContext.Current.CancellationToken);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var image = SceneRenderer.Render(source, view, cancellationToken: TestContext.Current.CancellationToken);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 256_000, $"Offscreen scene allocated {allocated:N0} bytes.");
        Assert.All(image.Colors, color => Assert.Equal(0x152330u, color));
        Assert.Null(image.Pick(8, 8));
    }

    [Fact]
    public void SolidMaterialRenderingDoesNotAllocateForEachPixel()
    {
        var triangle = new SceneTriangle(1, 2, null, "lowercase/material", new(-100, -100, 0), new(100, -100, 0), new(0, 100, 0));
        var view = View(128);
        _ = SceneRenderer.Render([triangle], view, cancellationToken: TestContext.Current.CancellationToken);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var image = SceneRenderer.Render([triangle], view, cancellationToken: TestContext.Current.CancellationToken);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 400_000, $"Material rendering allocated {allocated:N0} bytes.");
        Assert.Equal(2, image.Pick(64, 64)!.SideId);
    }

    [Fact]
    public void RepeatedMaterialDoesNotAllocateForEveryVisibleTriangle()
    {
        var source = Enumerable.Repeat(Triangle(Vector3.Zero), 8192).ToArray();
        var view = View(16);
        _ = SceneRenderer.Render(source, view, cancellationToken: TestContext.Current.CancellationToken);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var image = SceneRenderer.Render(source, view, cancellationToken: TestContext.Current.CancellationToken);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 256_000, $"Repeated material allocated {allocated:N0} bytes.");
        Assert.Equal(11, image.Pick(8, 8)!.SideId);
    }
}
