using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using HammerMcp.Core.Config;
using HammerMcp.Core.Playtest;
using HammerMcp.Shell;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HammerMcp.Server.Tools;

/// <summary>Local Source 1 playtests using normal game launch, its supported hijack command channel and fresh artifacts.</summary>
[McpServerToolType]
[SupportedOSPlatform("windows")]
public sealed class PlaytestLiveTools(HammerTarget target,GameData data)
{
    private readonly ConcurrentDictionary<string,RunState> _runs=new();
    private readonly SemaphoreSlim _launchGate=new(1,1);
    private sealed class RunState(PlaytestRunPlan plan,DesktopProcessLease process,PlaytestPreferenceSnapshot preferences,string archive,bool closeAfterCapture)
    {
        internal PlaytestRunPlan Plan=plan;
        internal readonly DesktopProcessLease Process=process;
        internal readonly PlaytestPreferenceSnapshot Preferences=preferences;
        internal readonly string Archive=archive;
        internal readonly bool CloseAfterCapture=closeAfterCapture;
        internal readonly SemaphoreSlim Gate=new(1,1);
        internal DateTime CaptureStartedUtc=plan.PlannedUtc;
        internal DateTime LastProbeUtc;
        internal bool CaptureSent,InitialPositionSent,Cleaned;
        internal string? ImageHash;
        internal int CaptureNumber;
        internal PlaytestRunCleanup? Cleanup;
        internal PlaytestPreferenceRestore? Restored;
        internal PlaytestRunEvidence? LastEvidence;
        internal PlaytestScreenshotArtifact? LastImage;
        internal readonly Dictionary<string,string> TransientConfigs=[];
        internal PlaytestArchivedArtifact[]? ArchivedArtifacts;
    }

    [McpServerTool(Name="playtest_run",Destructive=false,Idempotent=false,OpenWorld=false)]
    [Description("Preview or launch one local Source 1 BSP in the selected configured game. preview=true performs no writes/launch; commit requires expectedBspSha256 from preview. Supports momentum.exe/hl2.exe/portal2.exe/garrysmod.exe and corrects Momentum Tools++ host GameDir from its configured executable. A unique hmcp_* BSP and capture cfg are created with CreateNew; existing maps/configs are not overwritten. Refuses any already-running game with the executable's basename. hiddenDesktop=true creates an owned non-input desktop, preserving the visible desktop. The game still uses CPU/GPU and may require Steam/login. Launch only queues +map; use playtest_observe for bounded loading, actual status/getpos and a JPEG returned to the client. Optional position+angles are typed player coordinates and Euler angles, both required together. closeAfterCapture=true requests normal quit after evidence is captured and restores three engine preference snapshots after the owned game exits. No generic commands, remote server, injection, focus/global input, or forced termination. The engine may run user autoexec/scripts on normal startup. Source BSP headers version19..25 are accepted; actual game compatibility must be confirmed by playtest_observe. Does not verify collision or successful movement.")]
    public async Task<object> Run(string bspPath,string?configName=null,string?expectedBspSha256=null,bool preview=true,
        bool hiddenDesktop=true,float[]?position=null,float[]?angles=null,bool closeAfterCapture=true,int width=1280,int height=720,CancellationToken cancellationToken=default)
    {
        if(!await _launchGate.WaitAsync(0,cancellationToken))return Refused("A game launch is already being prepared.");
        try
        {
            RequireActive();
            var selection=data.Select(configName);
            var config=selection.Active;
            if(config is null && target.PinnedProject is { } pin)
            {
                var configs=HammerGameConfig.ForExe(pin.Installation).Configs;
                config=configName is null ? HammerGameConfig.ForMap(configs,pin.Map) ?? (configs.Count==1?configs[0]:null)
                    : configs.SingleOrDefault(c=>c.Name.Equals(configName,StringComparison.OrdinalIgnoreCase));
            }
            if(config is null || config.GoldSrc)throw new InvalidOperationException(selection.Problem??"Select a Source 1 game configuration.");
            var plan=PlaytestRuns.Plan(config,bspPath,Guid.NewGuid().ToString("N"),DateTime.UtcNow,position,angles,width,height);
            var running=GameProcesses(plan.Executable);
            if(preview)return new {ok=true,mode="preview",plan,hiddenDesktop,closeAfterCapture,existingProcesses=running,
                launchAvailable=running.Length==0,note="Commit with expectedBspSha256. A game launch executes its usual startup scripts and can require Steam. No runtime or movement validation has happened."};
            if(!string.Equals(plan.SourceSha256,expectedBspSha256,StringComparison.OrdinalIgnoreCase))throw new IOException("Require expectedBspSha256 from a reviewed preview of the same compiled file.");
            if(running.Length!=0)throw new InvalidOperationException("The selected game is already running. A new playtest will not redirect commands to that session.");
            var prefs=PlaytestPreferences.Snapshot(plan.GameDirectory);
            string archive=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Hammer-MCP","Playtest","runs",plan.RunId);
            PlaytestRuns.RequireSafePath(archive);Directory.CreateDirectory(archive);
            StorePreferences(archive,"before",prefs.Files);
            PlaytestRuns.Stage(plan);
            DesktopProcessLease? child=null;
            try
            {
                RequireActive();
                if(GameProcesses(plan.Executable).Length!=0)throw new InvalidOperationException("A game started while preparing the playtest; launch was cancelled.");
                child=DesktopProcessLauncher.Start(plan.Executable,plan.Arguments,hiddenDesktop,workingDirectory:Directory.GetParent(plan.GameDirectory)!.FullName);
                var state=new RunState(plan,child,prefs,archive,closeAfterCapture);
                if(!_runs.TryAdd(plan.RunId,state))throw new InvalidOperationException("A duplicate run identifier was generated.");
                string? archiveWarning=null;
                try{WriteManifest(state,"launched");}catch(Exception e)when(Recoverable(e)){archiveWarning=e.Message;}
                return new {ok=true,mode="launched",runId=plan.RunId,processId=child.ProcessId,child.ProcessStartedUtcTicks,
                    child.HiddenDesktop,child.DesktopName,map=plan.MapName,plan.SourceSha256,archive,
                    archiveWarning,
                    note="Map loading is asynchronous. Call playtest_observe with this runId. No view or runtime result has been verified yet."};
            }
            catch
            {
                if(child is null)PlaytestRuns.Cleanup(plan);
                throw;
            }
        }
        catch(Exception e)when(Recoverable(e)){return Refused(e.Message);}
        finally{_launchGate.Release();}
    }

