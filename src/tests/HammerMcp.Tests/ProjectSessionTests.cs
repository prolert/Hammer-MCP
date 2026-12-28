using HammerMcp.Core.Connection;

namespace HammerMcp.Tests;

public class ProjectSessionTests
{
    static readonly string Root = Path.GetFullPath(Path.GetTempPath());
    static readonly string Map = Path.Combine(Root, "work", "first.vmf");
    static readonly string Editor = Path.Combine(Root, "bin", "hammerplusplus.exe");
    static readonly ProjectBinding Binding = ProjectBinding.Create(Editor, Map);
    static EditorInstance Row(int pid, string? path = null, long ticks = 101, bool eligible = true, string? exe = null)
        => new(new(pid, exe ?? Editor, ticks, eligible), path ?? Map);

    [Fact]
    public void ExplicitSelectionCannotFollowAnotherProcessEvenForTheSameFile()
    {
        var selected = Row(1).Process;
        Assert.Null(Binding.Match([Row(1, ticks: 102)], selected, exact: true));
        Assert.Null(Binding.Match([Row(2)], selected, exact: true));
        Assert.Null(Binding.Match([Row(1)], null, exact: true));
        Assert.Equal(1, Binding.Match([Row(1), Row(2)], selected, exact: true)?.ProcessId);
        Assert.True(Binding.CanLocate(Row(1, Map + ".other")));
        Assert.False(Binding.CanLocate(Row(1, eligible: false)));
        Assert.False(Binding.CanLocate(Row(1, exe: Editor + ".other")));
    }

    [Fact]
    public void FollowsOnlyExactInstallationAndProject()
    {
        Assert.Equal(2, Binding.Match([Row(1, Map + ".bak"), Row(2)], null)?.ProcessId);
        Assert.Null(Binding.Match([Row(1, exe: Editor + ".other")], null));
        Assert.Null(Binding.Match([Row(1, Path.Combine(Root, "first.vmf"))], null));
        Assert.Null(Binding.Match([Row(1, eligible: false)], null));
        Assert.Null(Binding.Match([Row(1), Row(2)], null));
        Assert.Equal(2, Binding.Match([Row(2, Map.ToUpperInvariant())], null)?.ProcessId);
    }

    [Fact]
    public void PidReuseIsNotAnExplicitSelection()
    {
        var selected = Row(1).Process;
        Assert.Equal(1, Binding.Match([Row(1), Row(2)], selected)?.ProcessId);
        Assert.Null(Binding.Match([Row(1, ticks: 102), Row(2)], selected));
        Assert.Null(Binding.Match([Row(1, Map + ".bak"), Row(2)], selected));
        Assert.Equal(2, Binding.Match([Row(2)], selected)?.ProcessId);
    }

    [Fact]
    public void InstallScopedPreferenceRequiresAnAbsoluteVmfAndCanBeForgotten()
    {
        Assert.Throws<ArgumentException>(() => ProjectBinding.Create(Editor, "some.vmf"));
        Assert.Throws<ArgumentException>(() => ProjectBinding.Create(Editor, Map + ".exe"));
        var dir = Path.Combine(Root, Guid.NewGuid().ToString("N"));
        var prefs = new ProjectPreference("tools-A", dir);
        try
        {
            Assert.Null(prefs.Load());
            prefs.Save(Binding);
            Assert.Equal(Binding, new ProjectPreference("tools-A", dir).Load());
            Assert.Null(new ProjectPreference("tools-B", dir).Load());
            File.WriteAllText(prefs.FilePath, "bad");
            Assert.Throws<InvalidDataException>(() => prefs.Load());
            prefs.Forget();
            Assert.Null(prefs.Load());
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
}
