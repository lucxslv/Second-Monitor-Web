using System.Runtime.Versioning;
using Microsoft.Win32;

namespace DualWeb.Agent.Configuration;

[SupportedOSPlatform("windows")]
public sealed class WindowsRegistryAutoStartManager : IAutoStartManager
{
    public const string RegistrySubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string ValueName = "DualWebAgent";

    // Nome usado até a 1.0.11. Ignorá-lo deixaria o agente antigo abrindo com o
    // Windows, sem aparecer no status nem sair com "disable".
    internal const string LegacyValueName = "SecondMonitorAgent";

    private readonly string _subKey;

    public WindowsRegistryAutoStartManager()
        : this(RegistrySubKey)
    {
    }

    internal WindowsRegistryAutoStartManager(string subKey)
    {
        _subKey = subKey;
    }

    public bool IsAutoStartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(_subKey, writable: false);
            return (key?.GetValue(ValueName) ?? key?.GetValue(LegacyValueName)) is not null;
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
            using var key = Registry.CurrentUser.OpenSubKey(_subKey, writable: false);
            return (key?.GetValue(ValueName) ?? key?.GetValue(LegacyValueName)) as string;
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
            using var key = Registry.CurrentUser.OpenSubKey(_subKey, writable: true);
            if (key is null)
            {
                return false;
            }

            key.SetValue(ValueName, commandLine, RegistryValueKind.String);
            key.DeleteValue(LegacyValueName, throwOnMissingValue: false);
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
            using var key = Registry.CurrentUser.OpenSubKey(_subKey, writable: true);
            if (key is null)
            {
                return false;
            }

            key.DeleteValue(ValueName, throwOnMissingValue: false);
            key.DeleteValue(LegacyValueName, throwOnMissingValue: false);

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
