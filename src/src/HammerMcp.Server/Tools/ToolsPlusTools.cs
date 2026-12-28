using System.ComponentModel;
using System.Runtime.Versioning;
using HammerMcp.Core.Compile;
using ModelContextProtocol.Server;

namespace HammerMcp.Server.Tools;

public sealed record ToolsPlusToolResult(bool Ok,string Mode,string Message,ToolsPlusPlan? Plan=null,
    IReadOnlyList<ToolsPlusCommand>? Commands=null,ToolsPlusBuildResult? Result=null);

[McpServerToolType]
[SupportedOSPlatform("windows")]
public sealed class ToolsPlusTools(HammerTarget target,GameData gameData)
{
    private readonly SemaphoreSlim _gate=new(1,1);

    [McpServerTool(Name="toolsplus_compile",ReadOnly=false,Destructive=false)]
    [Description("Preview or execute the fixed Source 1 Tools++ Full HDR pipeline for the SAVED map. Uses only the selected game config's vbsp++/vvis++/vrad++ executables, or their Momentum wrappers; all three must exist in the same folder. preview=true returns effective GameDir, executables and argument tokens without writing or starting anything. preview=false creates a new UUID folder under TEMP/Hammer-MCP/ToolsPlus, copies the saved VMF, runs VBSP++, full VVIS++, then VRAD++ -hdr, checks BSP/VIS/HDR data and returns source/BSP SHA256, exact log paths, findings and build-report.json. No save, editor input, deployment or game launch. With one primary configured FGD, stage it and bounded relative @include files under the GameData name from effective gameinfo.txt. resourcesDirectory optionally adds an existing full folder containing lights.rad and other compile resources; an explicit matching GameData FGD takes precedence. Momentum paths.txt supplies its actual game instead of the editor's GameDir and its VVIS wrapper remains in use. strata=true selects Strata for plain compilers; Momentum wrappers always use it. noVirtualMesh passes -novirtualmesh to VBSP++ only. Defaults on for Momentum wrappers to avoid crashes on loading displacement collision, off elsewhere. This can increase BSP size. timeoutMinutes=1..120 per stage. Bad FGD/instances, leaks, failed artifacts or nonzero exits fail even when the compiler emitted a BSP; warnings remain visible. Only collapsed instances are currently supported in the isolated copy. A changed document stops remaining stages. The output covers saved file content, never unsaved editor work or in-game verification.")]
    public ToolsPlusToolResult Compile(string? configName=null,string? resourcesDirectory=null,bool preview=true,
        int timeoutMinutes=10,bool strata=false,bool? noVirtualMesh=null,CancellationToken cancellationToken=default)
    {
        if(!_gate.Wait(0))return new(false,"refused","A Tools++ preview/build is already in progress.");
        try
        {
            if(target.Control.Paused)throw new InvalidOperationException("The agent is paused.");
            if(timeoutMinutes is <1 or >120)throw new ArgumentException("timeoutMinutes must be 1..120 per compiler stage.");
            string path=target.MapSource(false).Path??throw new InvalidOperationException("Select a saved Source 1 VMF in Hammer.");
            var selection=gameData.Select(configName);
            var config=selection.Active??throw new InvalidOperationException(selection.Problem??"Select a game config.");
            var plan=ToolsPlusPlan.Create(config,path,resourcesDirectory,strata,noVirtualMesh);
            var process=target.Current();
            int? pid=process?.ProcessId;
            var commands=plan.CommandsFor(Path.Combine(Path.GetTempPath(),"Hammer-MCP","ToolsPlus","<new-build-id>",Path.GetFileName(path)));
            if(preview)return new(true,"preview","Full HDR pipeline inspected. No files written or processes started. Commands use a placeholder output directory; an automatically staged FGD is prepended to resource paths at build time.",plan,commands);
            bool Current() => !target.Control.Paused && target.Current()?.ProcessId==pid &&
                string.Equals(target.MapSource(false).Path,path,StringComparison.OrdinalIgnoreCase);
            return target.Changes.Run<ToolsPlusToolResult>(
                $"Compile saved {Path.GetFileName(path)} with Tools++ Full HDR in a fresh temporary copy",
                () =>
                {
                    if(!Current())return new(false,"refused","Selected editor or map changed before compilation.");
                    var result=new ToolsPlusCompiler().BuildAsync(plan,TimeSpan.FromMinutes(timeoutMinutes),Current,cancellationToken).GetAwaiter().GetResult();
                    return new(result.Ok,result.Mode,result.Ok?"Tools++ Full HDR compiled and artifacts verified. Inspect warnings and test the BSP in game.":
                        "Tools++ build failed. Inspect findings and exact compiler logs in the private result directory.",plan,Result:result);
                }, r=>(r.Ok,r.Message), reason=>new(false,"refused",reason));
        }
        catch(Exception ex) when(ex is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or TimeoutException or System.ComponentModel.Win32Exception)
        { return new(false,"refused",ex.Message); }
        finally { _gate.Release(); }
    }
}
