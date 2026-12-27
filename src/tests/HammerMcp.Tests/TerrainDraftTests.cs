using HammerMcp.Core.Maps;
using System.Numerics;

namespace HammerMcp.Tests;

public class TerrainDraftTests
{
    private static TerrainFace Floor(int id) => new(id, id + 10, "grass", 2, new Vector3[25], new Vector3[25], new float[25]);

    [Fact]
    public void UndoRestoresOnlyLastStrokeAndInvalidatesItsToken()
    {
        var floor = Floor(5);
        var draft = new TerrainDraft([floor, Floor(6)]);
        var height = floor with { Points = (Vector3[])floor.Points.Clone() };
        height.Points[2] = Vector3.UnitZ;
        draft.Stage([height]);
        var old = draft.Token;
        Assert.Throws<InvalidOperationException>(() => draft.Require("bad"));
        draft.Stage([height with { Alpha = Enumerable.Repeat(50f, 25).ToArray() }]);
        Assert.Throws<InvalidOperationException>(() => draft.Require(old));
        draft.Undo();
        Assert.Equal(0, draft.Face(5).Alpha[3]);
        Assert.Equal(Vector3.UnitZ, draft.Face(5).Points[2]);
        Assert.Single(draft.Changes);
        Assert.Equal(1, draft.ChangedCount);
        draft.Undo();
        Assert.Empty(draft.Changes);
        Assert.Equal(0, draft.ChangedCount);
    }

    [Fact]
    public void MixedRequestWithInvalidIdCannotPartiallyApply()
    {
        var draft = new TerrainDraft([Floor(2)]);
        Assert.Throws<KeyNotFoundException>(() => draft.Stage([Floor(2) with { Alpha = Enumerable.Repeat(3f, 25).ToArray() }, Floor(9)]));
        Assert.Empty(draft.Changes);
        Assert.Equal(0, draft.ChangedCount);
    }

    [Fact]
    public void ConstructorAndOriginalSnapshotsOwnTheirGrids()
    {
        var face = Floor(5);
        var input = new[] { face };
        var draft = new TerrainDraft(input);
        var token = draft.Token;
        input[0] = Floor(99);
        face.Base[1] = Vector3.One;
        face.Points[2] = Vector3.One;
        face.Alpha[3] = 50;
        var snapshot = draft.Original;
        snapshot[0].Base[4] = Vector3.One;
        snapshot[0].Points[5] = Vector3.One;
        snapshot[0].Alpha[6] = 60;
        snapshot[0] = Floor(77);

        var actual = Assert.Single(draft.Original);
        Assert.Equal(5, actual.SideId);
        Assert.All(actual.Base, p => Assert.Equal(Vector3.Zero, p));
        Assert.All(actual.Points, p => Assert.Equal(Vector3.Zero, p));
        Assert.All(actual.Alpha, a => Assert.Equal(0, a));
        Assert.Equal(token, draft.Token);
        Assert.Equal(0, draft.UndoDepth);
        Assert.Empty(draft.Changes);
    }

    [Fact]
    public void EveryPublicReadPathReturnsDetachedGrids()
    {
        var draft = new TerrainDraft([Floor(5), Floor(6)]);
        var edit = draft.Face(5);
        edit.Points[2] = Vector3.UnitZ;
        edit.Alpha[3] = 20;
        draft.Stage([edit]);
        var token = draft.Token;
        var current = draft.Current;
        var changes = draft.Changes;
        var values = new[] { draft.Face(5), current[0], changes[5], draft.Original[0] };
        foreach (var face in values)
        {
            face.Base[1] = Vector3.One;
            face.Points[2] = Vector3.One * 100;
            face.Alpha[3] = 100;
        }
        current[0] = Floor(99);
        if (changes is IDictionary<int, TerrainFace> mutable && !mutable.IsReadOnly) mutable.Clear();

        Assert.Equal(Vector3.Zero, draft.Face(5).Base[1]);
        Assert.Equal(Vector3.UnitZ, draft.Face(5).Points[2]);
        Assert.Equal(20, draft.Face(5).Alpha[3]);
        Assert.Equal(5, draft.Current[0].SideId);
        Assert.Single(draft.Changes);
        Assert.Equal(token, draft.Token);
        Assert.Equal(1, draft.UndoDepth);
        draft.Undo();
        Assert.Equal(Vector3.Zero, draft.Face(5).Points[2]);
        Assert.Equal(0, draft.Face(5).Alpha[3]);
    }

    [Fact]
    public void StagedCallerMutationsCannotCorruptChangesOrUndoHistory()
    {
        var draft = new TerrainDraft([Floor(5)]);
        var first = draft.Face(5);
        first.Points[2] = Vector3.UnitZ;
        first.Alpha[3] = 10;
        draft.Stage([first]);
        var firstToken = draft.Token;
        first.Base[1] = Vector3.One;
        first.Points[2] = Vector3.One * 100;
        first.Alpha[3] = 100;
        var second = draft.Face(5);
        second.Points[2] = Vector3.UnitZ * 2;
        second.Alpha[3] = 20;
        draft.Stage([second]);
        second.Base[1] = Vector3.One;
        second.Points[2] = Vector3.One * 200;
        second.Alpha[3] = 200;

        Assert.Throws<InvalidOperationException>(() => draft.Require(firstToken));
        Assert.Equal(Vector3.Zero, draft.Face(5).Base[1]);
        Assert.Equal(Vector3.UnitZ * 2, draft.Face(5).Points[2]);
        Assert.Equal(20, draft.Face(5).Alpha[3]);
        draft.Undo();
        Assert.Equal(Vector3.Zero, draft.Face(5).Base[1]);
        Assert.Equal(Vector3.UnitZ, draft.Face(5).Points[2]);
        Assert.Equal(10, draft.Face(5).Alpha[3]);
        draft.Undo();
        Assert.Equal(Vector3.Zero, draft.Face(5).Points[2]);
        Assert.Empty(draft.Changes);
    }
}
