using HammerMcp.Core.Maps;
using System.Numerics;
using System.Text;

namespace HammerMcp.Tests;

public sealed class NativeTerrainTests
{
    private static string Records(params int[] sides)
    {
        using var buffer = new MemoryStream();
        using var w = new BinaryWriter(buffer, Encoding.UTF8, true);
        foreach (var side in sides)
        {
            w.Write(side); w.Write(side - 1); w.Write(2); w.Write(3);
            byte[] name = Encoding.UTF8.GetBytes("dev/трава");
            w.Write(name.Length); w.Write(name);
            for (int i = 0; i < 25; ++i)
            {
                w.Write((float)(i % 5)); w.Write((float)(i / 5)); w.Write(0f);
                w.Write((float)(i % 5)); w.Write((float)(i / 5)); w.Write(i / 10f); w.Write((float)i);
            }
        }
        return Convert.ToHexString(buffer.ToArray());
    }

    private static NativeTerrain Start() => NativeTerrain.Decode(null, "start", false, 2, 2, "", Records(45, 52));

    [Fact]
    public void PickUsesWorldXYZAndPreservesTiesAndToolIndices()
    {
        var grids = Start();
        var hit = TerrainPicking.Nearest(grids.Faces.Values, new(1, 2, 1.1f), .02f);
        Assert.Equal(2, hit.Count);
        Assert.Equal(new[] { 45, 52 }, hit.Select(v => v.SideId).ToArray());
        Assert.All(hit, v => { Assert.Equal(2, v.Row); Assert.Equal(1, v.Column); Assert.Equal(11, v.Alpha); });
        Assert.Empty(TerrainPicking.Nearest(grids.Faces.Values, new(1, 2, 5), .1f));
        Assert.Throws<ArgumentException>(() => TerrainPicking.Nearest(grids.Faces.Values, default, float.NaN));
        var index = TerrainPicking.At(grids.Faces[45], 17);
        Assert.Equal(3, index.Row);
        Assert.Equal(2, index.Column);
        Assert.Equal(new float[] { 2, 3, 1.7f }, index.Position);
        Assert.Throws<ArgumentOutOfRangeException>(() => TerrainPicking.At(grids.Faces[45], 25));
    }

    [Fact]
    public void RendersTheLiveSurfaceInsteadOfTheSavedOneWithAlternatingDiagonals()
    {
        var f = Start().Faces[45];
        var triangles = SceneGeometry.Grid(f);
        Assert.Equal(32, triangles.Count);
        Assert.All(triangles, t => Assert.True(t.Displacement && t.SolidId == 44 && t.SideId == 45));
        Assert.Equal(f.Points[6], triangles[0].C);
        Assert.Equal(f.Points[6], triangles[2].C);
        var view = new SceneView(new(2, 2, 12), new(2, 2, 0), 256, 256, 45) { Up = Vector3.UnitY };
        var pixel = SceneRenderer.Render(triangles, view, null, TestContext.Current.CancellationToken).Pick(128, 128);
        Assert.NotNull(pixel);
        Assert.True(pixel.Normal.Z > 0);
        Assert.Equal(45, pixel.SideId);
        Assert.InRange(pixel.Position.Z, 1.15f, 1.25f);
        var pick = TerrainPicking.Nearest([f], pixel.Position, .1f);
        Assert.Equal(2, Assert.Single(pick).Column);
    }

    [Fact]
    public void LocalValidationIncludesAnUneditedEdgeNeighborAndRejectsDamage()
    {
        var a = Start().Faces[45];
        var b = a with { SideId = 52, BrushId = 51,
            Base = a.Base.Select(p => p + new Vector3(4, 0, 0)).ToArray(),
            Points = a.Points.Select(p => p + new Vector3(4, 0, .4f)).ToArray() };
        var far = b with { SideId = 4100, Base = b.Base.Select(p => p + new Vector3(52, 0, 0)).ToArray() };
        var before = new Dictionary<int, TerrainFace> { [45] = a, [52] = b, [4100] = far };
        var edited = a with { Points = (Vector3[])a.Points.Clone() };
        edited.Points[14] += Vector3.UnitZ;
        var bad = TerrainSeams.ValidateAffected(before, new Dictionary<int, TerrainFace> { [45] = edited }, out int nearby);
        Assert.Equal(2, nearby);
        Assert.False(bad.IsValid);
        Assert.Equal(1, bad.RegressedSeams);
        var interior = new TerrainDab(45, 2, 2, "z", 1).Apply(a);
        Assert.True(TerrainSeams.ValidateAffected(before, new Dictionary<int, TerrainFace> { [45] = interior }, out nearby).IsValid);
        Assert.Equal(1, nearby);
        var broken = a with { Points = (Vector3[])a.Points.Clone() };
        broken.Points[12] = broken.Points[11];
        Assert.False(TerrainSeams.ValidateAffected(before, new Dictionary<int, TerrainFace> { [45] = broken }, out _).IsValid);
    }

