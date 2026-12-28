using System.Text.RegularExpressions;
using HammerMcp.Core.Config;

namespace HammerMcp.Core.Compile;

public sealed record ToolsPlusCommand(string Stage, string Executable, IReadOnlyList<string> Arguments);

/// <summary>Fixed three-stage compiler family selected from the mapper's local game configuration.</summary>
public sealed record ToolsPlusPlan(string MapPath, string ConfigName, string GameDirectory, bool MomentumWrapper,
    bool Strata, string? ResourceDirectory, string? ConfiguredFgd, string? GameDataName,
    IReadOnlyList<string> Executables, bool NoVirtualMesh = false)
{
    public static ToolsPlusPlan Create(HammerGameConfig config, string mapPath, string? resourcesDirectory = null, bool strata = false, bool? noVirtualMesh = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (config.GoldSrc) throw new ArgumentException("Tools++ requires a Source 1 game configuration.");
        mapPath = ExistingFile(mapPath, ".vmf");
        string[] names = ["vbsp++", "vvis++", "vrad++"];
        string[] keys = ["BSP", "Vis", "Light"];
        var executables = keys.Select((key,i) =>
        {
            if (!config.Tools.TryGetValue(key,out var path))
                throw new ArgumentException($"Game config '{config.Name}' has no {key} Tools++ compiler.");
            return ExistingFile(path, ".exe");
        }).ToArray();
        bool wrapper = Path.GetFileName(executables[0]).Equals("Momentum-vbsp++.exe", StringComparison.OrdinalIgnoreCase);
        for (int i=0;i<3;i++)
        {
            if (!Path.GetFileName(executables[i]).Equals((wrapper?"Momentum-":"")+names[i]+".exe",StringComparison.OrdinalIgnoreCase) ||
                !Path.GetDirectoryName(executables[0])!.Equals(Path.GetDirectoryName(executables[i]),StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Select one complete vbsp++ / vvis++ / vrad++ family in the game config, all in one directory.");
        }
        string? game = config.GameDir;
        if (wrapper)
        {
            string paths = Path.Combine(Path.GetDirectoryName(executables[0])!,"paths.txt");
            if (!File.Exists(paths) || new FileInfo(paths).Length>32768)
                throw new ArgumentException("Momentum Tools++ wrapper needs its local bounded paths.txt.");
            game = File.ReadLines(paths).FirstOrDefault();
            strata=true;
        }
        if (string.IsNullOrWhiteSpace(game) || !Path.IsPathFullyQualified(game))
            throw new ArgumentException("Select a full Source 1 GameDir containing gameinfo.txt.");
        game=Path.GetFullPath(game);
        string info=ExistingFile(Path.Combine(game,"gameinfo.txt"),".txt");
        if (new FileInfo(info).Length>1024*1024) throw new ArgumentException("gameinfo.txt exceeds its inspection budget.");
        if (resourcesDirectory is not null)
        {
            if (!Path.IsPathFullyQualified(resourcesDirectory) || !Directory.Exists(resourcesDirectory) || resourcesDirectory.IndexOfAny([',','\r','\n'])>=0)
                throw new ArgumentException("Use an existing full resource directory without commas or line breaks.");
            resourcesDirectory=Path.GetFullPath(resourcesDirectory);
        }
        string? gameDataName=null, configuredFgd=null;
        var match=Regex.Match(File.ReadAllText(info),"(?im)^\\s*\"?GameData\"?\\s+\"([^\"]+)\"");
        if (match.Success)
        {
            string value=match.Groups[1].Value;
            if (!string.IsNullOrEmpty(value) && Path.GetFileName(value)==value && value.EndsWith(".fgd",StringComparison.OrdinalIgnoreCase))
            {
                gameDataName=value;
                // An explicit complete resource FGD takes precedence over the editor's one primary FGD.
                if (resourcesDirectory is null || !File.Exists(Path.Combine(resourcesDirectory,value)))
                {
                    var fgds=config.FgdFiles.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    if (fgds.Length==1) configuredFgd=ExistingFile(fgds[0],".fgd");
                }
            }
        }
        return new(mapPath,config.Name,game,wrapper,strata,resourcesDirectory,configuredFgd,gameDataName,executables,noVirtualMesh ?? wrapper);
    }

    private static string ExistingFile(string path,string extension)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !File.Exists(path) ||
            !path.EndsWith(extension,StringComparison.OrdinalIgnoreCase) || path.IndexOfAny(['\r','\n'])>=0)
            throw new ArgumentException($"Require an existing full {extension} path.");
        return Path.GetFullPath(path);
    }

    public IReadOnlyList<ToolsPlusCommand> CommandsFor(string copiedMap,string? stagedResourceDirectory=null)
    {
        if (!Path.IsPathFullyQualified(copiedMap) || !copiedMap.EndsWith(".vmf",StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Use a full copied .vmf path.");
        var result=new List<ToolsPlusCommand>();
        string? resource = stagedResourceDirectory is null ? ResourceDirectory :
            stagedResourceDirectory + (ResourceDirectory is null ? "" : ","+ResourceDirectory);
        for (int i=0;i<3;i++)
        {
            var args=new List<string>();
            if (!MomentumWrapper) {
                args.AddRange(["-game",GameDirectory]);
                if(Strata && i!=1)args.Add("-strata");
            }
            // Momentum can exit on load with compressed Tools++ displacement collision.
            if (i==0 && NoVirtualMesh) args.Add("-novirtualmesh");
            if (i!=1 && resource is not null) args.AddRange(["-insert_search_path",resource]);
            if(i==2)args.Add("-hdr");
            args.Add(Path.ChangeExtension(copiedMap,null));
            result.Add(new(new[]{"vbsp++","vvis++","vrad++"}[i],Executables[i],args));
        }
        return result;
    }
}
