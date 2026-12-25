using DualWeb.Agent.Configuration;
using Microsoft.Win32;
using Xunit;

namespace DualWeb.Agent.Tests;

public sealed class AutoStartManagerTests
{
    [Fact]
    public void BuildCommandLine_WhenPathHasSpaces_QuotesExecutablePath()
    {
        string exe = @"C:\Program Files\DualWeb\DualWeb.Agent.exe";
        string args = "--minimized";

        string cmd = WindowsRegistryAutoStartManager.BuildCommandLine(exe, args);

        Assert.Equal("\"C:\\Program Files\\DualWeb\\DualWeb.Agent.exe\" --minimized", cmd);
    }

    [Fact]
    public void BuildCommandLine_WhenPathHasNoSpacesAndNoArgs_ReturnsTrimmedPath()
    {
        string exe = @"C:\DualWeb\DualWeb.Agent.exe";

        string cmd = WindowsRegistryAutoStartManager.BuildCommandLine(exe, null);

        Assert.Equal(@"C:\DualWeb\DualWeb.Agent.exe", cmd);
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LegacyRegistration_IsReported_AndRemovedByEnableOrDisable(bool enable)
    {
        string subKey = $@"Software\DualWebTestes-{Guid.NewGuid():N}";
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(subKey);
            key.SetValue(WindowsRegistryAutoStartManager.LegacyValueName, "antigo.exe");
            var manager = new WindowsRegistryAutoStartManager(subKey);

            Assert.True(manager.IsAutoStartEnabled());
            Assert.Equal("antigo.exe", manager.GetCurrentRegistrationCommand());

            Assert.True(enable ? manager.EnableAutoStart("novo.exe", null) : manager.DisableAutoStart());

            Assert.Null(key.GetValue("SecondMonitorAgent"));
            Assert.Equal(enable, manager.IsAutoStartEnabled());
            Assert.Equal(enable ? "novo.exe" : null, manager.GetCurrentRegistrationCommand());
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(subKey, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void WindowVisibilityController_HideConsoleWindow_DoesNotThrow()
    {
        // Must be safe to call in any environment (including non-interactive test runner or redirected console)
        var exception = Record.Exception(() => WindowVisibilityController.HideConsoleWindow());
        Assert.Null(exception);
    }
}
