using HammerMcp.Core.Playtest;

namespace HammerMcp.Tests;

public sealed class PlaytestBuildEvidenceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("hammermcp-playtest-build-tests-").FullName;

    [Fact]
    public void ReportsOlderDeployedBspSeparatelyFromNewerLocalCompile()
    {
        string map = Path.Combine(_root, "demo.vmf"), localBsp = Path.Combine(_root, "demo.bsp");
        string game = Path.Combine(_root, "game");
        Directory.CreateDirectory(Path.Combine(game, "maps"));
        string deployed = Path.Combine(game, "maps", "demo.bsp");
        File.WriteAllText(map, "not parsed"); File.WriteAllText(localBsp, "new compile"); File.WriteAllText(deployed, "old deployed");
        var time = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(map, time); File.SetLastWriteTimeUtc(localBsp, time.AddMinutes(1)); File.SetLastWriteTimeUtc(deployed, time.AddMinutes(-1));
        var report = PlaytestBuilds.Inspect(map, game);
        Assert.Equal("not-older-than-saved-vmf", Assert.Single(report.Bsps, b => b.Role == "beside-vmf").Freshness);
        Assert.Equal("older-than-saved-vmf", Assert.Single(report.Bsps, b => b.Role == "game-maps").Freshness);
        Assert.Equal("not-verified", report.BuildIdentity);
        Assert.Equal("not parsed", File.ReadAllText(map));
    }

    [Fact]
    public void MissingBuildIsReportedWithoutLaunchingAnything()
    {
        string map = Path.Combine(_root, "demo.vmf");
        File.WriteAllText(map, "unparsed");
        var report = PlaytestBuilds.Inspect(map);
        Assert.Equal("missing", Assert.Single(report.Bsps).Freshness);
        Assert.False(Assert.Single(report.Bsps).Exists);
    }

    public void Dispose() => Directory.Delete(_root, true);
}
