using ValveKeyValue;

namespace HammerMcp.Core.Assets;

/// <summary>Optional local GMod mount.cfg; never accepts paths from the map being checked.</summary>
internal static class GmodMounts
{
    internal sealed record Result(IReadOnlyList<string> Locations, IReadOnlyList<string> Problems);

    internal static Result Read(string gameDir)
    {
        var path = Path.Combine(gameDir, "cfg", "mount.cfg");
        var locations = new List<string>();
        var problems = new List<string>();
        if (!File.Exists(path))
            return new(locations, problems);
        try
        {
            if (new FileInfo(path).Length > 1024 * 1024)
                throw new InvalidDataException("mount.cfg exceeds 1 MiB");
            using var stream = File.OpenRead(path);
            var doc = KVSerializer.Create(KVSerializationFormat.KeyValues1Text).Deserialize(stream);
            foreach (var (name, value) in doc.Root.Children)
            {
                if (value.IsCollection)
                    continue;
                var raw = value.ToString()?.Trim() ?? "";
                // Configured content is local. Reject UNC/device/URL paths before touching the filesystem.
                if (raw.Length == 0 || raw.StartsWith("//", StringComparison.Ordinal) || raw.StartsWith(@"\\", StringComparison.Ordinal)
                    || raw.Contains("://", StringComparison.Ordinal) || raw.IndexOfAny(['*', '?', '\0']) >= 0)
                {
                    problems.Add($"mount.cfg '{name}': expected a local folder or VPK path");
                    continue;
                }
                var normalized = raw.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
                var location = Path.GetFullPath(Path.IsPathRooted(normalized) ? normalized : Path.Combine(gameDir, normalized));
                locations.Add(location);
                if (Directory.Exists(location))
                    locations.AddRange(Directory.EnumerateFiles(location, "*_dir.vpk", SearchOption.TopDirectoryOnly).Order(StringComparer.OrdinalIgnoreCase));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or KeyValueException or ArgumentException)
        {
            problems.Add($"{path}: {e.Message}");
        }
        return new(locations.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), problems);
    }
}