    [McpServerTool(Name="playtest_observe",Destructive=false,Idempotent=false,OpenWorld=false)]
    [Description("Observe an owned playtest_run for up to timeoutSeconds1..60 (default30). Verifies sole game PID/start/executable before any normal -hijack status/capture command. Reads only this run's unique log and JPEG. A captured result requires the real status map line between our exact fresh markers, unchanged staged BSP SHA and a complete fresh JPEG. getpos and diagnostics are returned; this proves a uniquely named map was loaded and photographed, not collision or successful traversal. Commands have no wait dependency. On success the image is returned and archived locally. closeAfterCapture from launch requests normal quit and matched preference restoration. On timeout, closeAfterCapture requests normal quit only when a fresh status confirms the owned staging map. Otherwise the session remains available to inspect. Failed map launches and uncertain forwarding commands are never automatically repeated. Existing-process or unknown-state conflicts stop further commands.")]
    public async Task<CallToolResult> Observe(string runId,int timeoutSeconds=30,CancellationToken cancellationToken=default)
    {
        if(!_runs.TryGetValue(runId,out var state))return Error("Unknown runId in this MCP session.");
        if(timeoutSeconds is <1 or >60)return Error("Use timeoutSeconds1..60.");
        if(!await state.Gate.WaitAsync(0,cancellationToken))return Error("Another command is active for this playtest.");
        try
        {
            RequireActive();
            if(state.Cleaned&&state.LastEvidence is not null)
                return Result(state,state.LastEvidence,state.LastImage,"archived","Previously verified capture from this completed run.");
            var deadline=DateTime.UtcNow.AddSeconds(timeoutSeconds);
            do
            {
                cancellationToken.ThrowIfCancellationRequested();
                RequireActive();
                var current=ReadEvidence(state);
                if(current.Evidence.CaptureObserved && current.Image is not null)
                {
                    Archive(state,current.Log,current.Image);
                    state.LastEvidence=current.Evidence;state.LastImage=current.Image;
                    if(state.CloseAfterCapture && !state.Process.HasExited)await Close(state,cancellationToken);
                    if(state.Process.HasExited)FinalizeRun(state);
                    return Result(state,current.Evidence,current.Image,"captured");
                }
                if(state.Process.HasExited)
                {
                    FinalizeRun(state);
                    return Result(state,current.Evidence,null,"exited", "The owned process exited before a complete matching map capture. Check the archived run log.");
                }
                EnsureOwned(state);
                if(!state.CaptureSent)
                {
                    if(DateTime.UtcNow-state.Plan.PlannedUtc>=TimeSpan.FromSeconds(6)&&DateTime.UtcNow-state.LastProbeUtc>TimeSpan.FromSeconds(2)&&
                        await ProbeMap(state,cancellationToken))
                    {
                        if(!state.InitialPositionSent && state.Plan.PositionCommands.Length!=0)
                        {await ForwardScript(state,state.Plan.PositionCommands,cancellationToken);state.InitialPositionSent=true;await Task.Delay(350,cancellationToken);}
                        state.CaptureStartedUtc=DateTime.UtcNow;
                        await Forward(state,state.Plan.CaptureArguments,cancellationToken);
                        state.CaptureSent=true;WriteManifest(state,"capture-requested");
                    }
                }
                await Task.Delay(150,cancellationToken);
            }while(DateTime.UtcNow<deadline);
            var final=ReadEvidence(state);
            if(state.CloseAfterCapture&&!state.Process.HasExited&&await ProbeMap(state,cancellationToken))
            {
                await Close(state,cancellationToken);
                if(state.Process.HasExited)FinalizeRun(state);
                return Result(state,final.Evidence,null,"timeout","The capture timed out. The owned staging map was confirmed, normal quit was requested, and cleanup was attempted after exit.");
            }
            return Result(state,final.Evidence,null,"pending","The bounded wait expired. The same run may be observed again. Nothing was relaunched or force-closed.");
        }
        catch(Exception e)when(Recoverable(e))
        {
            WriteManifest(state,"inspect");
            return new(){IsError=true,Content=[new TextContentBlock{Text=JsonSerializer.Serialize(new{ok=false,mode="inspect",runId,
                exit=PlaytestRuns.DescribeExit(state.Process.ExitCode),error=e.Message+" Inspect this run before retrying any control."})}]};
        }
        finally{state.Gate.Release();}
    }

