using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using HammerMcp.Core.Maps;

namespace HammerMcp.Tests;

public sealed class MapActionJournalTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("hammermcp-action-journal-tests-").FullName;
    private string Map => Path.Combine(_root, "never-opened.vmf");
    private string Storage => Path.Combine(_root, "journal");

    [Fact]
    public void RestartRetainsMetadataAndMotionWithoutReadingOrCreatingTheMap()
    {
        var journal = new MapActionJournal(Storage);
        var entry = journal.Append(Map, new("move_brush", "verified")
        {
            AtUtc = new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.FromHours(3)),
            MapVersionBefore = 7, MapVersionAfter = 8, RevisionBefore = "before:12", RevisionAfter = "after:13",
            Objects = [new("brush", 10)], Created = [new("side", 100) { BrushId = 10 }], Deleted = [new("entity", 20)],
            Motions = [new(new("brush", 10)) { Before = new(0, 0, 0), After = new(64, 0, 0), Delta = new(64, 0, 0) }]
        });
        var result = new MapActionJournal(Storage).Read(Map);
        var restored = Assert.Single(result.Entries);
        Assert.NotNull(entry);
        Assert.Equal(1, restored.Sequence);
        Assert.NotEqual(Guid.Empty, restored.EntryId);
        Assert.Equal(TimeSpan.Zero, restored.AtUtc.Offset);
        Assert.Equal(9, restored.AtUtc.Hour);
        Assert.Equal(7, restored.MapVersionBefore);
        Assert.Equal("after:13", restored.RevisionAfter);
        Assert.Equal(100, Assert.Single(restored.Created).Id);
        Assert.Equal(20, Assert.Single(restored.Deleted).Id);
        Assert.Equal(new MapActionPoint(64, 0, 0), Assert.Single(restored.Motions).After);
        Assert.False(File.Exists(Map));
        Assert.False(Directory.Exists(Path.Combine(_root, "generated")));
    }

    [Fact]
    public void FullMapPathIsTheIdentityAndSeparateMapsNeverShareRecords()
    {
        var journal = new MapActionJournal(Storage);
        journal.Append(Map, new("inspect", "inspect"));
        var equivalent = Path.Combine(_root, "sub", "..", "never-opened.vmf");
        Assert.Single(journal.Read(equivalent).Entries);
        Assert.Empty(journal.Read(Path.Combine(_root, "elsewhere", "never-opened.vmf")).Entries);
        Assert.Throws<ArgumentException>(() => journal.Read("relative.vmf"));
        Assert.Throws<ArgumentException>(() => journal.Append(Path.Combine(_root, "map.txt"), new("inspect", "inspect")));
    }

    [Fact]
    public void RingEvictsOldestEntriesAndKeepsMonotonicSequenceAcrossRestarts()
    {
        var journal = new MapActionJournal(Storage, maxEntries: 3);
        for (int i = 0; i < 6; i++) journal.Append(Map, new("move_brush", "posted"));
        Assert.Equal([6L, 5L, 4L], journal.Read(Map).Entries.Select(e => e.Sequence));
        new MapActionJournal(Storage, maxEntries: 3).Append(Map, new("move_brush", "verified"));
        Assert.Equal([7L, 6L, 5L], journal.Read(Map).Entries.Select(e => e.Sequence));
    }

    [Fact]
    public void ByteLimitEvictsOldRecordsAndOversizedEntryLeavesHistoryUnchanged()
    {
        var journal = new MapActionJournal(Storage, maxEntries: 100, maxBytes: 4096);
        for (int i = 0; i < 20; i++) journal.Append(Map, new("inspect", "inspect")
        { Objects = Enumerable.Range(1, 15).Select(id => new MapActionObject("brush", id)).ToArray() });
        var before = journal.Read(Map);
        Assert.True(before.Bytes <= 4096);
        Assert.InRange(before.Total, 1, 19);
        Assert.Equal(20, before.Entries[0].Sequence);
        Assert.Throws<ArgumentException>(() => journal.Append(Map, new("inspect", "inspect")
        { Objects = Enumerable.Range(1, 1000).Select(id => new MapActionObject("brush", id)).ToArray() }));
        Assert.Equal(before.Entries.Select(e => e.EntryId), journal.Read(Map).Entries.Select(e => e.EntryId));
        Assert.Equal(before.Bytes, journal.Read(Map).Bytes);
    }

    [Fact]
    public void QueryFiltersReferencesCreatedDeletedAndMotionsAndPaginatesNewestFirst()
    {
        var journal = new MapActionJournal(Storage);
        journal.Append(Map, new("inspect", "inspect") { Objects = [new("solid", 10)] });
        journal.Append(Map, new("split_brush", "verified") { Created = [new("side", 100) { BrushId = 10, EntityId = 5 }] });
        journal.Append(Map, new("delete_entity", "posted") { Deleted = [new("entity", 20)] });
        journal.Append(Map, new("move_brush", "observed")
        { Motions = [new(new("brush", 30)) { Delta = new(1, 2, 3), VertexIndex = 0 }] });
        Assert.Equal([2L, 1L], journal.Read(Map, new() { BrushId = 10 }).Entries.Select(e => e.Sequence));
        Assert.Equal(2, Assert.Single(journal.Read(Map, new() { SideId = 100, EntityId = 5 }).Entries).Sequence);
        Assert.Equal(3, Assert.Single(journal.Read(Map, new() { EntityId = 20 }).Entries).Sequence);
        Assert.Equal(4, Assert.Single(journal.Read(Map, new() { BrushId = 30, Status = "observed", Operation = "move_brush" }).Entries).Sequence);
        var page = journal.Read(Map, new() { Limit = 2 });
        Assert.Equal([4L, 3L], page.Entries.Select(e => e.Sequence));
        Assert.Equal(3, page.NextBeforeSequence);
        Assert.Equal([2L, 1L], journal.Read(Map, new() { BeforeSequence = page.NextBeforeSequence }).Entries.Select(e => e.Sequence));
        Assert.Equal("brush", journal.Read(Map).Entries[^1].Objects[0].Kind);
    }

    [Fact]
    public void ClearRequiresExplicitConfirmationForTheSameUnchangedMapSnapshot()
    {
        var journal = new MapActionJournal(Storage);
        string other = Path.Combine(_root, "other.vmf");
        journal.Append(Map, new("inspect", "inspect"));
        journal.Append(other, new("inspect", "inspect"));
        var confirmation = journal.PrepareClear(Map);
        Assert.Throws<InvalidOperationException>(() => journal.Clear(Map, confirmation.ConfirmationToken));
        Assert.Throws<InvalidOperationException>(() => journal.Clear(other, confirmation.ConfirmationToken, confirmed: true));
        journal.Append(Map, new("inspect", "inspect"));
        Assert.Throws<InvalidOperationException>(() => journal.Clear(Map, confirmation.ConfirmationToken, confirmed: true));
        var latest = journal.PrepareClear(Map);
        Assert.Equal(2, journal.Clear(Map, latest.ConfirmationToken, confirmed: true).Removed);
        Assert.Empty(new MapActionJournal(Storage).Read(Map).Entries);
        Assert.Single(journal.Read(other).Entries);
    }

    [Fact]
    public void CorruptJournalFailsClosedButCanBeExplicitlyCleared()
    {
        var journal = new MapActionJournal(Storage);
        journal.Append(Map, new("inspect", "inspect"));
        string path = Directory.GetFiles(Storage, "journal.json", SearchOption.AllDirectories).Single();
        File.WriteAllText(path, "{broken}");
        Assert.Throws<InvalidDataException>(() => journal.Read(Map));
        Assert.Throws<InvalidDataException>(() => journal.Append(Map, new("move_brush", "posted")));
        Assert.Equal("{broken}", File.ReadAllText(path));
        var confirmation = journal.PrepareClear(Map);
        Assert.True(confirmation.Corrupt);
        journal.Clear(Map, confirmation.ConfirmationToken, confirmed: true);
        Assert.Empty(journal.Read(Map).Entries);
    }

    [Theory]
    [InlineData("move\nworld {", "verified")]
    [InlineData("move brush", "verified")]
    [InlineData("move_brush", "success")]
    public void RawTextAndUnknownStatusesCannotBeStoredAsOperationMetadata(string operation, string status)
    {
        var journal = new MapActionJournal(Storage);
        Assert.Throws<ArgumentException>(() => journal.Append(Map, new(operation, status)));
        Assert.Empty(journal.Read(Map).Entries);
    }

    [Fact]
    public void InvalidCoordinatesReferencesAndFiltersFailBeforeChangingHistory()
    {
        var journal = new MapActionJournal(Storage);
        journal.Append(Map, new("inspect", "inspect"));
        Assert.Throws<ArgumentException>(() => journal.Append(Map, new("move", "posted")
        { Motions = [new(new("brush", 10)) { Delta = new(double.NaN, 0, 0) }] }));
        Assert.Throws<ArgumentException>(() => journal.Append(Map, new("move", "posted") { Objects = [new("brush", -1)] }));
        Assert.Throws<ArgumentException>(() => journal.Append(Map, new("move", "posted") { Objects = [new("raw-map-text", 10)] }));
        Assert.Throws<ArgumentException>(() => journal.Read(Map, new() { BrushId = 0 }));
        Assert.Throws<ArgumentException>(() => journal.Read(Map, new() { Limit = 0 }));
        Assert.Single(journal.Read(Map).Entries);
    }

    [Fact]
    public async Task IndependentProcessesAppendWithoutLostUpdatesAndReadersNeverSeePartialJson()
    {
        var first = StartWorker("a", 30);
        var second = StartWorker("b", 30);
        var journal = new MapActionJournal(Storage);
        while (!first.HasExited || !second.HasExited)
        {
            Assert.InRange(journal.Read(Map).Total, 0, 60);
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        await first.WaitForExitAsync(TestContext.Current.CancellationToken);
        await second.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, first.ExitCode);
        Assert.Equal(0, second.ExitCode);
        var entries = journal.Read(Map).Entries;
        Assert.Equal(60, entries.Count);
        Assert.Equal(Enumerable.Range(1, 60).Select(i => (long)i), entries.Select(e => e.Sequence).Order());
        Assert.Equal(60, entries.Select(e => e.EntryId).Distinct().Count());
    }

    [Fact]
    public async Task EnvironmentDisablePreventsRecordingWithoutCreatingStorage()
    {
        var worker = StartWorker("disabled", 1, disabled: true);
        await worker.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, worker.ExitCode);
        Assert.False(Directory.Exists(Storage));
    }

    [Fact]
    public void NativeSceneRevisionPairsAreStoredWithoutAllowingArbitrarySlashText()
    {
        var journal = new MapActionJournal(Storage);
        journal.Append(Map, new("move_brush", "verified")
        { RevisionBefore = "s1726555574849-7/1725408268659-2", RevisionAfter = "s1726555574849-8/1725408268659-2" });
        Assert.Equal("s1726555574849-8/1725408268659-2", Assert.Single(journal.Read(Map).Entries).RevisionAfter);
        foreach (string invalid in new[] { "s12-1/23-2/34-3", "s12-a/23-2", "path/to", "s12-1/", "/23-2", "s12-1/x23-2" })
            Assert.Throws<ArgumentException>(() => journal.Append(Map, new("inspect", "inspect") { RevisionBefore = invalid }));
        Assert.Single(journal.Read(Map).Entries);
    }

    [Fact]
    public void LockTimeoutDoesNotLoseHistoryOrConsumeASequenceNumber()
    {
        var journal = new MapActionJournal(Storage, lockTimeout: TimeSpan.FromMilliseconds(50));
        journal.Append(Map, new("inspect", "inspect"));
        string path = Directory.GetFiles(Storage, ".journal.lock", SearchOption.AllDirectories).Single();
        using (var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Throws<IOException>(() => journal.Append(Map, new("move_brush", "posted")));
        Assert.Equal(2, journal.Append(Map, new("move_brush", "posted"))!.Sequence);
        Assert.Equal([2L, 1L], journal.Read(Map).Entries.Select(e => e.Sequence));
    }

    [Fact]
    public void DanglingLockSymlinkCannotRedirectJournalWritesOutsideItsMapDirectory()
    {
        var journal = new MapActionJournal(Storage);
        journal.Append(Map, new("inspect", "inspect"));
        string path = Directory.GetFiles(Storage, ".journal.lock", SearchOption.AllDirectories).Single();
        string outside = Path.Combine(_root, "outside.lock");
        File.Delete(path);
        try { File.CreateSymbolicLink(path, outside); }
        catch (Exception e) when (e is UnauthorizedAccessException or PlatformNotSupportedException or IOException)
        { Assert.SkipWhen(true, "Creating symbolic links is unavailable on this test host."); return; }
        Assert.Throws<IOException>(() => journal.Append(Map, new("move_brush", "posted")));
        Assert.False(File.Exists(outside));
    }

    private Process StartWorker(string name, int count, bool disabled = false)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(typeof(MapActionJournalTests).Assembly.Location);
        start.Environment[MapActionJournalTestWorker.Variable] = JsonSerializer.Serialize(new[] { Storage, Map, name, count.ToString(CultureInfo.InvariantCulture) });
        start.Environment[MapActionJournal.DisableEnvironmentVariable] = disabled ? "1" : "0";
        return Process.Start(start) ?? throw new InvalidOperationException("Could not start journal test worker.");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}

internal static class MapActionJournalTestWorker
{
    internal const string Variable = "HAMMER_MCP_TEST_JOURNAL_WORKER";
#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Run()
    {
        string? value = Environment.GetEnvironmentVariable(Variable);
        if (value is null) return;
        try
        {
            var args = JsonSerializer.Deserialize<string[]>(value)!;
            var journal = new MapActionJournal(args[0]);
            for (int i = 0; i < int.Parse(args[3], CultureInfo.InvariantCulture); i++) journal.Append(args[1], new("worker_" + args[2], "observed"));
            Environment.Exit(0);
        }
        catch (Exception e) { Console.Error.WriteLine(e); Environment.Exit(1); }
    }
#pragma warning restore CA2255
}
