using HammerMcp.Core.Images;

namespace HammerMcp.Tests;

public sealed class ViewportLivePolicyTests
{
    [Fact]
    public void ExplicitEditorRenderCanRunWhileMinimizedWithoutTriggeringAutomaticCapture()
    {
        var policy = new ViewportLivePolicy();
        policy.CaptureFailed("x", "blank");
        Assert.True(policy.Choose("x", "editor", true).AttemptCapture);
        Assert.False(policy.Choose("x", "auto", true).AttemptCapture);
        Assert.False(policy.Choose("x", "auto", false).AttemptCapture);
    }

    [Fact]
    public void AutomaticModeStopsRepeatedCaptureAfterAnUnavailableSurface()
    {
        var policy = new ViewportLivePolicy();
        Assert.True(policy.Choose("editor1", "auto", minimized: false).AttemptCapture);
        policy.CaptureFailed("editor1", "blank camera surface");
        var skipped = policy.Choose("editor1", "auto", minimized: false);
        Assert.False(skipped.AttemptCapture);
        Assert.Contains("blank camera surface", skipped.Reason);
        Assert.True(policy.Choose("editor1", "capture", minimized: false).AttemptCapture);
        policy.CaptureSucceeded("editor1");
        Assert.True(policy.Choose("editor1", "auto", minimized: false).AttemptCapture);
    }

    [Fact]
    public void SceneModeAndMinimizedEditorNeverAttemptWindowCapture()
    {
        var policy = new ViewportLivePolicy();
        Assert.False(policy.Choose("editor1", "scene", minimized: false).AttemptCapture);
        Assert.False(policy.Choose("editor1", "auto", minimized: true).AttemptCapture);
        Assert.False(policy.Choose("editor1", "capture", minimized: true).AttemptCapture);
        // Minimization alone must not disable later capture after the user restores the window.
        Assert.True(policy.Choose("editor1", "auto", minimized: false).AttemptCapture);
    }

    [Fact]
    public void FailureLatchDoesNotApplyToANewEditorBinding()
    {
        var policy = new ViewportLivePolicy();
        policy.CaptureFailed("editor1", "timed out");
        Assert.False(policy.Choose("editor1", "auto", minimized: false).AttemptCapture);
        Assert.True(policy.Choose("editor2", "auto", minimized: false).AttemptCapture);
        Assert.Throws<ArgumentException>(() => policy.Choose("editor2", "desktop", minimized: false));
    }

    [Fact]
    public void GpuIsExplicitAndIndependentOfFailedPrintWindowCapture()
    {
        var policy = new ViewportLivePolicy();
        policy.CaptureFailed("editor1", "PrintWindow blank");
        Assert.True(policy.Choose("editor1", "gpu", minimized: false).AttemptCapture);
        Assert.False(policy.Choose("editor1", "auto", minimized: false).AttemptCapture);
        Assert.False(policy.Choose("editor1", "gpu", minimized: true).AttemptCapture);
    }
}