    [McpServerTool(Name="playtest_control",Destructive=false,Idempotent=false,OpenWorld=false)]
    [Description("Control only the sole owned playtest process using fixed supported local commands. action=capture requests another frame on the next playtest_observe. action=position requires both finite position[x,y,z] and angles[pitch,yaw,roll], uses sv_cheats1/setpos_exact/setang_exact, then queues capture. action=move sends one direction (forward/back/moveleft/moveright/jump/duck) for0.05..3 real seconds and releases it in finally, then queues capture. Durations are wall-clock, not deterministic simulation ticks. action=close requests normal quit, waits at most8seconds and restores matching temporary files/preferences only after the process has exited and no same-named game is running. action=cleanup performs that cleanup on an exited owned run. No arbitrary commands, external process control, map switching or force-termination. A cancellation during movement still attempts the release command after verifying ownership.")]
    public async Task<object> Control(string runId,string action="capture",float[]?position=null,float[]?angles=null,
        string?direction=null,double seconds=0.5,CancellationToken cancellationToken=default)
    {
        if(!_runs.TryGetValue(runId,out var state))return Refused("Unknown runId in this MCP session.");
        if(!await state.Gate.WaitAsync(0,cancellationToken))return Refused("Another command is active for this playtest.");
        bool dispatched=false;
        try
        {
            RequireActive();
            if(action=="cleanup")
            {if(!state.Process.HasExited)throw new InvalidOperationException("The owned game is still running.");dispatched=true;FinalizeRun(state);return new{ok=true,mode="cleaned",state.Cleanup,state.Restored,state.ArchivedArtifacts,exit=PlaytestRuns.DescribeExit(state.Process.ExitCode)};}
            EnsureOwned(state);
            if(action=="close")
            {dispatched=true;await Close(state,cancellationToken);if(state.Process.HasExited)FinalizeRun(state);return new{ok=state.Process.HasExited,mode=state.Process.HasExited?"closed":"closing",state.Cleanup,state.Restored,state.ArchivedArtifacts,exit=PlaytestRuns.DescribeExit(state.Process.ExitCode)};}
            if(action is not("capture" or "position" or "move"))throw new ArgumentException("Use capture,position,move,close or cleanup.");
            var evidence=ReadEvidence(state);
            if(!await ProbeMap(state,cancellationToken))throw new InvalidOperationException("The current game status does not show the expected staging map. No control was sent.");
            if(action=="position")
            {
                if(position is null||angles is null)throw new ArgumentException("Supply both position and angles.");
                var command=PlaytestRuns.CameraCommands(position,angles);
                dispatched=true;
                await ForwardScript(state,command,cancellationToken);
                await Task.Delay(350,cancellationToken);
            }
            if(action=="move")
            {
                if(direction is null||!new[]{"forward","back","moveleft","moveright","jump","duck"}.Contains(direction,StringComparer.Ordinal)||!double.IsFinite(seconds)||seconds is <0.05 or >3)
                    throw new ArgumentException("Use an allowed direction and0.05..3 seconds.");
                dispatched=true;
                await PlaytestRuns.HoldInputAsync(async()=>{await ForwardScript(state,[PlaytestRuns.InputCommand(direction,true)],cancellationToken);},
                    async()=>{if(!state.Process.HasExited)await ForwardScript(state,[PlaytestRuns.InputCommand(direction,false)],CancellationToken.None);},seconds,cancellationToken);
                await Task.Delay(200,cancellationToken);
            }
            ResetCapture(state);
            return new{ok=true,mode="capture-queued",runId,note="Call playtest_observe for fresh positions and a JPEG. Movement/collision has not been declared successful."};
        }
        catch(Exception e)when(Recoverable(e)){return new{ok=false,mode=dispatched?"inspect":"refused",error=e.Message+(dispatched?" A game command or cleanup may have occurred. Inspect the run before retrying.":"")};}
        finally{state.Gate.Release();}
    }

