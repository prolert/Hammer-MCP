namespace HammerMcp.Core.Images;

/// <summary>Remembers one unavailable capture backend so automatic live views do not repeatedly block on it.</summary>
public sealed class ViewportLivePolicy
{
    public sealed record Choice(bool AttemptCapture, string? Reason);
    private string? _failedBinding, _failure;

    public Choice Choose(string binding, string source, bool minimized)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(binding);
        if (source is not ("auto" or "capture" or "scene" or "gpu" or "editor"))
            throw new ArgumentException("source must be auto, capture, scene, gpu or editor.", nameof(source));
        if (source == "scene")
            return new(false, "Software live scene explicitly requested; window capture was skipped.");
        if (minimized && source != "editor")
            return new(false, "The editor is minimized; window capture was skipped without restoring it.");
        if (source == "auto" && _failedBinding == binding)
            return new(false, "Automatic capture remains disabled after: " + _failure + " Use source=capture to retry explicitly.");
        return new(true, null);
    }

    public void CaptureFailed(string binding, string reason) => (_failedBinding, _failure) = (binding, reason);
    public void CaptureSucceeded(string binding)
    {
        if (_failedBinding == binding) (_failedBinding, _failure) = (null, null);
    }
}
