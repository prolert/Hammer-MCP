using System.Buffers.Binary;
using HammerMcp.Core.Compile;
using HammerMcp.Core.Config;

namespace HammerMcp.Tests;

public sealed class ToolsPlusTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hmcp-toolsplus-tests-" + Guid.NewGuid().ToString("N"));
    public ToolsPlusTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, true);
    private string Put(string relative, string body = "")
    {
        string path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, body);
        return path;
    }
    private HammerGameConfig Config(bool wrapper = false)
    {
        string game = Path.GetDirectoryName(Put("actual-game/gameinfo.txt"))!;
        string tool = Path.Combine(_root, wrapper ? "tools/Momentum" : "tools");
        var commands = new Dictionary<string, string>();
        foreach (var (key, name) in new[] { ("BSP", "vbsp++"), ("Vis", "vvis++"), ("Light", "vrad++") })
            commands[key] = Put(Path.GetRelativePath(_root, Path.Combine(tool, (wrapper ? "Momentum-" : "") + name + ".exe")));
        if (wrapper) Put("tools/Momentum/paths.txt", game + "\n" + Path.Combine(_root,"project") + "\n");
        return new("Source game", [], wrapper ? Path.Combine(_root, "editor-game") : game, null, null, null, commands);
    }
    private ToolsPlusPlan Plan(bool wrapper = false, string? resources = null) =>
        ToolsPlusPlan.Create(Config(wrapper), Put("maps/room.vmf", "world { \"id\" \"1\" }"), resources, true);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyMomentumDefaultsToUncompressedDisplacementCollision(bool wrapper)
    {
        var p = Plan(wrapper);
        var commands = p.CommandsFor(p.MapPath);
        Assert.Equal(wrapper, commands[0].Arguments.Contains("-novirtualmesh"));
        Assert.All(commands.Skip(1), cmd => Assert.DoesNotContain("-novirtualmesh", cmd.Arguments));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void CanOverrideCollisionFormat(bool wrapper, bool overrideValue)
    {
        var p = ToolsPlusPlan.Create(Config(wrapper), Put("override.vmf"), noVirtualMesh: overrideValue);
        Assert.Equal(overrideValue, p.CommandsFor(p.MapPath)[0].Arguments.Contains("-novirtualmesh"));
    }

    [Fact]
    public void ResolvesMomentumWrappersAndPreservesTheirEffectiveGame()
    {
        var p = Plan(true);
        Assert.True(p.MomentumWrapper);
        Assert.EndsWith("actual-game",p.GameDirectory);
        Assert.True(p.Strata);
        var cmd = p.CommandsFor(Path.Combine(_root,"output","room.vmf"));
        Assert.Equal(3, cmd.Count);
        Assert.Equal(["-hdr",Path.Combine(_root,"output","room")], cmd[2].Arguments);
        Assert.EndsWith("Momentum-vbsp++.exe",cmd[0].Executable);
    }

    [Fact]
    public void PlainToolsUseSeparateArgumentTokensAndExplicitResourcePath()
    {
        string resource = Path.GetDirectoryName(Put("resource folder/lights.rad"))!;
        var p = Plan(resources: resource);
        var command = p.CommandsFor(Path.Combine(_root,"map folder","room.vmf"))[2];
        Assert.Equal(["-game",p.GameDirectory,"-strata","-insert_search_path",resource,"-hdr",Path.Combine(_root,"map folder","room")], command.Arguments);
        Assert.False(p.MomentumWrapper);
    }

    [Theory]
    [InlineData("stock")]
    [InlineData("mixed")]
    [InlineData("missing")]
    [InlineData("relative")]
    public void RefusesIncompleteOrStockToolchains(string kind)
    {
        var config = Config();
        var tools = config.Tools.ToDictionary();
        tools["Light"] = kind switch {
            "stock" => Put("tools/vrad.exe"),
            "mixed" => Put("other/vrad++.exe"),
            "missing" => Path.Combine(_root,"missing/vrad++.exe"),
            _ => "vrad++.exe"
        };
        config = config with { Tools = tools };
        Assert.ThrowsAny<ArgumentException>(()=>ToolsPlusPlan.Create(config,Put("test.vmf")));
    }

    [Theory]
    [InlineData("Failed to load GameData file.","error")]
    [InlineData("Instances will not collapse correctly","error")]
    [InlineData("GD - too many errors; aborting.","error")]
    [InlineData("**** leaked ****","error")]
    [InlineData("Warning: Couldn't open texlight file lights.rad.","warning")]
    [InlineData("Material not found!: missing/brick","warning")]
    public void ZeroExitCannotHideBadCompilerOutput(string line,string severity)
    {
        var r = ToolsPlusDiagnostics.Parse("vbsp++", 0, line);
        Assert.Contains(r,x=>x.Severity==severity);
        Assert.Equal(severity!="error",ToolsPlusDiagnostics.Succeeded(0,r));
    }

    [Fact]
    public void NonzeroExitAlwaysFailsAndOrdinaryProgressIsClean()
    {
        Assert.True(ToolsPlusDiagnostics.Succeeded(0,ToolsPlusDiagnostics.Parse("vrad++",0,"0 degenerate triangles\n38 bounces\n0 seconds elapsed\n0 of 0 surface lights")));
        Assert.False(ToolsPlusDiagnostics.Succeeded(7,ToolsPlusDiagnostics.Parse("vrad++",7,"compiler stopped")));
    }

    [Fact]
    public void WarningBudgetCannotHideALaterFatalFinding()
    {
        string text=string.Join('\n',Enumerable.Range(0,240).Select(i=>$"Warning: material {i}"))+"\nFailed to load GameData file.";
        var parsed=ToolsPlusDiagnostics.Parse("vbsp++",0,text);
        Assert.False(ToolsPlusDiagnostics.Succeeded(0,parsed));
        Assert.Contains(parsed,f=>f.Code=="gamedata");
    }

    private static void Bsp(string map,bool visible,bool lit)
    {
        byte[] bytes = new byte[1060];
        "VBSP"u8.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4),25);
        void Lump(int i,int length) {
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8+16*i),1036);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(12+16*i),length);
        }
        Lump(0,4);
        if (visible) {
            Lump(4,16);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(1036),1);
        }
        if (lit) Lump(53,8);
        File.WriteAllBytes(Path.ChangeExtension(map,".bsp"),bytes);
    }
    private sealed class FakeRunner(Func<ToolsPlusCommand,string,int,ToolsPlusProcessResult> run) : IToolsPlusProcessRunner
    {
        public int Count;
        public Task<ToolsPlusProcessResult> RunAsync(ToolsPlusCommand command,string directory,string logPath,TimeSpan timeout,CancellationToken cancel)
        {
            var result=run(command,directory,Count++);
            File.WriteAllText(logPath,result.Output);
            return Task.FromResult(result);
        }
    }

    [Fact]
    public async Task IsolatedBuildKeepsSourceAndExistingOutputsAndVerifiesAllThreeStages()
    {
        var p=Plan();
        string old=Put("maps/room.bsp","existing user's BSP");
        string hash=ToolsPlusCompiler.Hash(p.MapPath);
        var runner=new FakeRunner((command,dir,n)=> {
            string map=command.Arguments.Last()+".vmf";
            Assert.StartsWith(Path.Combine(_root,"output"),map);
            Bsp(map,n>=1,n>=2);
            if(n==0)File.WriteAllText(Path.ChangeExtension(map,".prt"),"PRT1\n1\n0\n");
            return new(0,"0 seconds elapsed",1,false,false);
        });
        var result=await new ToolsPlusCompiler(runner,Path.Combine(_root,"output")).BuildAsync(p,TimeSpan.FromMinutes(1),cancellationToken:TestContext.Current.CancellationToken);
        Assert.True(result.Ok);
        Assert.Equal(3,result.Stages.Count);
        Assert.Equal(hash,ToolsPlusCompiler.Hash(p.MapPath));
        Assert.Equal(hash,ToolsPlusCompiler.Hash(result.CopiedMap));
        Assert.Equal("existing user's BSP",File.ReadAllText(old));
        Assert.NotNull(result.BspHash);
        Assert.True(File.Exists(result.ReportPath));
    }

    [Theory]
    [InlineData("Failed to load GameData file.")]
    [InlineData("GD - too many errors; aborting.")]
    public async Task BadGamedataWithExitZeroStopsBeforeVisAndRad(string error)
    {
        var runner=new FakeRunner((cmd,dir,n)=> {
            Bsp(cmd.Arguments.Last()+".vmf",false,false);
            return new(0,error,1,false,false);
        });
        var r=await new ToolsPlusCompiler(runner,Path.Combine(_root,"out")).BuildAsync(Plan(),TimeSpan.FromMinutes(1),cancellationToken:TestContext.Current.CancellationToken);
        Assert.False(r.Ok);
        Assert.Equal(1,runner.Count);
        Assert.Contains(r.Findings,x=>x.Severity=="error");
    }

    [Fact]
    public async Task MissingFreshBspOrPortalFileStopsEvenWhenCompilerSaysSuccess()
    {
        var runner=new FakeRunner((cmd,dir,n)=>new(0,"0 seconds elapsed",1,false,false));
        var r=await new ToolsPlusCompiler(runner,Path.Combine(_root,"out")).BuildAsync(Plan(),TimeSpan.FromMinutes(1),cancellationToken:TestContext.Current.CancellationToken);
        Assert.False(r.Ok);
        Assert.Equal(1,runner.Count);
        Assert.Contains(r.Findings,x=>x.Code=="artifact");
    }

    [Fact]
    public async Task FgdStagingUsesGameDataNameAndIncludesAndKeepsUserInputsIntact()
    {
        var config=Config();
        Put("actual-game/gameinfo.txt","\"GameInfo\"\n{\n GameData \"actual.fgd\"\n}");
        string fgd=Put("source-fgd/editor_compatible.fgd","@include \"base.fgd\"\n@PointClass = logic_relay []");
        string included=Put("source-fgd/base.fgd","@BaseClass = Common []");
        var plan=ToolsPlusPlan.Create(config with { FgdFiles=[fgd] },Put("maps/test.vmf","world {}"));
        Assert.Equal(Path.GetFullPath(fgd),plan.ConfiguredFgd);
        var runner=new FakeRunner((cmd,dir,n)=> {
            string staged=cmd.Arguments[cmd.Arguments.ToList().IndexOf("-insert_search_path")+1];
            Assert.Equal(File.ReadAllText(fgd),File.ReadAllText(Path.Combine(staged,"actual.fgd")));
            Assert.Equal(File.ReadAllText(included),File.ReadAllText(Path.Combine(staged,"base.fgd")));
            // Stop after inspecting the first command. No compiler is launched.
            return new(1,"stopped by test",1,false,false);
        });
        var result=await new ToolsPlusCompiler(runner,Path.Combine(_root,"output")).BuildAsync(plan,TimeSpan.FromMinutes(1),cancellationToken:TestContext.Current.CancellationToken);
        Assert.False(result.Ok);
        Assert.Equal(1,runner.Count);
        Assert.True(File.Exists(fgd));
        Assert.False(File.Exists(Path.Combine(_root,"source-fgd/actual.fgd")));
    }

    [Fact]
    public void ExplicitResourceFgdTakesPrecedenceOverConfiguredFgd()
    {
        var config=Config();
        Put("actual-game/gameinfo.txt","GameData \"actual.fgd\"");
        string fgd=Put("source-fgd/editor.fgd","configured");
        string resource=Path.GetDirectoryName(Put("resources/actual.fgd","user override"))!;
        var plan=ToolsPlusPlan.Create(config with {FgdFiles=[fgd]},Put("test.vmf","world {}"),resource);
        Assert.Null(plan.ConfiguredFgd);
        Assert.Equal("actual.fgd",plan.GameDataName);
    }

    [Theory]
    [InlineData("@include \"missing.fgd\"")]
    [InlineData("@include \"../outside.fgd\"")]
    public async Task MissingOrEscapingIncludesFailBeforeAnyCompilerStarts(string content)
    {
        var config=Config();
        Put("actual-game/gameinfo.txt","GameData \"actual.fgd\"");
        string fgd=Put("fgd/main.fgd",content);
        Put("outside.fgd","outside");
        var plan=ToolsPlusPlan.Create(config with {FgdFiles=[fgd]},Put("test.vmf","world {}"));
        var runner=new FakeRunner((cmd,dir,n)=>throw new InvalidOperationException("must not run"));
        var result=await new ToolsPlusCompiler(runner,Path.Combine(_root,"output")).BuildAsync(plan,TimeSpan.FromMinutes(1),cancellationToken:TestContext.Current.CancellationToken);
        Assert.False(result.Ok);
        Assert.Empty(result.Stages);
        Assert.Equal(0,runner.Count);
        Assert.Contains(result.Findings,f=>f.Code=="pipeline");
    }

    [Fact]
    public async Task NoVisDataStopsBeforeRadEvenWithExitZero()
    {
        var runner=new FakeRunner((cmd,dir,n)=> {
            string map=cmd.Arguments.Last()+".vmf";
            Bsp(map,false,false);
            File.WriteAllText(Path.ChangeExtension(map,".prt"),"PRT1\n1\n0");
            return new(0,"0 seconds elapsed",1,false,false);
        });
        var result=await new ToolsPlusCompiler(runner,Path.Combine(_root,"output")).BuildAsync(Plan(),TimeSpan.FromMinutes(1),cancellationToken:TestContext.Current.CancellationToken);
        Assert.False(result.Ok);
        Assert.Equal(2,runner.Count);
        Assert.Contains(result.Findings,f=>f.Code=="artifact" && f.Stage=="vvis++");
    }

    [Fact]
    public async Task SourceRemovedDuringCompilationProducesAnInspectableReport()
    {
        var plan=Plan();
        var runner=new FakeRunner((cmd,dir,n)=> {
            File.Delete(plan.MapPath);
            return new(1,"interrupted",1,false,false);
        });
        var result=await new ToolsPlusCompiler(runner,Path.Combine(_root,"output")).BuildAsync(plan,TimeSpan.FromMinutes(1),cancellationToken:TestContext.Current.CancellationToken);
        Assert.False(result.Ok);
        Assert.True(File.Exists(result.ReportPath));
        Assert.Contains(result.Findings,f=>f.Code=="source-changed");
    }

    [Fact]
    public async Task PortalHeaderAndUncompressedVisibilityMustDescribeTheSameClusters()
    {
        var runner=new FakeRunner((cmd,dir,n)=> {
            string map=cmd.Arguments.Last()+".vmf";
            Bsp(map,true,false);
            File.WriteAllText(Path.ChangeExtension(map,".prt"),"PRT1\n5\n0");
            return new(0,"0 seconds elapsed",1,false,false);
        });
        var result=await new ToolsPlusCompiler(runner,Path.Combine(_root,"output")).BuildAsync(Plan(),TimeSpan.FromMinutes(1),cancellationToken:TestContext.Current.CancellationToken);
        Assert.False(result.Ok);
        Assert.Equal(2,runner.Count);
        Assert.Contains(result.Findings,f=>f.Stage=="vvis++" && f.Code=="artifact");
    }

    [Fact]
    public async Task BadPortalHeaderStopsBeforeVvis()
    {
        var runner=new FakeRunner((cmd,dir,n)=> {
            string map=cmd.Arguments.Last()+".vmf";
            Bsp(map,false,false);
            File.WriteAllText(Path.ChangeExtension(map,".prt"),"incorrect\n1\n0");
            return new(0,"0 seconds elapsed",1,false,false);
        });
        var result=await new ToolsPlusCompiler(runner,Path.Combine(_root,"output")).BuildAsync(Plan(),TimeSpan.FromMinutes(1),cancellationToken:TestContext.Current.CancellationToken);
        Assert.False(result.Ok);
        Assert.Equal(1,runner.Count);
        Assert.Contains(result.Findings,f=>f.Code=="artifact");
    }

    [Fact]
    public async Task SelectedDocumentChangeStopsRemainingCompilerStages()
    {
        bool current=true;
        var runner=new FakeRunner((cmd,dir,n)=> {
            string map=cmd.Arguments.Last()+".vmf";
            Bsp(map,false,false);
            File.WriteAllText(Path.ChangeExtension(map,".prt"),"PRT1\n1\n0");
            current=false;
            return new(0,"0 seconds elapsed",1,false,false);
        });
        var result=await new ToolsPlusCompiler(runner,Path.Combine(_root,"output")).BuildAsync(Plan(),TimeSpan.FromMinutes(1),()=>current,TestContext.Current.CancellationToken);
        Assert.False(result.Ok);
        Assert.Equal(1,runner.Count);
        Assert.Contains(result.Findings,f=>f.Code=="target-changed");
    }
}
