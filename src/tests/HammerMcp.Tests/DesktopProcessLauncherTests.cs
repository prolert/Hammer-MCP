using System.Runtime.Versioning;
using HammerMcp.Shell;

namespace HammerMcp.Tests;

[SupportedOSPlatform("windows")]
public sealed class DesktopProcessLauncherTests
{
    [Theory]
    [InlineData("", "\"\"")]
    [InlineData("plain", "plain")]
    [InlineData("two words", "\"two words\"")]
    [InlineData("C:\\two words\\", "\"C:\\two words\\\\\"")]
    [InlineData("a\"b", "\"a\\\"b\"")]
    [InlineData("a\\\"b", "\"a\\\\\\\"b\"")]
    public void QuotesOneWindowsArgumentWithoutChangingItsValue(string input,string expected) => Assert.Equal(expected,DesktopProcessLauncher.Quote(input));

    [Fact]
    public void RejectsNulBeforeNativeStartup() => Assert.Throws<ArgumentException>(()=>DesktopProcessLauncher.Quote("map\0hidden"));
}
