using HammerMcp.Core.Playtest;

namespace HammerMcp.Tests;

public sealed class PlaytestPreferenceTests : IDisposable
{
    private readonly string _game=Directory.CreateTempSubdirectory("hammermcp-gameprefs-").FullName;
    [Fact]
    public void RestoresExactSnapshotOnlyWhenTheCurrentStateMatchesTheReviewedToken()
    {
        string cfg=Path.Combine(_game,"cfg");Directory.CreateDirectory(cfg);
        string file=Path.Combine(cfg,"config.cfg");File.WriteAllText(file,"user settings");
        var saved=PlaytestPreferences.Snapshot(_game);
        File.WriteAllText(file,"game settings");
        File.WriteAllText(Path.Combine(cfg,"video.txt"),"game video");
        string token=PlaytestPreferences.Token(saved);
        File.WriteAllText(file,"later user edit");
        Assert.Throws<IOException>(()=>PlaytestPreferences.Restore(saved,token));
        Assert.Equal("later user edit",File.ReadAllText(file));
        token=PlaytestPreferences.Token(saved);
        var result=PlaytestPreferences.Restore(saved,token);
        Assert.Contains("config.cfg",result.Restored);
        Assert.Contains("video.txt",result.Removed);
        Assert.Equal("user settings",File.ReadAllText(file));
        Assert.False(File.Exists(Path.Combine(cfg,"video.txt")));
    }
    [Fact]
    public void BudgetAndFileSetAreFixed()
    {
        string cfg=Path.Combine(_game,"cfg");Directory.CreateDirectory(cfg);
        File.WriteAllText(Path.Combine(cfg,"unrelated.cfg"),"keep");
        var saved=PlaytestPreferences.Snapshot(_game);
        Assert.Equal(3,saved.Files.Count);
        Assert.DoesNotContain(saved.Files,f=>f.Name=="unrelated.cfg");
        File.WriteAllBytes(Path.Combine(cfg,"config.cfg"),new byte[1_048_577]);
        Assert.Throws<InvalidDataException>(()=>PlaytestPreferences.Snapshot(_game));
    }
    public void Dispose()=>Directory.Delete(_game,true);
}
