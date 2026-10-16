using System.Runtime.Versioning;
using Microsoft.Win32;

namespace SecondMonitor.Agent.Configuration;

[SupportedOSPlatform("windows")]
public sealed class WindowsRegistryAutoStartManager : IAutoStartManager
{
    public const string RegistrySubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string ValueName = "SecondMonitorAgent";

    public bool IsAutoStartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistrySubKey, writable: false);
            return key?.GetValue(ValueName) is not null;
        }
        catch
        {
            return false;
        }
    }

    public string? GetCurrentRegistrationCommand()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistrySubKey, writable: false);
            return key?.GetValue(ValueName) as string;
        }
        catch
        {
            return null;
        }
    }

    public bool EnableAutoStart(string executablePath, string? arguments = "--minimized")
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            throw new ArgumentException("Caminho do executável não pode ser nulo ou vazio.", nameof(executablePath));
        }

        string commandLine = BuildCommandLine(executablePath, arguments);

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistrySubKey, writable: true);
            if (key is null)
            {
                return false;
            }

            key.SetValue(ValueName, commandLine, RegistryValueKind.String);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool DisableAutoStart()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistrySubKey, writable: true);
            if (key is null)
            {
                return false;
            }

            if (key.GetValue(ValueName) is not null)
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    public static string BuildCommandLine(string executablePath, string? arguments)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            throw new ArgumentException("Caminho do executável não pode ser nulo ou vazio.", nameof(executablePath));
        }

        string trimmedPath = executablePath.Trim();
        string formattedPath = trimmedPath.Contains(' ') && !trimmedPath.StartsWith('"')
            ? $"\"{trimmedPath}\""
            : trimmedPath;

        if (string.IsNullOrWhiteSpace(arguments))
        {
            return formattedPath;
        }

        return $"{formattedPath} {arguments.Trim()}";
    }
}
