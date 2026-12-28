using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using HammerMcp.Core.Config;

namespace HammerMcp.Core.Playtest;

public sealed record PlaytestRunPlan(string RunId, string Executable, string GameDirectory, string SourceBsp,
    string SourceSha256, string MapName, string StagedBsp, string ConfigPath, string LogName, string ScreenshotName,
    string Script, string ConfigSha256, string BeginMarker, string EndMarker, DateTime PlannedUtc,
    string[] Arguments, string[] CaptureArguments, string[] PositionArguments)
{
    public string[] PositionCommands { get; init; }=[];
}
public sealed record PlaytestRunCleanup(bool BspRemoved, bool ConfigRemoved, string[] Retained);
public sealed record PlaytestExitInfo(bool Exited,int? Code,string? HexCode,string Kind);
public sealed record PlaytestRunEvidence(bool MapLoaded, bool ScriptCompleted, bool CaptureObserved, bool BspUnchanged,
    string? ObservedMap, PlaytestReport Report)
{
    public bool MovementVerified => false;
    public string BuildIdentity => MapLoaded && BspUnchanged ? "unique-staged-map-and-matching-hash" : "not-verified";
}

/// <summary>Fixed local Source 1 launch/capture commands and evidence. No arbitrary console input is accepted.</summary>
public static class PlaytestRuns
{
    public const long MaxBspBytes = 1_073_741_824;
    private static readonly Regex Identity = new("^[0-9a-f]{32}$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex StatusMap = new(@"^\s*map\s*:\s*(?<map>[a-zA-Z0-9_/-]+)(?:\s|$)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);

