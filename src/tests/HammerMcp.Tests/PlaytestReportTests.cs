using HammerMcp.Core.Playtest;

namespace HammerMcp.Tests;

public sealed class PlaytestReportTests
{
    [Fact]
    public void LatestDeclaredMapScopesDiagnosticsAndKeepsSourceLineNumbers()
    {
        const string log = "Map : old_map\nError: old issue\nsetpos 1 2 3;setang 0 90 0\nMap : demo\nFailed to load sound \"missing.wav\", file probably missing from disk/repository\nsetpos_exact -10.5 20 30; setang_exact 5 90 0\n";
        var report = PlaytestReports.Parse(log, "demo");
        Assert.True(report.MapNameMatches);
        Assert.True(report.EarlierRunsExcluded);
        Assert.Equal(4, report.MapLine);
        var finding = Assert.Single(report.Findings);
        Assert.Equal(5, finding.Line);
        Assert.Equal("sound", finding.Kind);
        Assert.DoesNotContain("old issue", finding.Message);
        var position = Assert.Single(report.Positions);
        Assert.Equal(6, position.Line);
        Assert.Equal([-10.5f, 20, 30], position.Position);
        Assert.NotNull(position.Angles);
        Assert.Equal([5f, 90, 0], position.Angles);
        Assert.True(position.Exact);
        Assert.False(report.RuntimeVerified);
    }

    [Theory]
    [InlineData("Map : other", "other", false)]
    [InlineData("Loading map \"maps/demo.bsp\"...", "demo", true)]
    [InlineData("Host_NewGame on map demo", "demo", true)]
    public void DeclaredNamesAreMatchedWithoutClaimingBuildIdentity(string log, string name, bool match)
    {
        var report = PlaytestReports.Parse(log, "demo");
        Assert.Equal(name, report.ObservedMap);
        Assert.Equal(match, report.MapNameMatches);
        Assert.False(report.RuntimeVerified);
    }

    [Fact]
    public void UnknownMapAndNoWarningsNeverBecomeAPassedPlaytest()
    {
        var report = PlaytestReports.Parse("Player: hello\nConnected to server\n", "demo");
        Assert.Null(report.MapNameMatches);
        Assert.Null(report.ObservedMap);
        Assert.Empty(report.Findings);
        Assert.False(report.RuntimeVerified);
    }

    [Fact]
    public void PositionsAndDiagnosticsAreBoundedAndMalformedValuesAreNotGuessed()
    {
        const string text = "setpos 0 1 2;setang 0 0 0\nsetpos 1e100 0 0;setang 0 0 0\nsetpos NaN 0 0\nsetpos 4 5 6\nError: first\nWarning: second\nError: third\n";
        var report = PlaytestReports.Parse(text, "demo", limit: 1, maxPositions: 1);
        Assert.Equal(3, report.TotalFindings);
        Assert.Single(report.Findings);
        Assert.Equal(2, report.TotalPositions);
        Assert.Single(report.Positions);
        Assert.Equal(2, report.IgnoredPositionLines);
    }

    [Theory]
    [InlineData("Error! Model models/test.mdl not found", "model")]
    [InlineData("Material missing/test not found", "material")]
    [InlineData("unhandled input: Open from target", "entity-io")]
    [InlineData("SOLID_VPHYSICS static prop with no vphysics model!", "physics")]
    [InlineData("Host_Error: Bad map", "engine")]
    public void RecognizedFailuresRemainDiagnosticEvidence(string line, string kind)
    {
        var report = PlaytestReports.Parse(line, "demo");
        Assert.Equal(kind, Assert.Single(report.Findings).Kind);
    }

    [Fact]
    public void UnrelatedChatAndCommandEchoesAreNotExecutedOrTreatedAsFindings()
    {
        var report = PlaytestReports.Parse("Player: say Error: chat text\nPlayer: sound missing.wav not found\n] quit\n] exec user.cfg\n", "demo");
        Assert.Empty(report.Findings);
        Assert.Empty(report.Positions);
    }

    [Fact]
    public void AMapCommandWithExtraConsoleDelimitersDoesNotProveMapIdentity()
    {
        Assert.Null(PlaytestReports.Parse("Map : demo;quit\n", "demo").ObservedMap);
    }

    [Fact]
    public void InvalidBudgetsAndOversizedInputAreRejected()
    {
        Assert.Throws<ArgumentException>(() => PlaytestReports.Parse("", "../demo"));
        Assert.Throws<ArgumentOutOfRangeException>(() => PlaytestReports.Parse("", "demo", limit: 201));
        Assert.Throws<ArgumentOutOfRangeException>(() => PlaytestReports.Parse("", "demo", maxPositions: 257));
        Assert.Throws<ArgumentException>(() => PlaytestReports.Parse(new string('x', 1048577), "demo"));
    }
}