    [Fact]
    public void DraftFromLiveGridsDetachesEditsAndPreservesTheUnderlyingFrame()
    {
        var frame = Start();
        var draft = frame.NewDraft();
        var original = frame.Faces[45].Points[12];
        var edited = new TerrainDab(45, 2, 2, "z", 1).Apply(draft.Face(45));
        draft.Stage([edited]);
        draft.Face(45).Points[12] = default;
        edited.Points[12] = default;
        Assert.Equal(original, frame.Faces[45].Points[12]);
        Assert.Equal(original + Vector3.UnitZ, draft.Face(45).Points[12]);
        draft.Undo();
        Assert.Equal(original, draft.Face(45).Points[12]);
    }

    [Fact]
    public void ReadsACompleteFrameAndReusesUnchangedTiles()
    {
        var before = Start();
        Assert.Equal(44, before.Faces[45].BrushId);
        Assert.Equal("dev/трава", before.Faces[45].Material);
        Assert.Equal(new Vector3(1, 2, 0), before.Faces[45].Base[11]);
        Assert.Equal(new Vector3(1, 2, 1.1f), before.Faces[45].Points[11]);
        Assert.Equal(11, before.Faces[45].Alpha[11]);
        var delta = NativeTerrain.Decode(before, "next", true, 2, 1,
            Convert.ToHexString(BitConverter.GetBytes(52)), Records(62));
        Assert.Same(before.Faces[45], delta.Faces[45]);
        Assert.False(delta.Faces.ContainsKey(52));
        Assert.True(before.Faces.ContainsKey(52));
        Assert.True(delta.CanPaint(62));
        Assert.Equal(new[] { 52, 62 }, delta.Changed.Order().ToArray());
        var same = NativeTerrain.Decode(delta, "next", true, 2, 0, "", "");
        Assert.Same(delta.Faces, same.Faces);
        Assert.Empty(same.Changed);
    }

    [Fact]
    public void RejectsInconsistentGridsAndInvalidTransport()
    {
        var valid = Records(45);
        foreach (string data in new[] { "", valid[..^1], valid + "00", "ZZ" + valid[2..],
                 valid[..16] + "09000000" + valid[24..], valid[..^8] + "0000C07F" })
            Assert.Throws<InvalidDataException>(() => NativeTerrain.Decode(null, "s", false, 1, 1, "", data));
        Assert.Throws<InvalidDataException>(() => NativeTerrain.Decode(null, "s", true, 0, 0, "", ""));
        Assert.Throws<InvalidDataException>(() => NativeTerrain.Decode(null, "s", false, 2, 2, "", Records(45, 45)));
        Assert.Throws<InvalidDataException>(() => NativeTerrain.Decode(Start(), "start", true, 1, 0, "", ""));
        Assert.Throws<InvalidDataException>(() => NativeTerrain.Decode(Start(), "start", true, 2, 1, "", valid));
    }

    [Fact]
    public void EmitsOnlyEditedVerticesWithExactFloatBitsAndIds()
    {
        var frame = Start();
        var faces = new Dictionary<int, TerrainFace> {
            [45] = new TerrainDab(45, 2, 2, "z", 8).Apply(frame.Faces[45]),
            [52] = new TerrainDab(52, 1, 2, "alpha", 120).Apply(frame.Faces[52])
        };
        var patch = frame.Encode(faces);
        Assert.Equal(2, patch.Vertices);
        using var r = new BinaryReader(new MemoryStream(Convert.FromHexString(patch.Data)));
        Assert.Equal(2, r.ReadInt32());
        foreach (var (side, f) in faces)
        {
            Assert.Equal(side, r.ReadInt32()); Assert.Equal(f.BrushId, r.ReadInt32());
            Assert.Equal(f.Power, r.ReadInt32()); Assert.Equal(1, r.ReadInt32());
            int at = r.ReadInt32();
            Assert.Equal(side == 45 ? 12 : 7, at);
            Assert.Equal(f.Points[at], new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()));
            Assert.Equal(f.Alpha[at], r.ReadSingle());
        }
        Assert.Equal(r.BaseStream.Length, r.BaseStream.Position);
    }

    [Fact]
    public void RejectsHiddenPowerChangesNoOpsAndInvalidValues()
    {
        var frame = Start();
        var hidden = NativeTerrain.Decode(null, "s", false, 1, 1, "",
            Records(45)[..24] + "02000000" + Records(45)[32..]);
        Assert.False(hidden.CanPaint(45));
        var f = frame.Faces[45];
        var edit = new TerrainDab(45, 2, 2, "alpha", 64).Apply(f);
        var bad = edit with { Alpha = (float[])edit.Alpha.Clone() };
        bad.Alpha[5] = float.PositiveInfinity;
        foreach (var face in new[] { f, bad, edit with { Power = 3 }, edit with { BrushId = 777 } })
            Assert.Throws<InvalidDataException>(() => frame.Encode(new Dictionary<int, TerrainFace> { [45] = face }));
        Assert.Throws<InvalidDataException>(() => hidden.Encode(new Dictionary<int, TerrainFace> { [45] = edit }));
    }
}