    private void RequireActive()
    {if(target.Control.Paused)throw new InvalidOperationException("The agent is paused.");if(target.Changes.AskUser)throw new InvalidOperationException("Game control requires Auto mode without pending approval.");}
    private static int[] GameProcesses(string exe)=>Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)).Select(p=>{using(p)return p.Id;}).ToArray();
    private static void EnsureOwned(RunState state)
    {
        if(state.Process.HasExited)throw new InvalidOperationException("The owned game exited.");
        int[] pids=GameProcesses(state.Plan.Executable);
        if(pids.Length!=1||pids[0]!=state.Process.ProcessId)throw new InvalidOperationException("The game process set changed; no forwarding command was sent.");
        using var process=Process.GetProcessById(state.Process.ProcessId);
        if(process.StartTime.ToUniversalTime().Ticks!=state.Process.ProcessStartedUtcTicks||!string.Equals(process.MainModule?.FileName,state.Plan.Executable,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The owned game identity changed; no forwarding command was sent.");
    }
    private static async Task Forward(RunState state,string[] arguments,CancellationToken cancel)
    {
        EnsureOwned(state);
        using var command=DesktopProcessLauncher.Start(state.Plan.Executable,arguments,state.Process.HiddenDesktop,state.Process.DesktopName,
            Directory.GetParent(state.Plan.GameDirectory)!.FullName);
        var deadline=DateTime.UtcNow.AddSeconds(3);
        while(!command.HasExited && DateTime.UtcNow<deadline)await Task.Delay(30,cancel);
        if(!command.HasExited || command.ExitCode!=0)throw new InvalidOperationException("The normal game forwarding process did not complete successfully. Its outcome is uncertain; no command is retried.");
    }
    private static async Task<bool> ProbeMap(RunState state,CancellationToken cancel)
    {
        state.LastProbeUtc=DateTime.UtcNow;
        var result=await ForwardScript(state,["status"],cancel);
        return PlaytestRuns.StatusMapBetween(result.Text,result.Begin,result.End)==state.Plan.MapName;
    }

    private static async Task<(string Text,string Begin,string End)> ForwardScript(RunState state,string[] commands,CancellationToken cancel,bool waitForEnd=true)
    {
        EnsureOwned(state);
        string token="hmcp_"+state.Plan.RunId+"_"+Guid.NewGuid().ToString("N"),begin=token+"_BEGIN",end=token+"_END";
        string name=token+".cfg",path=Path.Combine(state.Plan.GameDirectory,"cfg",name);
        PlaytestRuns.RequireSafePath(path);
        byte[] bytes=System.Text.Encoding.ASCII.GetBytes("echo "+begin+"\n"+string.Join('\n',commands)+"\necho "+end+"\n");
        string hash=Convert.ToHexString(SHA256.HashData(bytes));
        using(var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None))file.Write(bytes);
        state.TransientConfigs.Add(path,hash);
        bool completed=false;
        try
        {
            await Forward(state,["-hijack","+exec",name],cancel);
            if(!waitForEnd)return("",begin,end);
            var deadline=DateTime.UtcNow.AddSeconds(3);
            do
            {
                EnsureOwned(state);
                if(File.Exists(Path.Combine(state.Plan.GameDirectory,state.Plan.LogName)))
                {
                    var log=PlaytestArtifacts.Console(state.Plan.GameDirectory,state.Plan.LogName,1_048_576);
                    string[] lines=PlaytestRuns.NormalizeEngineLog(log.Text).Split('\n');
                    int at=Array.FindLastIndex(lines,l=>l.Trim()==begin),stop=Array.FindLastIndex(lines,l=>l.Trim()==end);
                    if(at>=0&&stop>at){completed=true;return(log.Text,begin,end);}
                }
                await Task.Delay(60,cancel);
            }while(DateTime.UtcNow<deadline);
            throw new TimeoutException("The typed game script was forwarded once, but its final marker was not observed.");
        }
        finally
        {
            if(completed&&File.Exists(path)&&PlaytestRuns.HashFile(path)==hash)
            {File.Delete(path);state.TransientConfigs.Remove(path);}
        }
    }
    private static (PlaytestRunEvidence Evidence,PlaytestConsoleArtifact? Log,PlaytestScreenshotArtifact? Image) ReadEvidence(RunState state)
    {
        PlaytestConsoleArtifact?log=null;PlaytestScreenshotArtifact?image=null;
        if(File.Exists(Path.Combine(state.Plan.GameDirectory,state.Plan.LogName)))log=PlaytestArtifacts.Console(state.Plan.GameDirectory,state.Plan.LogName,1_048_576);
        if(File.Exists(Path.Combine(state.Plan.GameDirectory,"screenshots",state.Plan.ScreenshotName)))
        {
            try
            {
                var shot=PlaytestArtifacts.Screenshot(state.Plan.GameDirectory,state.Plan.ScreenshotName);
                if(shot.WrittenUtc>=state.CaptureStartedUtc.AddSeconds(-1)&&shot.Bytes.AsSpan().EndsWith(new byte[]{255,217}))image=shot;
            }
            catch(IOException){}
        }
        var evidence=PlaytestRuns.Evidence(state.Plan with{PlannedUtc=state.CaptureStartedUtc},log?.Text??"",log?.WrittenUtc??DateTime.MinValue,
            !state.Cleaned&&PlaytestRuns.BspMatches(state.Plan),image is not null);
        return(evidence,log,image);
    }
    private static async Task Close(RunState state,CancellationToken cancel)
    {
        if(!await ProbeMap(state,cancel))throw new InvalidOperationException("The expected staging map could not be confirmed before normal quit.");
        await ForwardScript(state,["quit"],cancel,waitForEnd:false);
        var deadline=DateTime.UtcNow.AddSeconds(8);
        while(!state.Process.HasExited&&DateTime.UtcNow<deadline)await Task.Delay(80,cancel);
    }
    private static void ResetCapture(RunState state)
    {
        string path=Path.Combine(state.Plan.GameDirectory,"screenshots",state.Plan.ScreenshotName);
        if(File.Exists(path))
        {
            if(state.ImageHash is null||PlaytestRuns.HashFile(path)!=state.ImageHash)throw new IOException("The previous capture is not an unchanged archived image. Observe the existing capture before requesting another.");
            File.Delete(path);
        }
        state.ImageHash=null;state.CaptureSent=false;state.CaptureStartedUtc=DateTime.UtcNow;
        state.LastEvidence=null;state.LastImage=null;
        WriteManifest(state,"capture-queued");
    }
    private static void Archive(RunState state,PlaytestConsoleArtifact?log,PlaytestScreenshotArtifact image)
    {
        string hash=Convert.ToHexString(SHA256.HashData(image.Bytes));
        if(state.ImageHash==hash)return;
        state.CaptureNumber++;
        string file=Path.Combine(state.Archive,$"capture{state.CaptureNumber:D3}.jpg");
        using(var dst=new FileStream(file,FileMode.CreateNew,FileAccess.Write,FileShare.None))dst.Write(image.Bytes);
        if(log is not null)File.WriteAllText(Path.Combine(state.Archive,$"console{state.CaptureNumber:D3}.log"),log.Text);
        state.ImageHash=hash;WriteManifest(state,"captured");
    }
    private static void FinalizeRun(RunState state)
    {
        if(state.Cleaned)return;
        if(!state.Process.HasExited||GameProcesses(state.Plan.Executable).Length!=0)throw new InvalidOperationException("The game is not idle; temporary files and preferences were retained.");
        if(state.Restored is null)
        {
            var post=PlaytestPreferences.Snapshot(state.Plan.GameDirectory);StorePreferences(state.Archive,"after",post.Files);
            string token=PlaytestPreferences.Token(state.Preferences);
            if(GameProcesses(state.Plan.Executable).Length!=0)throw new InvalidOperationException("Another game started before preference restoration; the snapshot was retained.");
            state.Restored=PlaytestPreferences.Restore(state.Preferences,token);
        }
        state.Cleanup=PlaytestRuns.Cleanup(state.Plan);
        foreach(var file in state.TransientConfigs.ToArray())
        {
            PlaytestRuns.RequireSafePath(file.Key);
            if(File.Exists(file.Key)&&PlaytestRuns.HashFile(file.Key)==file.Value){File.Delete(file.Key);state.TransientConfigs.Remove(file.Key);}
        }
        var log=File.Exists(Path.Combine(state.Plan.GameDirectory,state.Plan.LogName))?PlaytestArtifacts.Console(state.Plan.GameDirectory,state.Plan.LogName,1_048_576):null;
        if(log is not null)File.WriteAllText(Path.Combine(state.Archive,"console-final.log"),log.Text);
        if(GameProcesses(state.Plan.Executable).Length!=0)throw new InvalidOperationException("A game started before artifact cleanup; original artifacts were retained.");
        state.ArchivedArtifacts=PlaytestRunArtifacts.ArchiveAndRemove(state.Plan,state.Archive,state.ImageHash);
        state.Cleaned=true;
        WriteManifest(state,"closed");
    }
    private static void StorePreferences(string archive,string phase,IReadOnlyList<PlaytestPreferenceFile> files)
    {
        string folder=Path.Combine(archive,"preferences-"+phase);Directory.CreateDirectory(folder);
        foreach(var file in files)
            if(file.Original is not null)
            {
                string path=Path.Combine(folder,file.Name);
                if(File.Exists(path))
                {
                    if(File.ReadAllBytes(path).AsSpan().SequenceEqual(file.Original))continue;
                    path+="."+Guid.NewGuid().ToString("N");
                }
                using var dst=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);dst.Write(file.Original);
            }
    }
    private static void WriteManifest(RunState state,string mode)=>File.WriteAllText(Path.Combine(state.Archive,"run.json"),JsonSerializer.Serialize(new
    {mode,state.Plan,state.Process.ProcessId,state.Process.ProcessStartedUtcTicks,state.Process.DesktopName,state.CaptureNumber,state.Cleaned,state.Cleanup,state.Restored,
        state.ArchivedArtifacts,exit=PlaytestRuns.DescribeExit(state.Process.ExitCode)}));
    private static CallToolResult Result(RunState state,PlaytestRunEvidence evidence,PlaytestScreenshotArtifact?image,string mode,string?note=null)
    {
        var content=new List<ContentBlock>{new TextContentBlock{Text=JsonSerializer.Serialize(new{ok=evidence.CaptureObserved,mode,runId=state.Plan.RunId,
            evidence,processId=state.Process.ProcessId,exited=state.Process.HasExited,exit=PlaytestRuns.DescribeExit(state.Process.ExitCode),
            state.Archive,state.CaptureNumber,state.Cleanup,state.Restored,state.ArchivedArtifacts,
            note=note??"Fresh game capture from the owned local run. Player movement and collision require review of the positions and geometry."})}};
        if(image is not null)content.Add(ImageContentBlock.FromBytes(image.Bytes,image.MimeType));
        return new(){Content=content};
    }
    private static bool Recoverable(Exception e)=>e is ArgumentException or IOException or InvalidOperationException or UnauthorizedAccessException or NotSupportedException or Win32Exception or JsonException or OverflowException or TimeoutException;
    private static object Refused(string reason)=>new{ok=false,mode="refused",error=reason};
    private static CallToolResult Error(string reason)=>new(){IsError=true,Content=[new TextContentBlock{Text=reason}]};
}
