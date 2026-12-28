namespace HammerMcp.Core.Playtest;

public sealed record PlaytestBuildArtifact(string Role, string Path, bool Exists, long? Bytes, DateTime? WrittenUtc, string Freshness);
public sealed record PlaytestBuildEvidence(PlaytestBuildArtifact SavedMap, IReadOnlyList<PlaytestBuildArtifact> Bsps)
{
    public string BuildIdentity => "not-verified";
}
public static class PlaytestBuilds
{
    /// <summary>Filesystem metadata only. Newer timestamps do not prove which BSP the game loaded.</summary>
    public static PlaytestBuildEvidence Inspect(string vmfPath, string? gameDirectory = null, string? bspDirectory = null)
    {
        vmfPath = LocalPath(vmfPath);
        if (!Path.GetExtension(vmfPath).Equals(".vmf", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("A saved Source 1 .vmf is required.");
        var saved = Describe("saved-vmf", vmfPath, null);
        var candidates = new List<PlaytestBuildArtifact> { Describe("beside-vmf", Path.ChangeExtension(vmfPath, ".bsp"), saved.WrittenUtc) };
        string filename = Path.GetFileNameWithoutExtension(vmfPath) + ".bsp";
        if (!string.IsNullOrEmpty(gameDirectory)) candidates.Add(Describe("game-maps", Path.Combine(LocalPath(gameDirectory), "maps", filename), saved.WrittenUtc));
        if (!string.IsNullOrEmpty(bspDirectory)) candidates.Add(Describe("configured-bsp-directory", Path.Combine(LocalPath(bspDirectory), filename), saved.WrittenUtc));
        return new(saved, candidates);
    }

    private static string LocalPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || new Uri(path).IsUnc) throw new ArgumentException("Use an absolute local path for playtest artifact metadata.");
        return Path.GetFullPath(path);
    }

    private static PlaytestBuildArtifact Describe(string role, string path, DateTime? mapWritten)
    {
        var file = new FileInfo(path);
        if (!file.Exists) return new(role, path, false, null, null, "missing");
        string status = role == "saved-vmf" ? "reference-timestamp" : mapWritten is null ? "saved-vmf-timestamp-unavailable" :
            file.LastWriteTimeUtc < mapWritten ? "older-than-saved-vmf" : "not-older-than-saved-vmf";
        return new(role, path, true, file.Length, file.LastWriteTimeUtc, status);
    }
}
