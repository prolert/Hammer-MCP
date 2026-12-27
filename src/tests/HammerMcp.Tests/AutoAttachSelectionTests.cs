using HammerMcp.Core.Connection;
using HammerMcp.Core.Registry;

namespace HammerMcp.Tests;

public class AutoAttachSelectionTests
{
    private static AutoAttachCandidate Editor(int pid, string exe = "C:/sdk/hammerplusplus.exe", long started = 1, bool eligible = true) =>
        new(pid, exe, started, eligible);

    [Fact]
    public void CanStartBeforeHammerAndAttachLater()
    {
        var selection = new AutoAttachSelection();
        Assert.Null(selection.Select([]));
        Assert.Equal(10, selection.Select([Editor(10)])?.ProcessId);
    }

    [Fact]
    public void DoesNotGuessWhenSeveralEditorsMatch()
    {
        var selection = new AutoAttachSelection();
        Assert.Null(selection.Select([Editor(10), Editor(11)]));
        Assert.Equal(11, selection.Select([Editor(11)])?.ProcessId);
    }

    [Fact]
    public void KeepsLivingProcessEvenWhenItsShellTemporarilyDisappears()
    {
        var selection = new AutoAttachSelection();
        selection.Select([Editor(10)]);
        Assert.Equal(10, selection.Select([Editor(10, eligible: false), Editor(11)])?.ProcessId);
    }

    [Fact]
    public void ReconnectsOnlyToSameInstallationAfterRestart()
    {
        var selection = new AutoAttachSelection();
        selection.Select([Editor(10)]);
        Assert.Null(selection.Select([Editor(20, "C:/different/hammerplusplus.exe")]));
        Assert.Equal(21, selection.Select([Editor(20, "C:/different/hammerplusplus.exe"), Editor(21, started: 2)])?.ProcessId);
    }

    [Fact]
    public void ReusedPidIsANewProcessAndDoesNotBypassAmbiguity()
    {
        var selection = new AutoAttachSelection();
        selection.Select([Editor(10)]);
        Assert.Null(selection.Select([Editor(10, started: 2), Editor(11, started: 2)]));
    }

    [Fact]
    public void KnownAdapterStillRequiresExplicitOptInAndHammerPlusPlus()
    {
        var build = new HammerBuild
        {
            Id = "hpp",
            Family = "hammerplusplus",
            Branch = "test",
            Arch = "x64",
            Match = new BuildMatch { Dll = "hammerplusplus_dll.dll", Sha256 = "00" },
            InjectAdapter = "generic-x64",
        };
        Assert.True(CliAdapterPolicy.Allows(true, "C:/sdk/hammerplusplus.exe", build));
        Assert.False(CliAdapterPolicy.Allows(false, "C:/sdk/hammerplusplus.exe", build));
        Assert.False(CliAdapterPolicy.Allows(true, "C:/sdk/hammerplusplus.exe", null));
        Assert.False(CliAdapterPolicy.Allows(true, "C:/sdk/hammer.exe", build with { Family = "valve" }));
        Assert.False(CliAdapterPolicy.Allows(true, "C:/sdk/cs2.exe", build));
        Assert.False(CliAdapterPolicy.Allows(true, "C:/sdk/hammerplusplus.exe", build with { InjectAdapter = null }));
    }

    [Fact]
    public async Task OperationCannotFollowReplacementAcrossAwait()
    {
        var epoch = new ConnectionEpoch();
        using (epoch.Begin())
        {
            Assert.True(epoch.IsCurrent);
            Assert.Equal(1, epoch.ActiveOperations);
            await Task.Yield();
            epoch.Advance();
            Assert.False(epoch.IsCurrent);
            using (epoch.Begin())
                Assert.False(epoch.IsCurrent);
        }
        Assert.True(epoch.IsCurrent);
        Assert.Equal(0, epoch.ActiveOperations);
    }
}
