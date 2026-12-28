using HammerMcp.Shell;

namespace HammerMcp.EditorDocument.Tests;

public sealed class EditorDocumentContractTests
{
    private static string Map(string name) => Path.GetFullPath(Path.Combine(Path.GetTempPath(), "editor-doc-tests", name));

    [Fact]
    public void FullTitleKeepsDirectoriesContainingVmfAndModifiedMarker()
    {
        string path = Map("assets.vmf folder/map - copy.vmf");
        var tab = EditorDocumentContract.FromTitle(42, path + " * - Textured Shaded", true);
        Assert.Equal(path, tab.Path);
        Assert.True(tab.Modified);
        Assert.True(tab.Active);
        Assert.Null(EditorDocumentContract.FromTitle(43, "map.vmf - Textured", false).Path);
    }

    [Fact]
    public void ActivationRequiresUniqueExactFullPathAndNeverMatchesOnlyTheFilename()
    {
        string path = Map("one/map.vmf");
        EditorDocumentTab[] tabs = [Tab(10, Map("two/map.vmf")), Tab(11, path)];
        Assert.Equal(11, EditorDocumentContract.FindUnique(tabs, path)!.Window);
        Assert.Null(EditorDocumentContract.FindUnique(tabs, Map("three/map.vmf")));
        Assert.Throws<InvalidOperationException>(() => EditorDocumentContract.FindUnique([Tab(10, path), Tab(11, path)], path));
        Assert.Throws<ArgumentException>(() => EditorDocumentContract.NormalizePath("map.vmf"));
        Assert.Throws<ArgumentException>(() => EditorDocumentContract.NormalizePath(Map("map.rmf")));
        Assert.Throws<ArgumentException>(() => EditorDocumentContract.NormalizePath(Map("map*.vmf")));
        Assert.Throws<ArgumentException>(() => EditorDocumentContract.NormalizePath(Map("map.vmf") + ":stream.vmf"));
    }

    [Fact]
    public void VerificationRefusesClosedSavedOrReplacedPreexistingMaps()
    {
        var original = Tab(10, Map("dirty.vmf")) with { Modified = true };
        EditorDocumentContract.RequirePreserved([original], [original, Tab(11, Map("new.vmf"))]);
        Assert.Throws<InvalidOperationException>(() => EditorDocumentContract.RequirePreserved([original], []));
        Assert.Throws<InvalidOperationException>(() => EditorDocumentContract.RequirePreserved([original], [original with { Modified = false }]));
        Assert.Throws<InvalidOperationException>(() => EditorDocumentContract.RequirePreserved([original], [Tab(10, Map("different.vmf"))]));
    }

    [Fact]
    public void ReadinessRefusesChangedActiveDocumentAndAnyPreexistingDialog()
    {
        var before = Snapshot([Tab(10, Map("a.vmf"))], 10);
        EditorDocumentContract.RequireSameObservation(before, before);
        Assert.Throws<InvalidOperationException>(() => EditorDocumentContract.RequireSameObservation(before, before with { ActiveWindow = 11 }));
        Assert.Throws<InvalidOperationException>(() => EditorDocumentContract.RequireSameObservation(before, before with { ProcessStartedUtcTicks = 99 }));
        Assert.Throws<InvalidOperationException>(() => EditorDocumentContract.RequireSameObservation(before, before with { DialogBlocked = true }));
    }

    [Fact]
    public void FilenameConfirmationRequiresOurStillRunningOpenAndItsExactDialog()
    {
        var before = Snapshot([Tab(10, Map("a.vmf"))], 10);
        var ownDialog = before with { DialogBlocked = true, DialogWindow = 55, DialogTitle = "Open" };
        EditorDocumentContract.RequireOpenDialogState(before, ownDialog, 55, dispatchPending: true);
        Assert.Throws<InvalidOperationException>(() => EditorDocumentContract.RequireOpenDialogState(before, ownDialog, 55, dispatchPending: false));
        Assert.Throws<InvalidOperationException>(() => EditorDocumentContract.RequireOpenDialogState(before, ownDialog with { DialogWindow = 77 }, 55, dispatchPending: true));
    }

