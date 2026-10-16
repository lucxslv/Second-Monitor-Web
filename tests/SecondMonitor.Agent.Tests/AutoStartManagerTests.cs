using SecondMonitor.Agent.Configuration;
using Xunit;

namespace SecondMonitor.Agent.Tests;

public sealed class AutoStartManagerTests
{
    [Fact]
    public void BuildCommandLine_WhenPathHasSpaces_QuotesExecutablePath()
    {
        string exe = @"C:\Program Files\Second Monitor\SecondMonitor.Agent.exe";
        string args = "--minimized";

        string cmd = WindowsRegistryAutoStartManager.BuildCommandLine(exe, args);

        Assert.Equal("\"C:\\Program Files\\Second Monitor\\SecondMonitor.Agent.exe\" --minimized", cmd);
    }

    [Fact]
    public void BuildCommandLine_WhenPathHasNoSpacesAndNoArgs_ReturnsTrimmedPath()
    {
        string exe = @"C:\SecondMonitor\SecondMonitor.Agent.exe";

        string cmd = WindowsRegistryAutoStartManager.BuildCommandLine(exe, null);

        Assert.Equal(@"C:\SecondMonitor\SecondMonitor.Agent.exe", cmd);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void EnableAutoStart_WithInvalidPath_ThrowsArgumentException(string? invalidPath)
    {
        var manager = new WindowsRegistryAutoStartManager();

        Assert.Throws<ArgumentException>((Action)(() => manager.EnableAutoStart(invalidPath!, "--minimized")));
    }

    [Fact]
    public void WindowVisibilityController_HideConsoleWindow_DoesNotThrow()
    {
        // Must be safe to call in any environment (including non-interactive test runner or redirected console)
        var exception = Record.Exception(() => WindowVisibilityController.HideConsoleWindow());
        Assert.Null(exception);
    }
}
