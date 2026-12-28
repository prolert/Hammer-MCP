using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using HammerMcp.Core.Maps;

namespace HammerMcp.Server.Tools;

/// <summary>One snapshot, no overwrite. All workshop generators share this saved-document boundary.</summary>
[SupportedOSPlatform("windows")]
internal static class WorkshopFile
{
    internal static object Run(HammerTarget target, bool preview, string? outputPath,
        Func<string, (string Text, object Report)> transform, string? expectedHash = null)
    {
        try
        {
            string? Source() => target.SavedVmf ?? target.Current()?.OpenMapPath;
            string source = Source() ?? throw new InvalidOperationException("Open a saved Source 1 VMF or bind --vmf.");
            if (!Path.IsPathFullyQualified(source) || !source.EndsWith(".vmf", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Expected a saved Source 1 .vmf.");
            void Check()
            {
                if (target.Control.Paused || !string.Equals(source, Source(), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The selected document changed or the agent paused.");
                if (!preview && target.Changes.AskUser)
                    throw new InvalidOperationException("Copy generation is preview-only while change approval is enabled.");
            }
            Check();
            var stamp = new FileInfo(source);
            var (size, written) = (stamp.Length, stamp.LastWriteTimeUtc);
            var (original, encoding) = TerrainTools.ReadSaved(source);
            if (original.Contains('\0')) throw new InvalidDataException("A text VMF is required.");
            string hash = Convert.ToHexStringLower(SHA256.HashData(encoding.GetBytes(original)));
            if (expectedHash != null && !string.Equals(hash, expectedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Stale sourceHash. Preview the current map.");
            var (text, report) = transform(original);
            bool changed = text != original;
            string? path = null;
            if (changed)
            {
                if (text.Contains('\0') || string.IsNullOrWhiteSpace(text)) throw new InvalidDataException("Invalid generated document.");
                PlacementGeometry.Validate(text);
                if (encoding.GetString(encoding.GetBytes(text)) != text)
                    throw new InvalidDataException("The new VMF cannot be expressed in the original encoding.");
            }
            Check();
            stamp.Refresh();
            if (!stamp.Exists || stamp.Length != size || stamp.LastWriteTimeUtc != written)
                throw new InvalidOperationException("The saved source changed during the operation.");
            if (!preview && changed)
            {
                string folder = Path.Combine(Path.GetDirectoryName(source)!, "generated");
                string output = outputPath ?? $"workshop_{Guid.NewGuid():N}.vmf";
                if (string.IsNullOrWhiteSpace(output) || !output.EndsWith(".vmf", StringComparison.OrdinalIgnoreCase) ||
                    (!Path.IsPathFullyQualified(output) && Path.GetFileName(output) != output) ||
                    Path.GetFileName(output).IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    throw new ArgumentException("Supply an unused .vmf filename or absolute .vmf path.");
                if (!Path.IsPathFullyQualified(output))
                {
                    if (Directory.CreateDirectory(folder).Attributes.HasFlag(FileAttributes.ReparsePoint))
                        throw new IOException("The generated directory must not redirect elsewhere.");
                    output = Path.Combine(folder, output);
                }
                output = Path.GetFullPath(output);
                if (new Uri(output).IsUnc || output.StartsWith(@"\\", StringComparison.Ordinal) ||
                    string.Equals(output, source, StringComparison.OrdinalIgnoreCase) || File.Exists(output))
                    throw new IOException("Use a new local .vmf file. Existing paths are protected.");
                // Pin the original during final verification and the atomic publication of a new copy.
                using var locked = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
                var latest = TerrainTools.ReadSaved(source);
                if (latest.Text != original || !latest.Encoding.Preamble.SequenceEqual(encoding.Preamble))
                    throw new InvalidOperationException("Source changed before commit. Preview again.");
                var temp = Path.Combine(Path.GetDirectoryName(output)!, $".hmcp-{Guid.NewGuid():N}.tmp");
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    try
                    {
                        using var writer = new StreamWriter(stream, encoding, leaveOpen: true);
                        writer.Write(text);
                    }
                    catch { stream.Dispose(); File.Delete(temp); throw; }
                }
                try
                {
                    using var check = new StreamReader(temp, encoding, detectEncodingFromByteOrderMarks: true);
                    if (check.ReadToEnd() != text) throw new IOException("Generated VMF did not round-trip.");
                    check.Dispose();
                    Check();
                    File.Move(temp, output, overwrite: false);
                    path = output;
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
            }
            return new
            {
                ok = true,
                preview,
                changed,
                source = "saved VMF",
                sourcePath = source,
                sourceHash = hash,
                path,
                copy = path,
                report,
                savedOnly = true
            };
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or
            InvalidDataException or ArgumentException or FormatException or OverflowException or NotSupportedException)
        { return new { ok = false, error = ex.Message }; }
    }
}