    [Fact]
    public void NormalLoadingWindowWaitsForVerifiedNewTabWithoutConfirmingAnotherDialog()
    {
        string path = Map("new.vmf");
        var before = Snapshot([Tab(10, Map("old.vmf"))], 10);
        var loading = before with { DialogBlocked = true, DialogWindow = 66, DialogTitle = "Loading File" };
        Assert.False(EditorDocumentContract.IsOpenComplete(before, loading, path, 55,
            [new(66, "Loading File")], dispatchCompleted: false, commandAcknowledged: false));
        var loaded = before with { ActiveWindow = 11, Tabs = [.. before.Tabs, Tab(11, path)] };
        Assert.False(EditorDocumentContract.IsOpenComplete(before, loaded, path, 55,
            [new(66, "Loading File")], dispatchCompleted: true, commandAcknowledged: true));
        Assert.True(EditorDocumentContract.IsOpenComplete(before, loaded, path, 55,
            [], dispatchCompleted: true, commandAcknowledged: true));
        Assert.Throws<InvalidOperationException>(() => EditorDocumentContract.IsOpenComplete(before, loading, path, 55,
            [new(66, "Save changes?")], dispatchCompleted: false, commandAcknowledged: false));
        Assert.Throws<InvalidOperationException>(() => EditorDocumentContract.IsOpenComplete(before, loading, path, 55,
            [new(66, "Loading File Error")], dispatchCompleted: false, commandAcknowledged: false));
    }

    [Theory]
    [InlineData("untitled - Textured Shaded", false)]
    [InlineData("untitled* - Textured Shaded", true)]
    public void OpenFromUntitledRequiresThatExactUntitledTabAndDirtyMarkerToSurvive(string title, bool dirty)
    {
        string path = Map("new.vmf");
        var untitled = EditorDocumentContract.FromTitle(10, title, true);
        Assert.Null(untitled.Path);
        Assert.Equal(dirty, untitled.Modified);
        var before = Snapshot([untitled], 10);
        var ownDialog = before with { DialogBlocked = true, DialogWindow = 55, DialogTitle = "Open" };
        EditorDocumentContract.RequireOpenDialogState(before, ownDialog, 55, dispatchPending: true);
        var after = before with { ActiveWindow = 11, Tabs = [untitled with { Active = false }, Tab(11, path)] };
        Assert.True(EditorDocumentContract.IsOpenComplete(before, after, path, 55, [], true, true));
        Assert.Throws<InvalidOperationException>(() => EditorDocumentContract.IsOpenComplete(before,
            after with { Tabs = [Tab(11, path)] }, path, 55, [], true, true));
        Assert.Throws<InvalidOperationException>(() => EditorDocumentContract.IsOpenComplete(before,
            after with { Tabs = [Tab(10, path)] }, path, 55, [], true, true));
    }

    [Fact]
    public void LoadingNeverReadsMdiChildrenAndFinalReadRetriesOnlyTransientChanges()
    {
        var reader = new EditorDocumentOpenReader(3);
        Assert.Null(reader.Read(false, [], 55, () => throw new Exception("MDI must not be read while dispatch is pending")));
        Assert.Null(reader.Read(true, [new(66, "Loading File")], 55, () => throw new Exception("MDI must not be read while loading")));
        Assert.Null(reader.Read(true, [], 55, () => throw new EditorDocumentReadChangedException("child Z-order changed")));
        var stable = Snapshot([Tab(10, Map("old.vmf")), Tab(11, Map("new.vmf"))], 11);
        Assert.Same(stable, reader.Read(true, [], 55, () => stable));
        Assert.Throws<InvalidOperationException>(() => reader.Read(true, [], 55, () => throw new InvalidOperationException("different process")));
    }

    [Fact]
    public void UnstableMdiReadHasAFiniteRetryBudgetWithoutRepeatingAnyCommand()
    {
        var reader = new EditorDocumentOpenReader(2);
        Assert.Null(reader.Read(true, [], 55, () => throw new EditorDocumentReadChangedException("cycle")));
        Assert.Throws<InvalidOperationException>(() => reader.Read(true, [], 55, () => throw new EditorDocumentReadChangedException("cycle")));
    }

    private static EditorDocumentTab Tab(long handle, string path) => new(handle, path + " - Textured", path, false, false);
    private static EditorDocumentSnapshot Snapshot(EditorDocumentTab[] tabs, long active) => new(1, 2, 3, 4, active, false, null, null, tabs);
}
