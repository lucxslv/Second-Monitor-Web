namespace SecondMonitor.Agent.Configuration;

public interface IAutoStartManager
{
    bool IsAutoStartEnabled();
    bool EnableAutoStart(string executablePath, string? arguments = "--minimized");
    bool DisableAutoStart();
    string? GetCurrentRegistrationCommand();
}
