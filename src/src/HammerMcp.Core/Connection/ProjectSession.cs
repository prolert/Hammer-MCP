using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HammerMcp.Core.Connection;

public sealed record EditorInstance(AutoAttachCandidate Process, string? ActiveMap);

/// <summary>Remember a document, never a reusable PID or a command to execute.</summary>
public sealed record ProjectBinding(string Installation, string Map)
{
    public StartupPreference? Startup { get; init; }

    public static ProjectBinding Create(string installation, string map)
    {
        if (string.IsNullOrWhiteSpace(map) || !Path.IsPathFullyQualified(map) ||
            !map.EndsWith(".vmf", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(installation) ||
            !Path.IsPathFullyQualified(installation) || !installation.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Expected full paths to a Hammer installation and a Source 1 VMF.");
        return new(Path.GetFullPath(installation), Path.GetFullPath(map));
    }

    public bool Matches(string? path) => string.Equals(path, Map, StringComparison.OrdinalIgnoreCase);

    public bool CanLocate(EditorInstance instance) => instance.Process.Eligible &&
        string.Equals(instance.Process.ExePath, Installation, StringComparison.OrdinalIgnoreCase);

    public AutoAttachCandidate? Match(IReadOnlyList<EditorInstance> running, AutoAttachCandidate? previous, bool exact = false)
    {
        bool Accept(EditorInstance r) => CanLocate(r) && Matches(r.ActiveMap);
        // Keep the affinity to a living instance, even when the mapper changes tabs.
        // Never fail over to a second copy while that editor is alive.
        if (previous != null && running.FirstOrDefault(e => previous.SameProcess(e.Process)) is { } current)
            return Accept(current) ? current.Process : null;
        if (exact) return null;
        var found = running.Where(Accept).Take(2).ToArray();
        return found.Length == 1 ? found[0].Process : null;
    }
}

public sealed class ProjectPreference
{
    public string FilePath { get; }

    public ProjectPreference(string instance, string? root = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instance);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(instance.ToUpperInvariant())));
        FilePath = Path.Combine(root ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Hammer-MCP", "EditorSessions", "v1"), key + ".json");
    }

    public ProjectBinding? Load()
    {
        try
        {
            using var input = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (input.Length is <= 0 or > 32768) throw new InvalidDataException("Invalid remembered project size.");
            var saved = JsonSerializer.Deserialize<ProjectBinding>(input) ?? throw new InvalidDataException("Empty project.");
            return ProjectRestore.Validate(saved);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (Exception e) when (e is JsonException or ArgumentException or NotSupportedException)
        { throw new InvalidDataException("Invalid remembered project. Select a project explicitly or forget it.", e); }
    }

    public void Save(ProjectBinding binding)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(ProjectRestore.Validate(binding));
        if (bytes.Length > 32768) throw new ArgumentException("Project paths exceed the preference budget.");
        string directory = Path.GetDirectoryName(FilePath)!;
        Directory.CreateDirectory(directory);
        string temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) file.Write(bytes);
        try { File.Move(temporary, FilePath, true); }
        finally { File.Delete(temporary); }
    }

    public void Forget()
    {
        if (File.Exists(FilePath)) File.Delete(FilePath);
    }
}
