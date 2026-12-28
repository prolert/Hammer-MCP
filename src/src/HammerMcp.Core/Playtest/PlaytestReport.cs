using System.Globalization;
using System.Text.RegularExpressions;

namespace HammerMcp.Core.Playtest;

public sealed record PlaytestFinding(int Line, string Kind, string Severity, string Message);
public sealed record PlaytestPosition(int Line, float[] Position, float[]? Angles, bool Exact);
public sealed record PlaytestReport(string ExpectedMap, string? ObservedMap, bool? MapNameMatches,
    int? MapLine, bool EarlierRunsExcluded, int TotalFindings, int TotalPositions, int IgnoredPositionLines,
    IReadOnlyList<PlaytestFinding> Findings, IReadOnlyList<PlaytestPosition> Positions)
{
    public bool RuntimeVerified => false;
    public string[] Limitations { get; init; } = ["Imported text and screenshots are evidence, not proof that this BSP/version was played or that movement/collision passed.",
        "Console setpos coordinates are reported verbatim; player origin, camera eye height, FOV and screenshot timing are not inferred.",
        "Line numbers refer to the imported text or retained log tail, not necessarily the complete original file.",
        "Recognized diagnostic patterns are incomplete; no findings does not mean a successful playtest."];
}

public static class PlaytestReports
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private const string Number = @"[+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?";
    private static readonly Regex MapMarker = new("^\\s*(?:map\\s*:\\s*|Loading map\\s+\"?|Host_NewGame on map\\s+\"?)(?<map>[A-Za-z0-9_./-]+)", Options);
    private static readonly Regex PositionPrefix = new(@"^\s*(?:\]\s*)?setpos(?:_exact)?\s", Options);
    private static readonly Regex Position = new(@"^\s*(?:\]\s*)?setpos(?<exact>_exact)?\s+(?<x>" + Number + @")\s+(?<y>" + Number + @")\s+(?<z>" + Number + @")(?:\s*;\s*setang(?:_exact)?\s+(?<pitch>" + Number + @")\s+(?<yaw>" + Number + @")\s+(?<roll>" + Number + @"))?\s*;?\s*$", Options);
    private static readonly Regex Failure = new(@"\b(?:error|failed|missing|not found|unable|could not|couldn't|unhandled|unknown|no vphysics)\b", Options);
    private static readonly Regex Engine = new(@"^\s*(?:Host_Error\b|Engine Error\b|Error[!:])", Options);
    private static readonly Regex DiagnosticPrefix = new(@"^\s*(?:Error\b|Warning\b|Failed\b|Unable\b|Could not\b|Couldn't\b|Material\b|Texture\b|Model\b|Sound\b|MDLCache\b|SOLID_VPHYSICS\b|unhandled input\b|unknown input\b|Host_Error\b|Engine Error\b)", Options);

    public static PlaytestReport Parse(string text, string expectedMap, int limit = 50, int maxPositions = 32)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > 1_048_576 || text.Contains('\0')) throw new ArgumentException("Console text must be at most 1048576 characters without NUL.", nameof(text));
        if (limit is < 1 or > 200) throw new ArgumentOutOfRangeException(nameof(limit), "Use 1..200 diagnostic findings.");
        if (maxPositions is < 1 or > 256) throw new ArgumentOutOfRangeException(nameof(maxPositions), "Use 1..256 positions.");
        expectedMap = MapName(expectedMap);
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        string? observed = null;
        int start = 0;
        int? mapLine = null;
        for (int i = 0; i < lines.Length; i++)
        {
            var match = MapMarker.Match(lines[i]);
            if (!match.Success) continue;
            if (match.Length < lines[i].Length && !char.IsWhiteSpace(lines[i][match.Length]) && lines[i][match.Length] != '"') continue;
            try { observed = MapName(match.Groups["map"].Value.TrimEnd('.')); }
            catch (ArgumentException) { continue; }
            start = i + 1; mapLine = i + 1;
        }
        var findings = new List<PlaytestFinding>();
        var positions = new List<PlaytestPosition>();
        int totalFindings = 0, totalPositions = 0, ignoredPositions = 0;
        for (int i = start; i < lines.Length; i++)
        {
            string line = lines[i];
            if (PositionPrefix.IsMatch(line))
            {
                var match = Position.Match(line);
                float[]? xyz = match.Success ? Vector(match, "x", "y", "z") : null;
                float[]? angles = match.Success && match.Groups["pitch"].Success ? Vector(match, "pitch", "yaw", "roll") : null;
                bool invalidAngles = match.Success && match.Groups["pitch"].Success && angles is null;
                if (xyz is null || xyz.Any(v => Math.Abs(v) > 131072) || invalidAngles) { ignoredPositions++; continue; }
                totalPositions++;
                if (positions.Count < maxPositions) positions.Add(new(i + 1, xyz, angles, match.Groups["exact"].Success));
                continue;
            }
            string? kind = Diagnostic(line);
            if (kind is null) continue;
            totalFindings++;
            if (findings.Count == limit) continue;
            string message = new(line.Where(c => !char.IsControl(c) || c == '\t').Take(400).ToArray());
            string severity = Engine.IsMatch(line) || line.Contains("failed", StringComparison.OrdinalIgnoreCase) ? "error" : "warning";
            findings.Add(new(i + 1, kind, severity, message));
        }
        return new(expectedMap, observed, observed is null ? null : expectedMap.Equals(observed, StringComparison.OrdinalIgnoreCase),
            mapLine, mapLine is > 1, totalFindings, totalPositions, ignoredPositions, findings, positions);
    }

    private static float[]? Vector(Match match, params string[] groups)
    {
        var result = new float[3];
        for (int i = 0; i < 3; i++)
            if (!float.TryParse(match.Groups[groups[i]].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out result[i]) || !float.IsFinite(result[i])) return null;
        return result;
    }

    private static string? Diagnostic(string line)
    {
        // These are log patterns, not a command evaluator or an attribution of arbitrary chat text.
        if (line.TrimStart().StartsWith(']') || line.Contains(": say ", StringComparison.OrdinalIgnoreCase) || line.Contains(": chat ", StringComparison.OrdinalIgnoreCase)) return null;
        if (!DiagnosticPrefix.IsMatch(line)) return null;
        bool failure = Failure.IsMatch(line);
        if (failure && (line.Contains("vphysics", StringComparison.OrdinalIgnoreCase) || line.Contains("physics", StringComparison.OrdinalIgnoreCase))) return "physics";
        if (failure && line.Contains("sound", StringComparison.OrdinalIgnoreCase)) return "sound";
        if (failure && (line.Contains(".mdl", StringComparison.OrdinalIgnoreCase) || line.Contains("model", StringComparison.OrdinalIgnoreCase))) return "model";
        if (failure && (line.Contains("material", StringComparison.OrdinalIgnoreCase) || line.Contains("texture", StringComparison.OrdinalIgnoreCase))) return "material";
        if (line.Contains("unhandled input", StringComparison.OrdinalIgnoreCase) || line.Contains("unknown input", StringComparison.OrdinalIgnoreCase)) return "entity-io";
        if (Engine.IsMatch(line)) return "engine";
        return line.TrimStart().StartsWith("Warning:", StringComparison.OrdinalIgnoreCase) ? "warning" : null;
    }

    private static string MapName(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 260) throw new ArgumentException("Expected a relative Source map name.");
        value = value.Replace('\\', '/');
        if (value.StartsWith("maps/", StringComparison.OrdinalIgnoreCase)) value = value[5..];
        if (value.EndsWith(".bsp", StringComparison.OrdinalIgnoreCase)) value = value[..^4];
        if (value.Split('/').Any(s => s is "" or "." or "..") || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '_' and not '-' and not '.' and not '/'))
            throw new ArgumentException("Expected a relative Source map name without traversal or console delimiters.");
        return value;
    }
}
