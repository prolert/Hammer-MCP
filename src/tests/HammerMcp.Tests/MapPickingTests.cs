using System.Numerics;
using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public class MapPickingTests
{
    [Fact]
    public void PaintRayCanDetectCoincidentFaces()
    {
        var picker = MapPicking.Create(Read(Box(2) + Box(3)));
        var hit = picker.Pick(new(32, 32, 256), -Vector3.UnitZ)!;
        var other = picker.Pick(new(32, 32, 256), -Vector3.UnitZ, hit.Distance + .25f, excludeSideId: hit.SideId);
        Assert.NotNull(other);
        Assert.NotEqual(hit.SideId, other.SideId);
        Assert.Equal(hit.Position, other.Position);
    }

    [Fact]
    public void PicksNearestVisibleSolidAndKeepsFaceId()
    {
        var picker = MapPicking.Create(Read(Box(2) + Box(3, 100)));
        var hit = picker.Pick(new(32, 32, 256), -Vector3.UnitZ)!;
        Assert.Equal(3, hit.SolidId);
        Assert.Equal(30, hit.SideId);
        Assert.Equal(92, hit.Distance, .02);
        Assert.Equal(164, hit.Position.Z, .02);
        Assert.True(Vector3.Dot(hit.Normal, Vector3.UnitZ) > .999f);
        Assert.Null(picker.Pick(new(300, 300, 256), -Vector3.UnitZ));
        Assert.Null(picker.Pick(new(32, 32, 256), -Vector3.UnitZ, 80));
    }

    [Fact]
    public void DisplacementHasItsOwnSideAndDoesNotExposeTheSupportHull()
    {
        // Give the displaced top the highest ID so it is last after VMF sorting.
        var box = Box(2).Replace("\"id\" \"20\"", "\"id\" \"299\"");
        var at = box.IndexOf("}\n", StringComparison.Ordinal);
        var picker = MapPicking.Create(Read(box.Insert(at, Displacement(12))));
        var hit = picker.Pick(new(20, 20, 150), -Vector3.UnitZ)!;
        Assert.True(hit.Displacement);
        Assert.Equal(299, hit.SideId);
        Assert.Equal(76, hit.Position.Z, .02);
        Assert.True(Vector3.Dot(hit.Normal, Vector3.UnitZ) > .999f);
        Assert.NotNull(hit.Triangle);
        Assert.Equal(3, hit.Triangle!.Length);
        Assert.Null(picker.Pick(new(-10, 32, 32), Vector3.UnitX));
        Assert.Null(picker.Pick(new(20, 20, 70), -Vector3.UnitZ));
    }

    [Fact]
    public void ScreenRayUsesSourceRightAndAspectRatio()
    {
        Assert.Equal(Vector3.UnitX, MapPicking.ScreenDirection(Vector3.UnitX, .5f, .5f, 90, 2));
        var right = MapPicking.ScreenDirection(Vector3.UnitX, 1, .5f, 90, 2);
        Assert.True(right.Y < 0 && MathF.Abs(right.Z) < .001f);
        var top = MapPicking.ScreenDirection(Vector3.UnitX, .5f, 0, 90, 2);
        Assert.Equal(.5, top.Z / top.X, .001);
        Assert.Throws<ArgumentException>(() => MapPicking.ScreenDirection(Vector3.UnitZ, .6f, .5f, 90, 2));
        Assert.Equal(Vector3.UnitZ, MapPicking.ScreenDirection(Vector3.UnitZ, .5f, .5f, 90, 2));
    }

    [Fact]
    public void RejectsInvalidRaysAndDoesNotGuessSelectionAmongCoincidentBrushes()
    {
        var picker = MapPicking.Create(Read(Box(2) + Box(3)));
        Assert.Throws<ArgumentException>(() => picker.Pick(new(float.NaN, 0, 0), Vector3.UnitX));
        Assert.Throws<ArgumentException>(() => picker.Pick(Vector3.Zero, Vector3.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => MapPicking.ScreenDirection(Vector3.UnitX, 1.1f, 0, 90, 2));
        Assert.Equal(2, picker.MatchBounds(Vector3.Zero, new(64)).Count);
        Assert.Empty(picker.MatchBounds(Vector3.Zero, new(63)));
    }

    [Fact]
    public void HiddenBrushesAreOptIn()
    {
        var map = Read("hidden\n{\n" + Box(2) + "}\n");
        Assert.Null(MapPicking.Create(map).Pick(new(32, 32, 128), -Vector3.UnitZ));
        Assert.NotNull(MapPicking.Create(map, true).Pick(new(32, 32, 128), -Vector3.UnitZ));
    }

    [Fact]
    public void DuplicateIdsAreNeverReportedAsVerifiedIds()
    {
        var picker = MapPicking.Create(Read(Box(2) + Box(2, 100)));
        Assert.Equal(2, picker.SkippedSolids);
        Assert.Null(picker.Pick(new(32, 32, 256), -Vector3.UnitZ));
        picker = MapPicking.Create(Read(Box(2) + Box(3, 100).Replace("\"id\" \"30\"", "\"id\" \"20\"")));
        Assert.Equal(2, picker.SkippedSolids);
    }

    private static VmfBrushSnapshot Read(string solids) => VmfBrushSnapshot.Parse(new StringReader(
        "versioninfo\n{\n\"mapversion\" \"1\"\n}\nworld\n{\n\"id\" \"1\"\n\"classname\" \"worldspawn\"\n" + solids + "}\n"));

    private static string Displacement(float height)
    {
        string Rows(string name, string value) => name + "\n{\n" + string.Concat(Enumerable.Range(0, 5).Select(r =>
            $"\"row{r}\" \"{string.Join(' ', Enumerable.Repeat(value, 5))}\"\n")) + "}\n";
        return "dispinfo\n{\n\"power\" \"2\"\n\"startposition\" \"[0 0 64]\"\n" +
            Rows("normals", "0 0 1") + Rows("distances", height.ToString(System.Globalization.CultureInfo.InvariantCulture)) + "}\n";
    }

    private static string Box(int id, int z = 0)
    {
        string[] planes =
        [
            $"(0 64 {z + 64}) (64 64 {z + 64}) (64 0 {z + 64})", $"(0 0 {z}) (64 0 {z}) (64 64 {z})",
            $"(0 64 {z + 64}) (0 0 {z + 64}) (0 0 {z})", $"(64 64 {z}) (64 0 {z}) (64 0 {z + 64})",
            $"(64 64 {z + 64}) (0 64 {z + 64}) (0 64 {z})", $"(64 0 {z}) (0 0 {z}) (0 0 {z + 64})",
        ];
        return $"solid\n{{\n\"id\" \"{id}\"\n" + string.Concat(planes.Select((p, i) =>
            $"side\n{{\n\"id\" \"{id * 10 + i}\"\n\"plane\" \"{p}\"\n\"material\" \"brick/wall\"\n}}\n")) + "}\n";
    }
}
