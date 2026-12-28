using System.Text;
using HammerMcp.Core.Playtest;

namespace HammerMcp.Tests;

public sealed class PlaytestArtifactTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("hammermcp-playtest-tests-").FullName;

    [Fact]
    public void ReadsAnExplicitConsoleTailWithoutChangingTheFile()
    {
        string file = Path.Combine(_root, "console.log");
        string text = string.Concat(Enumerable.Repeat("old filler line\n", 200)) + "Map : demo\nError: latest issue\n";
        File.WriteAllText(file, text, new UTF8Encoding(false));
        byte[] before = File.ReadAllBytes(file);
        var artifact = PlaytestArtifacts.Console(_root, "console.log", maximumBytes: 256);
        Assert.True(artifact.TailOnly);
        Assert.EndsWith("Map : demo\nError: latest issue\n", artifact.Text);
        Assert.InRange(Encoding.UTF8.GetByteCount(artifact.Text), 1, 256);
        Assert.Equal(before, File.ReadAllBytes(file));
    }

    [Fact]
    public void ScreenshotReadsOnlyAnExplicitSupportedImageUnderScreenshots()
    {
        Directory.CreateDirectory(Path.Combine(_root, "screenshots"));
        // A valid 1x1 PNG; parsing the artifact must not create or alter any image.
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAusB9Wl6zv8AAAAASUVORK5CYII=");
        File.WriteAllBytes(Path.Combine(_root, "screenshots", "review.png"), png);
        var screenshot = PlaytestArtifacts.Screenshot(_root, "review.png");
        Assert.Equal("image/png", screenshot.MimeType);
        Assert.Equal(png, screenshot.Bytes);
        File.WriteAllText(Path.Combine(_root, "screenshots", "fake.png"), "not an image");
        Assert.Throws<InvalidDataException>(() => PlaytestArtifacts.Screenshot(_root, "fake.png"));
    }

    [Theory]
    [InlineData("../console.log")]
    [InlineData("nested/console.log")]
    [InlineData("C:\\private.txt")]
    [InlineData("console.log:stream")]
    [InlineData("config.cfg")]
    public void ConsoleLeafValidationRejectsTraversalStreamsAndUnsupportedFiles(string name) =>
        Assert.Throws<ArgumentException>(() => PlaytestArtifacts.Console(_root, name));

    public void Dispose() => Directory.Delete(_root, true);
}
