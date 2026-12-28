using System.Buffers.Binary;
using HammerMcp.Core.Config;
using HammerMcp.Core.Playtest;

namespace HammerMcp.Tests;

public sealed class PlaytestRunTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("hammermcp-liveplaytest-").FullName;
    private string Game => Path.Combine(_root, "Momentum Mod Playtest", "momentum");
    private string Exe => Path.Combine(_root, "Momentum Mod Playtest", "bin", "win64", "momentum.exe");
    private string Bsp => Path.Combine(_root, "source.bsp");
    private const string Id = "0123456789abcdef0123456789abcdef";
    private static readonly DateTime Now = new(2026, 12, 28, 12, 0, 0, DateTimeKind.Utc);

    public PlaytestRunTests()
    {
        Directory.CreateDirectory(Game);
        Directory.CreateDirectory(Path.GetDirectoryName(Exe)!);
        File.WriteAllText(Exe, "exe placeholder, never executed");
        File.WriteAllText(Path.Combine(Game, "gameinfo.txt"), "\"GameInfo\" {}");
        var bsp = new byte[1036]; "VBSP"u8.CopyTo(bsp);
        BinaryPrimitives.WriteInt32LittleEndian(bsp.AsSpan(4), 25);
        File.WriteAllBytes(Bsp, bsp);
    }

    private HammerGameConfig Config => new("Momentum - Tools++", [], Path.Combine(_root,"GarrysMod"), null,
        null, Path.Combine(Game,"maps"), new Dictionary<string,string> { ["GameExe"] = Exe });

    private PlaytestRunPlan Plan() => PlaytestRuns.Plan(Config, Bsp, Id, Now);

    [Fact]
    public void PlannerResolvesMomentumFromGameExeAndUsesDistinctArtifactsWithoutWriting()
    {
        var plan = Plan();
        Assert.Equal(Game, plan.GameDirectory);
        Assert.Equal("hmcp_"+Id, plan.MapName);
        Assert.Contains("+con_logfile", plan.Arguments);
        Assert.Contains("hmcp_"+Id+".log", plan.Arguments);
        Assert.Contains("+map", plan.Arguments);
        Assert.Contains("status\ngetpos", plan.Script);
        Assert.Contains("jpeg hmcp_"+Id+" 90", plan.Script);
        Assert.DoesNotContain("wait ", plan.Script);
        Assert.DoesNotContain("quit", plan.Script);
        Assert.DoesNotContain("+exec", plan.Arguments);
        Assert.Contains("-hijack", plan.CaptureArguments);
        Assert.EndsWith(".cfg",plan.CaptureArguments[^1]);
        Assert.False(Directory.Exists(Path.Combine(Game,"maps")));
        Assert.False(Directory.Exists(Path.Combine(Game,"cfg")));
        Assert.DoesNotContain("-hijack", plan.Arguments);
        Assert.DoesNotContain("-condebug", plan.Arguments);
    }

    [Fact]
    public void StagingNeverOverwritesAndVerifiesSourceAndBothOwnedFiles()
    {
        var plan = Plan();
        PlaytestRuns.Stage(plan);
        Assert.Equal(File.ReadAllBytes(Bsp),File.ReadAllBytes(plan.StagedBsp));
        Assert.Equal(plan.Script,File.ReadAllText(plan.ConfigPath));
        Assert.Throws<IOException>(() => PlaytestRuns.Stage(plan));
        File.AppendAllText(plan.StagedBsp,"changed");
        var result = PlaytestRuns.Cleanup(plan);
        Assert.False(result.BspRemoved);
        Assert.True(result.ConfigRemoved);
        Assert.True(File.Exists(plan.StagedBsp));
    }

    [Fact]
    public void StagingRejectsChangedSourceBeforeCreatingArtifacts()
    {
        var plan = Plan();
        File.AppendAllText(Bsp,"changed");
        Assert.Throws<IOException>(()=>PlaytestRuns.Stage(plan));
        Assert.False(File.Exists(plan.StagedBsp));
        Assert.False(File.Exists(plan.ConfigPath));
    }

    [Fact]
    public void IdentityNeedsFreshOwnMapStatusAndOrderedMarkers()
    {
        var p = Plan();
        string log = "Loading map \""+p.MapName+"\"\n"+p.BeginMarker+"\nmap : "+p.MapName+" at: 0 x, 0 y, 0 z\nsetpos 12 23 34;setang 0 90 0\n"+p.EndMarker+"\n";
        var proof=PlaytestRuns.Evidence(p, log, Now.AddSeconds(1), true, true);
        Assert.True(proof.MapLoaded);
        Assert.True(proof.ScriptCompleted);
        Assert.True(proof.CaptureObserved);
        Assert.False(proof.MovementVerified);
        Assert.False(PlaytestRuns.Evidence(p,log,Now.AddSeconds(-10),true,true).MapLoaded);
        Assert.False(PlaytestRuns.Evidence(p,log.Replace("map : ","echo Map: "),Now.AddSeconds(1),true,true).MapLoaded);
        Assert.False(PlaytestRuns.Evidence(p,log.Replace(p.BeginMarker,""),Now.AddSeconds(1),true,true).MapLoaded);
        Assert.False(PlaytestRuns.Evidence(p,log.Replace("map : "+p.MapName,"map : wrong"),Now.AddSeconds(1),true,true).MapLoaded);
        Assert.False(PlaytestRuns.Evidence(p,log,Now.AddSeconds(1),true,false).CaptureObserved);
        Assert.False(PlaytestRuns.Evidence(p,p.EndMarker+"\n"+log.Replace(p.EndMarker,""),Now.AddSeconds(1),true,true).ScriptCompleted);
    }

    [Theory]
    [InlineData("../bad")]
    [InlineData("x;quit")]
    [InlineData("abc")]
    public void IdentifiersCannotBecomeConsoleSyntax(string id) => Assert.Throws<ArgumentException>(()=>PlaytestRuns.Plan(Config,Bsp,id,Now));

    [Fact]
    public void CameraAndMovementAreTypedAndBounded()
    {
        var p=PlaytestRuns.Plan(Config,Bsp,Id,Now,position:[1,2,3],angles:[0,90,0]);
        Assert.Contains("+setpos_exact",p.PositionArguments);
        Assert.Contains("+setang_exact",p.PositionArguments);
        Assert.DoesNotContain("setpos",p.Script);
        Assert.Equal(["sv_cheats 1","setpos_exact 1 2 3","setang_exact 0 90 0"],p.PositionCommands);
        Assert.Throws<ArgumentException>(()=>PlaytestRuns.Plan(Config,Bsp,Id,Now,position:[float.NaN,0,0]));
        Assert.Throws<ArgumentException>(()=>PlaytestRuns.Plan(Config,Bsp,Id,Now,angles:[0,90]));
        Assert.Throws<ArgumentException>(()=>PlaytestRuns.Plan(Config,Bsp,Id,Now,position:[0,0,0]));
    }

    [Fact]
    public void InvalidBspAndAmbiguousGameCannotLaunch()
    {
        File.WriteAllText(Bsp,"uncompiled");
        Assert.Throws<InvalidDataException>(()=>Plan());
        Assert.Throws<ArgumentException>(()=>PlaytestRuns.Plan(Config with { Tools=new Dictionary<string,string>() },Bsp,Id,Now));
    }

    [Fact]
    public void StrataPrefixesAreParsedWithoutTreatingConsoleEchoesAsRuntimeStatus()
    {
        var plan=Plan();
        string text=$"[vstdlib] {plan.BeginMarker} \n[engine] map     : {plan.MapName} at: 1 x, 2 y, 3 z\n[client_mo] setpos 1 2 3;setang 0 90 0\n[vstdlib] {plan.EndMarker} \n";
        var evidence=PlaytestRuns.Evidence(plan,text,Now.AddSeconds(1),true,true);
        Assert.True(evidence.CaptureObserved);
        Assert.Single(evidence.Report.Positions);
        Assert.False(PlaytestRuns.Evidence(plan,text.Replace("[engine] map", "[vstdlib] echo map"),Now.AddSeconds(1),true,true).MapLoaded);
    }

    [Fact]
    public void FreshProbeDoesNotReuseAnEarlierMapOrPartialMarkers()
    {
        string text="map : old_map\n[vstdlib] probe1_BEGIN\n[engine] map : current_map at: 1 x\n[vstdlib] probe1_END\n";
        Assert.Equal("current_map",PlaytestRuns.StatusMapBetween(text,"probe1_BEGIN","probe1_END"));
        Assert.Null(PlaytestRuns.StatusMapBetween(text,"probe2_BEGIN","probe2_END"));
        Assert.Null(PlaytestRuns.StatusMapBetween(text.Replace("probe1_END",""),"probe1_BEGIN","probe1_END"));
        Assert.Null(PlaytestRuns.StatusMapBetween(text.Replace("[engine] map : current_map at: 1 x","Not connected to server"),"probe1_BEGIN","probe1_END"));
        Assert.Null(PlaytestRuns.StatusMapBetween(text.Replace("[engine] map : current_map at: 1 x","[vstdlib] echo map : current_map"),"probe1_BEGIN","probe1_END"));
    }

    [Fact]
    public async Task MovementReleasesInputEvenWhenPressAcknowledgementFails()
    {
        bool released=false;
        await Assert.ThrowsAsync<IOException>(()=>PlaytestRuns.HoldInputAsync(()=>throw new IOException("unknown outcome"),
            ()=>{released=true;return Task.CompletedTask;},0.05,TestContext.Current.CancellationToken));
        Assert.True(released);
        Assert.Equal("-moveleft",PlaytestRuns.InputCommand("moveleft",false));
        Assert.Throws<ArgumentException>(()=>PlaytestRuns.InputCommand("forward;quit",true));
    }

    [Fact]
    public async Task MovementReleasesInputWhenTheCallIsCancelled()
    {
        using var cancel=CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        bool released=false;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>PlaytestRuns.HoldInputAsync(
            ()=>{cancel.Cancel();return Task.CompletedTask;},()=>{released=true;return Task.CompletedTask;},0.05,cancel.Token));
        Assert.True(released);
    }

    [Fact]
    public void FinalArtifactsAreArchivedByteForByteBeforeOnlyOwnedMatchingFilesAreRemoved()
    {
        var plan=Plan();PlaytestRuns.Stage(plan);
        string log=Path.Combine(Game,plan.LogName),screenshot=Path.Combine(Game,"screenshots",plan.ScreenshotName);
        Directory.CreateDirectory(Path.GetDirectoryName(screenshot)!);
        byte[] rawLog=[65,10,255,254,13,10],image=[255,216,12,34,255,217];
        File.WriteAllBytes(log,rawLog);File.WriteAllBytes(screenshot,image);
        string unrelated=Path.Combine(Game,"console.log");File.WriteAllText(unrelated,"user log");
        string archive=Path.Combine(_root,"archive");
        var result=PlaytestRunArtifacts.ArchiveAndRemove(plan,archive,Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(image)));
        Assert.All(result,a=>Assert.True(a.Removed));
        Assert.Equal(rawLog,File.ReadAllBytes(Assert.Single(result,a=>a.Role=="console").ArchivePath!));
        Assert.Equal(image,File.ReadAllBytes(Assert.Single(result,a=>a.Role=="screenshot").ArchivePath!));
        Assert.False(File.Exists(log));Assert.False(File.Exists(screenshot));
        Assert.Equal("user log",File.ReadAllText(unrelated));
    }

    [Fact]
    public void UnverifiedOrChangedImagesAndConflictingArchivesAreRetained()
    {
        var plan=Plan();PlaytestRuns.Stage(plan);
        string log=Path.Combine(Game,plan.LogName),screenshot=Path.Combine(Game,"screenshots",plan.ScreenshotName);
        Directory.CreateDirectory(Path.GetDirectoryName(screenshot)!);
        File.WriteAllText(log,"our log");File.WriteAllText(screenshot,"unexpected image");
        string archive=Path.Combine(_root,"archive");Directory.CreateDirectory(archive);
        File.WriteAllText(Path.Combine(archive,"original-"+plan.LogName),"existing archive");
        var result=PlaytestRunArtifacts.ArchiveAndRemove(plan,archive,new string('0',64));
        Assert.All(result,a=>Assert.False(a.Removed));
        Assert.Equal("our log",File.ReadAllText(log));Assert.Equal("unexpected image",File.ReadAllText(screenshot));
        Assert.Equal("existing archive",File.ReadAllText(Path.Combine(archive,"original-"+plan.LogName)));
        Assert.Throws<InvalidDataException>(()=>PlaytestRunArtifacts.ArchiveAndRemove(plan with{LogName="console.log"},archive,null));
    }

    [Theory]
    [InlineData(null,"running",null)]
    [InlineData(0,"normal","0x00000000")]
    [InlineData(1,"nonzero","0x00000001")]
    [InlineData(unchecked((int)0xc0000005),"access-violation","0xC0000005")]
    public void ReportsExitCodeWithoutReadingDumpFiles(int? code,string kind,string? hex)
    {
        var report=PlaytestRuns.DescribeExit(code);
        Assert.Equal(code is not null,report.Exited);
        Assert.Equal(kind,report.Kind);Assert.Equal(hex,report.HexCode);
    }

    public void Dispose()=>Directory.Delete(_root,true);
}
