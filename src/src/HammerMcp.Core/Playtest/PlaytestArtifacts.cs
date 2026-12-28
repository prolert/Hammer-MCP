using System.Buffers.Binary;
using System.Text;

namespace HammerMcp.Core.Playtest;

public sealed record PlaytestConsoleArtifact(string Name, string Text, long Bytes, DateTime WrittenUtc, bool TailOnly, bool ChangedDuringRead);
public sealed record PlaytestScreenshotArtifact(string Name, byte[] Bytes, string MimeType, DateTime WrittenUtc);

public static class PlaytestArtifacts
{
    public static PlaytestConsoleArtifact Console(string gameDirectory, string filename, int maximumBytes = 262144)
    {
        if (maximumBytes is < 256 or > 1_048_576) throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        string file = FilePath(gameDirectory, filename, false);
        var before = new FileInfo(file);
        DateTime written = before.LastWriteTimeUtc;
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long length = stream.Length;
        long offset = Math.Max(0, length - maximumBytes);
        stream.Position = offset;
        byte[] bytes = new byte[checked((int)(length - offset))];
        stream.ReadExactly(bytes);
        if (offset > 0)
        {
            int newline = Array.IndexOf(bytes, (byte)'\n');
            // The first tail line/UTF-8 sequence can be partial; never treat it as a complete diagnostic.
            bytes = newline < 0 ? [] : bytes[(newline + 1)..];
        }
        if (bytes.AsSpan().Contains((byte)0)) throw new InvalidDataException("A text console log is required.");
        string text;
        try { text = new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF'); }
        catch (DecoderFallbackException) { text = Encoding.Latin1.GetString(bytes); }
        before.Refresh();
        bool changed = !before.Exists || before.Length != length || before.LastWriteTimeUtc != written;
        return new(filename, text, length, written, offset > 0, changed);
    }

    public static PlaytestScreenshotArtifact Screenshot(string gameDirectory, string filename)
    {
        string file = FilePath(gameDirectory, filename, true);
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is < 16 or > 8 * 1024 * 1024) throw new InvalidDataException("Use an existing PNG/JPEG screenshot of 16 bytes..8 MiB.");
        byte[] bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        string? mime = null;
        int width = 0, height = 0;
        if (bytes.Length >= 24 && bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) && bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8))
        {
            mime = "image/png";
            width = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4)); height = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4));
        }
        else if (bytes[0] == 255 && bytes[1] == 216 && JpegSize(bytes) is { } size)
        { mime = "image/jpeg"; (width, height) = size; }
        string extension = Path.GetExtension(filename);
        if (mime is null || width is < 1 or > 16384 || height is < 1 or > 16384 || (long)width * height > 64_000_000 ||
            mime == "image/png" && !extension.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
            mime == "image/jpeg" && extension.Equals(".png", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The screenshot header/dimensions must match PNG/JPEG and stay within 64 million pixels.");
        return new(filename, bytes, mime, File.GetLastWriteTimeUtc(file));
    }

    private static (int Width, int Height)? JpegSize(ReadOnlySpan<byte> bytes)
    {
        int at = 2;
        while (at + 4 <= bytes.Length)
        {
            if (bytes[at++] != 255) return null;
            while (at < bytes.Length && bytes[at] == 255) at++;
            if (at >= bytes.Length) return null;
            int marker = bytes[at++];
            if (marker is 0xD9 or 0xDA) return null;
            if (marker is 0xD8 or >= 0xD0 and <= 0xD7) continue;
            if (at + 2 > bytes.Length) return null;
            int length = BinaryPrimitives.ReadUInt16BigEndian(bytes[at..]);
            if (length < 2 || length > bytes.Length - at) return null;
            if (marker is >= 0xC0 and <= 0xCF && marker is not (0xC4 or 0xC8 or 0xCC))
            {
                if (length < 8) return null;
                return (BinaryPrimitives.ReadUInt16BigEndian(bytes[(at + 5)..]), BinaryPrimitives.ReadUInt16BigEndian(bytes[(at + 3)..]));
            }
            at += length;
        }
        return null;
    }

    private static string FilePath(string gameDirectory, string filename, bool screenshot)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory) || !Path.IsPathFullyQualified(gameDirectory) || new Uri(gameDirectory).IsUnc)
            throw new ArgumentException("A local absolute configured game directory is required.");
        if (string.IsNullOrWhiteSpace(filename) || filename.Length > 128 || Path.GetFileName(filename) != filename ||
            filename.IndexOfAny(['/', '\\', ':', '\0']) >= 0 || filename.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || filename.Any(char.IsControl))
            throw new ArgumentException("Supply one explicit leaf filename without paths, streams or controls.");
        string extension = Path.GetExtension(filename).ToLowerInvariant();
        if (screenshot ? extension is not (".png" or ".jpg" or ".jpeg") : extension is not (".log" or ".txt"))
            throw new ArgumentException(screenshot ? "Use a PNG/JPEG screenshot filename." : "Use an explicit .log/.txt console filename.");
        string stem = filename.Split('.')[0].ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" || stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && char.IsAsciiDigit(stem[3]))
            throw new ArgumentException("Device names are not console/screenshot files.");
        string root = Path.GetFullPath(gameDirectory);
        string path = screenshot ? Path.Combine(root, "screenshots", filename) : Path.Combine(root, filename);
        for (string? item = path; !string.IsNullOrEmpty(item); item = Path.GetDirectoryName(item))
            if (Path.Exists(item) && File.GetAttributes(item).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Playtest evidence cannot traverse redirected files/directories.");
        return path;
    }
}
