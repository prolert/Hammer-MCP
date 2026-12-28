using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HammerMcp.Core.Compile;

public sealed record ToolsPlusProcessResult(int? ExitCode,string Output,double ElapsedMs,bool TimedOut,bool OutputLimit);
public interface IToolsPlusProcessRunner
{
    Task<ToolsPlusProcessResult> RunAsync(ToolsPlusCommand command,string directory,string logPath,TimeSpan timeout,CancellationToken cancel);
}
public sealed record ToolsPlusStageResult(string Stage,string Executable,IReadOnlyList<string> Arguments,
    int? ExitCode,double ElapsedMs,string LogPath,bool Ok,IReadOnlyList<ToolsPlusFinding> Findings);
public sealed record ToolsPlusBuildResult(bool Ok,string Mode,string SourcePath,string SourceHash,string OutputDirectory,
    string CopiedMap,string? BspPath,string? BspHash,string ReportPath,IReadOnlyList<ToolsPlusStageResult> Stages,
    IReadOnlyList<ToolsPlusFinding> Findings,bool SavedOnly=true,bool GameStarted=false);

/// <summary>Compiles an immutable saved-map copy into one fresh directory with fixed Tools++ stages.</summary>
public sealed class ToolsPlusCompiler(IToolsPlusProcessRunner? runner=null,string? resultRoot=null)
{
    private readonly IToolsPlusProcessRunner _runner=runner??new ToolsPlusProcessRunner();
    private readonly string _resultRoot=resultRoot??Path.Combine(Path.GetTempPath(),"Hammer-MCP","ToolsPlus");
    public static string Hash(string path)
    {
        using var stream=File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    public async Task<ToolsPlusBuildResult> BuildAsync(ToolsPlusPlan plan,TimeSpan timeout,
        Func<bool>? stillCurrent=null,CancellationToken cancellationToken=default)
    {
        if(timeout<TimeSpan.FromSeconds(1)||timeout>TimeSpan.FromHours(2))throw new ArgumentException("Timeout must be one second to two hours.");
        if (!Path.IsPathFullyQualified(_resultRoot))throw new ArgumentException("Use a full result-root path.");
        if(stillCurrent?.Invoke()==false)throw new InvalidOperationException("Selected editor, map or approval changed before compilation.");
        string directory=Path.Combine(_resultRoot,Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string map=Path.Combine(directory,Path.GetFileName(plan.MapPath));
        string bsp=Path.ChangeExtension(map,".bsp");
        string report=Path.Combine(directory,"build-report.json");
        string sourceHash;
        // A writer cannot race the copy. A changed input is reported again at the end of the run.
        using(var input=new FileStream(plan.MapPath,FileMode.Open,FileAccess.Read,FileShare.Read))
        {
            if(input.Length is <=0 or >256*1024*1024)throw new InvalidDataException("Saved VMF must be nonempty and at most 256 MiB.");
            using(var output=new FileStream(map,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                await input.CopyToAsync(output,cancellationToken);
            input.Position=0;
            sourceHash=Convert.ToHexString(await SHA256.HashDataAsync(input,cancellationToken)).ToLowerInvariant();
        }
        var stages=new List<ToolsPlusStageResult>();
        var findings=new List<ToolsPlusFinding>();
        string? staged=null;
        try
        {
            // Relative instances require a dependency-aware export. Do not silently compile them from a new root.
            using(var text=File.OpenText(map))
            {
                string? line;
                while((line=await text.ReadLineAsync(cancellationToken)) is not null)
                    if(Regex.IsMatch(line,"(?i)\"classname\"\\s+\"func_instance\""))
                        throw new InvalidDataException("Isolated Tools++ copies currently require collapsed instances. Resolve func_instance dependencies in Hammer before building.");
            }
            if(plan.ConfiguredFgd is not null && plan.GameDataName is not null)
                staged=StageFgd(plan,directory);
            foreach(var command in plan.CommandsFor(map,staged))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if(stillCurrent?.Invoke()==false)throw new InvalidOperationException("Selected editor or map changed; remaining compiler stages were stopped.");
                string log=Path.Combine(directory,command.Stage+".log");
                var result=await _runner.RunAsync(command,directory,log,timeout,cancellationToken);
                var current=ToolsPlusDiagnostics.Parse(command.Stage,result.ExitCode,result.Output).ToList();
                if(result.TimedOut)current.Add(new(command.Stage,"error","timeout","Compiler exceeded its stage timeout; its owned process tree was stopped."));
                if(result.OutputLimit)current.Add(new(command.Stage,"error","output-limit","Compiler exceeded the 16 MiB log budget; its owned process tree was stopped."));
                bool ok=ToolsPlusDiagnostics.Succeeded(result.ExitCode,current);
                if(ok)
                {
                    try { VerifyArtifact(bsp,command.Stage,plan.Strata); }
                    catch(Exception ex) when(ex is IOException or InvalidDataException or ArgumentException)
                    { current.Add(new(command.Stage,"error","artifact",ex.Message));ok=false; }
                }
                findings.AddRange(current);
                stages.Add(new(command.Stage,command.Executable,command.Arguments,result.ExitCode,result.ElapsedMs,log,ok,current));
                if(!ok)break;
            }
        }
        catch(Exception ex) when(ex is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { findings.Add(new("pipeline","error","pipeline",ex.Message)); }
        try
        {
            if(Hash(plan.MapPath)!=sourceHash || Hash(map)!=sourceHash)
                findings.Add(new("pipeline","error","source-changed","The source or private VMF copy changed during compilation; inspect before using this result."));
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
        { findings.Add(new("pipeline","error","source-changed","A build input became unavailable: "+ex.Message)); }
        try
        {
            if(stillCurrent?.Invoke()==false)
                findings.Add(new("pipeline","error","target-changed","Selected editor/map changed during the last compiler stage. The saved-only result was retained for inspection."));
        }
        catch(Exception ex) when(ex is IOException or InvalidOperationException)
        { findings.Add(new("pipeline","error","target-changed",ex.Message)); }
        bool success=stages.Count==3 && stages.All(s=>s.Ok) && findings.All(f=>f.Severity!="error");
        var build=new ToolsPlusBuildResult(success,success?"compiled":"failed",plan.MapPath,sourceHash,directory,map,
            File.Exists(bsp)?bsp:null,File.Exists(bsp)?Hash(bsp):null,report,stages,findings);
        using(var stream=new FileStream(report,FileMode.CreateNew,FileAccess.Write,FileShare.Read))
            await JsonSerializer.SerializeAsync(stream,build,new JsonSerializerOptions{WriteIndented=true},cancellationToken);
        return build;
    }

    private static string StageFgd(ToolsPlusPlan plan,string output)
    {
        string destination=Path.Combine(output,"compile-resources");
        Directory.CreateDirectory(destination);
        string originRoot=Path.GetDirectoryName(plan.ConfiguredFgd!)!;
        string rootWithSlash=Path.GetFullPath(originRoot)+Path.DirectorySeparatorChar;
        var pending=new Queue<(string Source,string Relative)>();
        pending.Enqueue((plan.ConfiguredFgd!,plan.GameDataName!));
        var visited=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long bytes=0;
        while(pending.TryDequeue(out var item))
        {
            if(!visited.Add(item.Relative))continue;
            if(visited.Count>64)throw new InvalidDataException("FGD include closure exceeds 64 files.");
            string source=Path.GetFullPath(item.Source);
            string relative=item.Relative.Replace('\\',Path.DirectorySeparatorChar).Replace('/',Path.DirectorySeparatorChar);
            string dest=Path.GetFullPath(Path.Combine(destination,relative));
            if(!source.StartsWith(rootWithSlash,StringComparison.OrdinalIgnoreCase) ||
                !dest.StartsWith(destination+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase) || !File.Exists(source))
                throw new InvalidDataException("Configured FGD include is missing or leaves its source directory.");
            var info=new FileInfo(source);
            if(info.Length>4*1024*1024 || (bytes+=info.Length)>16*1024*1024)
                throw new InvalidDataException("FGD include closure exceeds its byte budget.");
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(source,dest,false);
            string text=File.ReadAllText(dest);
            foreach(Match include in Regex.Matches(text,"(?im)^\\s*@include\\s+\"([^\"]+)\""))
            {
                string path=include.Groups[1].Value.Replace('\\',Path.DirectorySeparatorChar);
                if(Path.IsPathRooted(path))throw new InvalidDataException("Use relative configured FGD includes.");
                pending.Enqueue((Path.Combine(Path.GetDirectoryName(source)!,path),Path.Combine(Path.GetDirectoryName(relative)??"",path)));
            }
        }
        return destination;
    }

    private static void VerifyArtifact(string bsp,string stage,bool strata)
    {
        if(!File.Exists(bsp))throw new InvalidDataException("Compiler returned success without a fresh BSP in the private output directory.");
        using var input=File.OpenRead(bsp);
        Span<byte> header=stackalloc byte[1036];
        input.ReadExactly(header);
        int version=BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
        if(!header[..4].SequenceEqual("VBSP"u8) || version is <19 or >29 || (strata && version!=25))
            throw new InvalidDataException("BSP header/version does not match the selected Source 1 format.");
        for(int i=0;i<64;i++)
        {
            int offset=BinaryPrimitives.ReadInt32LittleEndian(header[(8+16*i)..]);
            int length=BinaryPrimitives.ReadInt32LittleEndian(header[(12+16*i)..]);
            if(length<0 || (length>0 && (offset<1036 || offset>input.Length-length)))
                throw new InvalidDataException("BSP contains an out-of-range lump.");
        }
        string prt=Path.ChangeExtension(bsp,".prt");
        if(!File.Exists(prt) || new FileInfo(prt).Length==0)
            throw new InvalidDataException("VBSP++ produced no fresh portal file; full VIS cannot proceed.");
        int clusters;
        using(var portal=File.OpenText(prt))
            if(portal.ReadLine()!="PRT1" || !int.TryParse(portal.ReadLine(),out clusters) || clusters is <=0 or >10000000)
                throw new InvalidDataException("Portal file has no valid PRT1 cluster count.");
        if(stage!="vbsp++")
        {
            int visOffset=BinaryPrimitives.ReadInt32LittleEndian(header[(8+16*4)..]);
            int visLength=BinaryPrimitives.ReadInt32LittleEndian(header[(12+16*4)..]);
            if(visLength<=4)throw new InvalidDataException("VVIS++ produced no visibility data.");
            int unpacked=BinaryPrimitives.ReadInt32LittleEndian(header[(20+16*4)..]);
            if(unpacked==0)
            {
                input.Position=visOffset;
                Span<byte> count=stackalloc byte[4];
                input.ReadExactly(count);
                if(BinaryPrimitives.ReadInt32LittleEndian(count)!=clusters || visLength<4L+8L*clusters)
                    throw new InvalidDataException("Visibility and PRT cluster counts differ or the visibility table is truncated.");
            }
        }
        if(stage=="vrad++" && BinaryPrimitives.ReadInt32LittleEndian(header[(12+16*53)..])<=0)
            throw new InvalidDataException("VRAD++ produced no HDR lightdata for the selected Full HDR profile.");
    }
}

/// <summary>Runs only a command already selected by ToolsPlusPlan. Each stage owns one child process tree.</summary>
public sealed class ToolsPlusProcessRunner : IToolsPlusProcessRunner
{
    public async Task<ToolsPlusProcessResult> RunAsync(ToolsPlusCommand command,string directory,string logPath,TimeSpan timeout,CancellationToken cancel)
    {
        var start=new ProcessStartInfo(command.Executable) {
            WorkingDirectory=directory,UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardOutput=true,RedirectStandardError=true
        };
        foreach(var arg in command.Arguments)start.ArgumentList.Add(arg);
        using var process=new Process{StartInfo=start};
        using var writer=new StreamWriter(new FileStream(logPath,FileMode.CreateNew,FileAccess.Write,FileShare.Read),new UTF8Encoding(false));
        using var timeoutSource=new CancellationTokenSource(timeout);
        using var limitSource=new CancellationTokenSource();
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(cancel,timeoutSource.Token,limitSource.Token);
        using var writeGate=new SemaphoreSlim(1,1);
        var output=new StringBuilder();
        long bytes=0;
        bool limited=false;
        var watch=Stopwatch.StartNew();
        process.Start();
        async Task Pump(StreamReader source)
        {
            char[] buffer=new char[4096];
            try
            {
                int n;
                while((n=await source.ReadAsync(buffer,linked.Token))!=0)
                {
                    if(Interlocked.Add(ref bytes,Encoding.UTF8.GetByteCount(buffer,0,n))>16*1024*1024)
                    { limited=true;await limitSource.CancelAsync();break; }
                    await writeGate.WaitAsync(CancellationToken.None);
                    try { await writer.WriteAsync(buffer.AsMemory(0,n),CancellationToken.None);output.Append(buffer,0,n); }
                    finally { writeGate.Release(); }
                }
            }
            catch(OperationCanceledException) when(linked.IsCancellationRequested) { }
        }
        var stdout=Pump(process.StandardOutput);
        var stderr=Pump(process.StandardError);
        try { await process.WaitForExitAsync(linked.Token); }
        catch(OperationCanceledException) when(linked.IsCancellationRequested)
        {
            try { if(!process.HasExited)process.Kill(entireProcessTree:true); }
            catch(InvalidOperationException) { }
            await process.WaitForExitAsync(CancellationToken.None);
        }
        await Task.WhenAll(stdout,stderr);
        await writer.FlushAsync(CancellationToken.None);
        cancel.ThrowIfCancellationRequested();
        return new(process.ExitCode,output.ToString(),watch.Elapsed.TotalMilliseconds,timeoutSource.IsCancellationRequested,limited);
    }
}
