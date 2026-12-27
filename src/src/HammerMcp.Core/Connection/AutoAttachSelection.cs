using HammerMcp.Core.Registry;

namespace HammerMcp.Core.Connection;

/// <summary>A process incarnation, rather than just a reusable operating-system PID.</summary>
public sealed record AutoAttachCandidate(int ProcessId, string ExePath, long StartedUtcTicks, bool Eligible)
{
    public bool SameProcess(AutoAttachCandidate other) =>
        ProcessId == other.ProcessId && StartedUtcTicks == other.StartedUtcTicks
        && string.Equals(ExePath, other.ExePath, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Conservative --auto selection: stay with a living process, and after exit only follow its installation.</summary>
public sealed class AutoAttachSelection
{
    private AutoAttachCandidate? _current;
    private string? _installation;

    public AutoAttachCandidate? Select(IReadOnlyList<AutoAttachCandidate> observed)
    {
        if (_current is { } current && observed.FirstOrDefault(current.SameProcess) is { } alive)
            return _current = alive;
        _current = null;
        var matches = observed.Where(p => p.Eligible && (_installation is null
            || string.Equals(p.ExePath, _installation, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (matches.Length != 1)
            return null;
        _installation ??= matches[0].ExePath;
        return _current = matches[0];
    }
}

/// <summary>The CLI's explicit adapter opt-in is narrower than the shared adapter injection policy.</summary>
public static class CliAdapterPolicy
{
    public static bool Allows(bool optedIn, string exePath, HammerBuild? build) =>
        optedIn && build?.Family.Equals("hammerplusplus", StringComparison.OrdinalIgnoreCase) == true
        && InjectPolicy.Check(exePath, build).Allowed;
}