    public static PlaytestRunPlan Plan(HammerGameConfig config, string bspPath, string runId, DateTime plannedUtc,
        float[]? position = null, float[]? angles = null, int width = 1280, int height = 720)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (!Identity.IsMatch(runId) || plannedUtc.Kind != DateTimeKind.Utc) throw new ArgumentException("Use a generated 32-character run ID and UTC time.");
        if (!config.Tools.TryGetValue("GameExe", out string? exe) || string.IsNullOrWhiteSpace(exe)) throw new ArgumentException("The selected game configuration requires GameExe.");
        exe = FullFile(exe, ".exe");
        string name = Path.GetFileName(exe);
        if (!new[] { "momentum.exe", "hl2.exe", "portal2.exe", "garrysmod.exe" }.Contains(name, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("Supported Source 1 executables are momentum.exe, hl2.exe, portal2.exe and garrysmod.exe.");
        if (width is < 320 or > 1920 || height is < 240 or > 1080) throw new ArgumentException("Capture dimensions must be 320..1920 by 240..1080.");
        string? game = config.GameDir;
        if (name.Equals("momentum.exe", StringComparison.OrdinalIgnoreCase))
        {
            // Tools++ configs hosted by Garry's Mod Hammer++ may still have the host's GameDir.
            string current = Path.GetDirectoryName(exe)!;
            for (int i = 0; i < 4; i++)
            {
                string candidate = Path.Combine(current, "momentum");
                if (File.Exists(Path.Combine(candidate, "gameinfo.txt"))) { game = candidate; break; }
                current = Path.GetDirectoryName(current) ?? current;
            }
        }
        if (game is null || !Path.IsPathFullyQualified(game) || !File.Exists(Path.Combine(game,"gameinfo.txt"))) throw new ArgumentException("A Source 1 game directory containing gameinfo.txt is required.");
        game = Path.GetFullPath(game);
        RequireSafePath(game);
        string source = FullFile(bspPath, ".bsp");
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        CheckBsp(input);
        input.Position = 0;
        string sourceHash = Convert.ToHexString(SHA256.HashData(input));
        string map = "hmcp_" + runId;
        string begin = "HMCP_" + runId + "_BEGIN", end = "HMCP_" + runId + "_END";
        string script = $"hideconsole\ngameui_hide\necho {begin}\nstatus\ngetpos\njpeg {map} 90\necho {end}\n";
        string[] initial = [..(name.Equals("momentum.exe",StringComparison.OrdinalIgnoreCase)?Array.Empty<string>():["-game",game]),
            "-console", "-novid", "-nojoy", "-nosound", "-insecure", "-windowed",
            "-w", width.ToString(CultureInfo.InvariantCulture), "-h", height.ToString(CultureInfo.InvariantCulture),
            "+con_logfile", map+".log", "+mat_hdr_level","2", "+sv_lan", "1", "+map", map];
        if ((position is null) != (angles is null)) throw new ArgumentException("Supply both position and angles, or neither.");
        return new PlaytestRunPlan(runId,exe,game,source,sourceHash,map,Path.Combine(game,"maps",map+".bsp"),
            Path.Combine(game,"cfg",map+".cfg"),map+".log",map+".jpg",script,
            Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(script))),begin,end,plannedUtc,
            initial,["-hijack", "+exec", map+".cfg"],position is null ? [] : CameraArguments(position,angles!))
            {PositionCommands=position is null?[]:CameraCommands(position,angles!)};
    }

    public static string[] CameraArguments(float[] position,float[] angles)
    {
        Vector(position,65536);Vector(angles,3600);
        return ["-hijack","+sv_cheats","1","+setpos_exact",..position.Select(Format),"+setang_exact",..angles.Select(Format)];
    }

    public static string[] CameraCommands(float[] position,float[] angles)
    {
        Vector(position,65536);Vector(angles,3600);
        return ["sv_cheats 1","setpos_exact "+string.Join(' ',position.Select(Format)),"setang_exact "+string.Join(' ',angles.Select(Format))];
    }

    public static string InputCommand(string direction,bool pressed)
    {
        if(!new[]{"forward","back","moveleft","moveright","jump","duck"}.Contains(direction,StringComparer.Ordinal))
            throw new ArgumentException("Use an allowed movement direction.");
        return (pressed?"+":"-")+direction;
    }

    public static PlaytestExitInfo DescribeExit(int? code)=>new(code is not null,code,
        code is null?null:"0x"+unchecked((uint)code.Value).ToString("X8",CultureInfo.InvariantCulture),code switch
        {
            null=>"running",0=>"normal",unchecked((int)0xc0000005)=>"access-violation",
            unchecked((int)0xc0000017)=>"out-of-memory",unchecked((int)0xc000001d)=>"illegal-instruction",
            unchecked((int)0xc0000409)=>"stack-buffer-overrun",_=>"nonzero"
        });

    public static async Task HoldInputAsync(Func<Task> press,Func<Task> release,double seconds,CancellationToken cancel=default)
    {
        if(!double.IsFinite(seconds)||seconds is <0.05 or >3)throw new ArgumentOutOfRangeException(nameof(seconds));
        try{await press();await Task.Delay(TimeSpan.FromSeconds(seconds),cancel);}
        finally{await release();}
    }

    public static void Stage(PlaytestRunPlan plan)
    {
        Validate(plan);
        using var source = new FileStream(plan.SourceBsp,FileMode.Open,FileAccess.Read,FileShare.Read);
        CheckBsp(source); source.Position = 0;
        if (Convert.ToHexString(SHA256.HashData(source)) != plan.SourceSha256) throw new IOException("The compiled BSP changed after preview.");
        source.Position = 0;
        foreach (string path in new[] { plan.StagedBsp,plan.ConfigPath,Path.Combine(plan.GameDirectory,plan.LogName),Path.Combine(plan.GameDirectory,"screenshots",plan.ScreenshotName) })
        {
            RequireSafePath(path);
            if (Path.Exists(path)) throw new IOException("Run artifacts already exist. Preview a fresh run.");
        }
        Directory.CreateDirectory(Path.GetDirectoryName(plan.StagedBsp)!);
        Directory.CreateDirectory(Path.GetDirectoryName(plan.ConfigPath)!);
        bool created = false;
        try
        {
            using (var output = new FileStream(plan.StagedBsp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            { created = true; source.CopyTo(output); }
            using var config = new FileStream(plan.ConfigPath,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            config.Write(Encoding.ASCII.GetBytes(plan.Script));
        }
        catch
        {
            if (created) RemoveMatching(plan.StagedBsp,plan.SourceSha256);
            throw;
        }
    }

    public static PlaytestRunCleanup Cleanup(PlaytestRunPlan plan)
    {
        Validate(plan);
        var keep = new List<string>();
        bool Remove(string path,string hash)
        {
            bool removed = RemoveMatching(path,hash);
            if (!removed && File.Exists(path)) keep.Add(path);
            return removed;
        }
        return new(Remove(plan.StagedBsp,plan.SourceSha256),Remove(plan.ConfigPath,plan.ConfigSha256),keep.ToArray());
    }

    public static bool BspMatches(PlaytestRunPlan plan)
    {
        Validate(plan);
        return File.Exists(plan.StagedBsp) && HashFile(plan.StagedBsp) == plan.SourceSha256;
    }

    public static PlaytestRunEvidence Evidence(PlaytestRunPlan plan, string log, DateTime writtenUtc, bool bspUnchanged, bool freshScreenshot)
    {
        Validate(plan);
        if (log.Length>1_048_576 || log.Contains('\0')) throw new ArgumentException("Playtest log must be bounded text.");
        var lines=NormalizeEngineLog(log).Split('\n');
        int begin=Array.FindLastIndex(lines,l=>l.Trim()==plan.BeginMarker);
        int end=Array.FindLastIndex(lines,l=>l.Trim()==plan.EndMarker);
        bool fresh=writtenUtc.Kind==DateTimeKind.Utc && writtenUtc>=plan.PlannedUtc.AddSeconds(-2);
        string? observed=null;
        if (fresh && begin>=0)
            for(int i=begin+1;i<(end>begin?end:lines.Length);i++)
                if(StatusMap.Match(lines[i]) is { Success:true } m) observed=m.Groups["map"].Value;
        bool loaded=fresh && observed==plan.MapName;
        bool completed=fresh && begin>=0 && end>begin;
        string text=begin>=0 ? string.Join('\n',lines[(begin+1)..]) : log;
        return new(loaded,completed,loaded && completed && bspUnchanged && freshScreenshot,bspUnchanged,observed,
            PlaytestReports.Parse(text,plan.MapName));
    }

    public static string NormalizeEngineLog(string text)=>Regex.Replace(text.Replace("\r\n","\n",StringComparison.Ordinal).Replace('\r','\n'),
        @"(?m)^\s*\[(?:engine|client_mo|client|vstdlib|console)\]\s*", "",RegexOptions.CultureInvariant|RegexOptions.NonBacktracking);

    public static string? StatusMapBetween(string text,string beginMarker,string endMarker)
    {
        if(text.Length>1_048_576||text.Contains('\0'))throw new ArgumentException("Status evidence must be bounded text.");
        string[] lines=NormalizeEngineLog(text).Split('\n');
        int begin=Array.FindLastIndex(lines,l=>l.Trim()==beginMarker),end=Array.FindLastIndex(lines,l=>l.Trim()==endMarker);
        if(begin<0||end<=begin)return null;
        string? found=null;
        for(int i=begin+1;i<end;i++)if(StatusMap.Match(lines[i]) is {Success:true}match)found=match.Groups["map"].Value;
        return found;
    }

    public static string HashFile(string path)
    {
        RequireSafePath(path);
        using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    public static void RequireSafePath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\",StringComparison.Ordinal) || path.AsSpan(Path.GetPathRoot(path)!.Length).Contains(':'))
            throw new ArgumentException("Use an absolute local path without streams.");
        for (string? item=Path.GetFullPath(path); !string.IsNullOrEmpty(item);item=Path.GetDirectoryName(item))
            if(Path.Exists(item) && (File.GetAttributes(item)&FileAttributes.ReparsePoint)!=0)
                throw new IOException("Playtest files cannot traverse redirected paths.");
    }

    private static void Validate(PlaytestRunPlan plan)
    {
        if(!Identity.IsMatch(plan.RunId) || plan.MapName!="hmcp_"+plan.RunId || plan.StagedBsp!=Path.Combine(plan.GameDirectory,"maps",plan.MapName+".bsp") ||
            plan.ConfigPath!=Path.Combine(plan.GameDirectory,"cfg",plan.MapName+".cfg") || plan.ConfigSha256!=Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(plan.Script))))
            throw new InvalidDataException("Invalid playtest plan.");
        RequireSafePath(plan.GameDirectory);RequireSafePath(plan.StagedBsp);RequireSafePath(plan.ConfigPath);
    }
    private static string FullFile(string path,string extension)
    {
        RequireSafePath(path);
        if(!path.EndsWith(extension,StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) throw new ArgumentException("Expected an existing "+extension+" file.");
        return Path.GetFullPath(path);
    }
    private static void CheckBsp(Stream stream)
    {
        if(stream.Length is <1036 or >MaxBspBytes) throw new InvalidDataException("BSP must be 1036 bytes..1 GiB.");
        Span<byte> header=stackalloc byte[1036];stream.Position=0;stream.ReadExactly(header);
        if(!header[..4].SequenceEqual("VBSP"u8) || BinaryPrimitives.ReadInt32LittleEndian(header[4..]) is <19 or >25) throw new InvalidDataException("Use a compiled Source 1 BSP version 19..25.");
        for(int i=0;i<64;i++)
        {
            int offset=BinaryPrimitives.ReadInt32LittleEndian(header[(8+16*i)..]),size=BinaryPrimitives.ReadInt32LittleEndian(header[(12+16*i)..]);
            if(size<0 || size>0 && (offset<1036 || offset>stream.Length-size)) throw new InvalidDataException("BSP lump exceeds the file.");
        }
    }
    private static void Vector(float[] values,float bound)
    {if(values.Length!=3 || values.Any(x=>!float.IsFinite(x)||Math.Abs(x)>bound))throw new ArgumentException("Supply three finite coordinates/angles within supported bounds.");}
    private static string Format(float n)=>n.ToString("G9",CultureInfo.InvariantCulture);
    private static bool RemoveMatching(string path,string hash)
    {
        RequireSafePath(path);
        if(!File.Exists(path)||HashFile(path)!=hash)return false;
        File.Delete(path);return true;
    }
}
