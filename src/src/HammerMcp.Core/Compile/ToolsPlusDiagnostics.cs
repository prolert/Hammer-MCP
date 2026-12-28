using System.Text.RegularExpressions;

namespace HammerMcp.Core.Compile;

public sealed record ToolsPlusFinding(string Stage,string Severity,string Code,string Message,int Line=0);

public static class ToolsPlusDiagnostics
{
    public static IReadOnlyList<ToolsPlusFinding> Parse(string stage,int? exitCode,string output)
    {
        var result=new List<ToolsPlusFinding>();
        string[] lines=output.Replace("\r","").Split('\n');
        foreach (var issue in CompileLog.Parse(lines).Issues)
            result.Add(new(stage,issue.Kind is CompileIssueKind.Warning or CompileIssueKind.MissingMaterial ? "warning":"error",
                issue.Kind.ToString(),issue.Message,issue.FirstLine));
        for(int i=0;i<lines.Length;i++)
        {
            string line=lines[i].Trim();
            if(line.Length==0)continue;
            string? code=null;
            string severity="error";
            if (line.Contains("Failed to load GameData",StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Instances will not collapse correctly",StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("GD - ",StringComparison.OrdinalIgnoreCase)) code="gamedata";
            else if (Regex.IsMatch(line,"(?i)^(?:fatal[ :]|error[!: ]|aborting|unable to find gameinfo|could not read|could not open|failed to |\\[Momentum\\] (?:Missing|No valid|VIS and PRT|BSP changed|Unknown|Invalid|Expected))")) code="compiler";
            else if (line.Contains("Could not find lights.rad",StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Couldn't open texlight file",StringComparison.OrdinalIgnoreCase)) { code="texlights";severity="warning"; }
            if (code is not null)
            {
                result.RemoveAll(x=>x.Line==i+1);
                result.Add(new(stage,severity,code,line.Length>1000?line[..1000]:line,i+1));
            }
        }
        if(exitCode!=0)result.Add(new(stage,"error","exit",exitCode is null?"Compiler did not finish normally.":$"Compiler exited with {exitCode}."));
        return result.OrderBy(x=>x.Severity=="error"?0:1).ThenBy(x=>x.Line).Take(200).ToArray();
    }

    public static bool Succeeded(int? exitCode,IReadOnlyList<ToolsPlusFinding> issues) =>
        exitCode==0 && !issues.Any(x=>x.Severity=="error");
}
