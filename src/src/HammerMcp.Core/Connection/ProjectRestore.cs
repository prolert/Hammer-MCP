namespace HammerMcp.Core.Connection;

public sealed record StartupPreference(string Profile, string ExeSha256);

public static class ProjectRestore
{
    // A restore may reuse one active document or launch a closed editor.
    // Other open tabs and ambiguous instances require an explicit selection.
    public static int Decide(ProjectBinding binding, IReadOnlyList<EditorInstance> editors, bool processExists)
    {
        if (binding.Match(editors, null) is { } active) return active.ProcessId;
        if (processExists || editors.Any(e => string.Equals(e.Process.ExePath, binding.Installation, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Hammer++ is already running. Inspect editor_session and use locate or editor_document. No second editor launched.");
        return 0;
    }

    public static string Profile(string? name, IEnumerable<string> options)
    {
        var exact = options.Where(p => name == null || string.Equals(name, p, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (exact.Length != 1 || string.IsNullOrWhiteSpace(exact[0]) || exact[0].Length > 240 || exact[0].Any(char.IsControl))
            throw new ArgumentException("Supply a unique configName from the selected Hammer++ installation.");
        return exact[0];
    }

    internal static ProjectBinding Validate(ProjectBinding project)
    {
        var next = ProjectBinding.Create(project.Installation, project.Map);
        if (project.Startup is not { } startup) return next;
        if (startup.ExeSha256 is not { Length: 64 } || !startup.ExeSha256.All(char.IsAsciiHexDigit))
            throw new ArgumentException("Invalid launch identity.");
        _ = Profile(startup.Profile, [startup.Profile]);
        return next with { Startup = startup };
    }
}
