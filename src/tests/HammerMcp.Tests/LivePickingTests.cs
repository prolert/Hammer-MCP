using System.Numerics;
using System.Text;
using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public sealed class LivePickingTests
{
    [Fact]
    public void LayersReportTouchingSurfacesOncePerSideAndKeepTheDistanceLimit()
    {
        var scene = LiveScene.Decode(null, "stack", false, 1, 0, 1, "", Bytes(w =>
        {
            w.Write(1); w.Write(44); w.Write(0); w.Write(0); w.Write(3);
            Face(w, 45, false, 19);
            Face(w, 46, false, 19);
            Face(w, 47, false, 0);
        }));
        var picker = MapPicking.FromLive(scene, EmptyTerrain());
        var eye = new Vector3(2, 2, 60);
        var hits = picker.PickLayers(eye, -Vector3.UnitZ);
        Assert.Equal(3, hits.Count);
        Assert.Equal([45, 46, 47], hits.Select(h => h.SideId).Order());
        Assert.Equal(picker.Pick(eye, -Vector3.UnitZ)!.SideId, hits[0].SideId);
        Assert.Equal(2, picker.PickLayers(eye, -Vector3.UnitZ, maxDistance: 45).Count);
        Assert.Single(picker.PickLayers(eye, -Vector3.UnitZ, layers: 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => picker.PickLayers(eye, -Vector3.UnitZ, layers: 33));
    }

    [Fact]
    public void LivePolygonAndUvAreUsedWithoutRebuildingThePlaneHull()
    {
        var picker = MapPicking.FromLive(Scene(), EmptyTerrain());
        var hit = picker.Pick(new(2, 2, 60), -Vector3.UnitZ);
        Assert.NotNull(hit);
        Assert.Equal(45, hit.SideId);
        Assert.Equal(44, hit.SolidId);
        Assert.Equal(new Vector3(2, 2, 19), hit.Position);
        Assert.True(hit.Normal.Z > .999f);
        Assert.Null(picker.Pick(new(20, 20, 60), -Vector3.UnitZ));
        var mesh = SceneGeometry.FromPicker(picker);
        Assert.Equal(2, mesh.Count);
        Assert.All(mesh, t => Assert.Equal(7, t.UOffset));
        Assert.Equal(new Vector3(0, 0, 19), Assert.Single(picker.Solids).Min);
    }

    [Fact]
    public void DisplacementSupportSidesAreAbsentAndGridCoordinatesAreLive()
    {
        var scene = Scene(displacement: true, support: true);
        var picker = MapPicking.FromLive(scene, Terrain());
        var hit = picker.Pick(new(2, 2, 60), -Vector3.UnitZ);
        Assert.NotNull(hit);
        Assert.True(hit.Displacement);
        Assert.Equal(new Vector3(2, 2, 25), hit.Position);
        Assert.True(hit.Normal.Z > .999f);
        Assert.Single(Assert.Single(picker.Solids).Faces);
        Assert.Null(picker.Pick(new(2, 2, 20), -Vector3.UnitZ));
        Assert.Equal(32, SceneGeometry.FromPicker(picker).Count);
        var tile = Terrain().Faces[45];
        Assert.Equal(SceneGeometry.Grid(tile).SelectMany(t => new[] { t.A, t.B, t.C }),
            SceneGeometry.GridVertices(tile));
    }

    [Fact]
    public void HiddenBrushesAndGridFlagsAreFilteredIndependently()
    {
        Assert.Empty(MapPicking.FromLive(Scene(hidden: true), EmptyTerrain()).Solids);
        Assert.Single(MapPicking.FromLive(Scene(hidden: true), EmptyTerrain(), true).Solids);
        Assert.Empty(MapPicking.FromLive(Scene(displacement: true), Terrain(flags: 2)).Solids);
        Assert.Single(MapPicking.FromLive(Scene(displacement: true), Terrain(flags: 2), true).Solids);
    }

    [Fact]
    public void MismatchedGridOwnerOrSideCannotBecomeAHit()
    {
        Assert.Throws<InvalidDataException>(() => MapPicking.FromLive(Scene(displacement: true), EmptyTerrain()));
        Assert.Throws<InvalidDataException>(() => MapPicking.FromLive(Scene(), Terrain()));
        Assert.Throws<InvalidDataException>(() => MapPicking.FromLive(Scene(displacement: true), Terrain(brush: 72)));
        Assert.Throws<InvalidDataException>(() => MapPicking.FromLive(Scene(displacement: true), Terrain(side: 99)));
        Assert.Throws<InvalidDataException>(() => MapPicking.FromLive(Scene(hidden: true), Terrain()));
    }

    private static NativeTerrain EmptyTerrain() => NativeTerrain.Decode(null, "none", false, 0, 0, "", "");
    private static NativeTerrain Terrain(int brush = 44, int side = 45, int flags = 3) =>
        NativeTerrain.Decode(null, "terrain", false, 1, 1, "", Bytes(w =>
        {
            w.Write(side); w.Write(brush); w.Write(2); w.Write(flags); Text(w, "dev/test");
            for (int row = 0; row < 5; ++row)
                for (int col = 0; col < 5; ++col)
                {
                    Vector(w, col, row, 0); Vector(w, col, row, 25); w.Write(0f);
                }
        }));

    private static LiveScene Scene(bool displacement = false, bool hidden = false, bool support = false) =>
        LiveScene.Decode(null, "scene", false, 1, 0, 1, "", Bytes(w =>
        {
            w.Write(1); w.Write(44); w.Write(hidden ? 1 : 0); w.Write(0); w.Write(support ? 2 : 1);
            Face(w, 45, displacement, 19);
            if (support) Face(w, 46, false, 0);
        }));

    private static void Face(BinaryWriter w, int side, bool displacement, float polygonHeight)
    {
        w.Write(side); w.Write(displacement ? 1 : 0); Text(w, "dev/test");
        // The live polygon is intentionally away from these plane points.
        Vector(w, 0, 4, 0); Vector(w, 4, 4, 0); Vector(w, 4, 0, 0);
        foreach (float f in new float[] { 1, 0, 0, 7, .25f, 0, -1, 0, 3, .5f }) w.Write(f);
        w.Write(4);
        Vector(w, 0, 4, polygonHeight); Vector(w, 4, 4, polygonHeight);
        Vector(w, 4, 0, polygonHeight); Vector(w, 0, 0, polygonHeight);
    }

    private static string Bytes(Action<BinaryWriter> write)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, true);
        write(writer);
        return Convert.ToHexString(buffer.ToArray());
    }
    private static void Text(BinaryWriter w, string text) { var bytes = Encoding.UTF8.GetBytes(text); w.Write(bytes.Length); w.Write(bytes); }
    private static void Vector(BinaryWriter w, float x, float y, float z) { w.Write(x); w.Write(y); w.Write(z); }
}
