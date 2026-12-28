using HammerMcp.Core.Connection;
namespace HammerMcp.Tests;

public sealed class ProjectRestoreTests
{
    private static readonly string Root = Path.GetFullPath(Path.GetTempPath());
    private static readonly ProjectBinding Project = ProjectBinding.Create(Path.Combine(Root, "hammerplusplus.exe"),
        Path.Combine(Root, "map with spaces.vmf"));
    private static EditorInstance Row(int pid, string? path) => new(new(pid, Project.Installation, 1, true), path);

    [Fact]
    public void ReusesOnlyOneExactDocumentAndDoesNotLaunchOverOtherWindows()
    {
        Assert.Equal(1, ProjectRestore.Decide(Project, [Row(1, Project.Map)], false));
        Assert.Equal(0, ProjectRestore.Decide(Project, [], false));
        Assert.Throws<InvalidOperationException>(() => ProjectRestore.Decide(Project, [], true));
        Assert.Throws<InvalidOperationException>(() => ProjectRestore.Decide(Project, [Row(1, null)], false));
        Assert.Throws<InvalidOperationException>(() => ProjectRestore.Decide(Project, [Row(1, Project.Map), Row(2, Project.Map)], false));
    }

    [Fact]
    public void SelectsExactUniqueProfileOnly()
    {
        Assert.Equal("Tools++", ProjectRestore.Profile("tools++", ["Momentum", "Tools++"]));
        Assert.Equal("A", ProjectRestore.Profile(null, ["A"]));
        Assert.Throws<ArgumentException>(() => ProjectRestore.Profile(null, ["A", "B"]));
        Assert.Throws<ArgumentException>(() => ProjectRestore.Profile("A", ["A", "a"]));
        Assert.Throws<ArgumentException>(() => ProjectRestore.Profile("A", ["A+"]));
        Assert.Throws<ArgumentException>(() => ProjectRestore.Profile("A\n", ["A\n"]));
    }

    [Fact]
    public void StartupNeedsExplicitEnrollmentAndIdentity()
    {
        var root = Path.Combine(Root, Guid.NewGuid().ToString("N"));
        var pref = new ProjectPreference("testing", root);
        try
        {
            pref.Save(Project);
            Assert.Null(pref.Load()?.Startup);
            var upgraded = Project with { Startup = new("tools++", new string('A', 64)) };
            pref.Save(upgraded);
            Assert.Equal(upgraded, pref.Load());
            Assert.Throws<ArgumentException>(() => pref.Save(Project with { Startup = new("tools++", "bad") }));
            pref.Forget();
            Assert.Null(pref.Load());
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root); }
    }
}
