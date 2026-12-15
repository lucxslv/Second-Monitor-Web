using SecondMonitor.Agent.Capture;

namespace SecondMonitor.Agent.VirtualDisplay;

public enum VirtualDisplayPlacement
{
    Right = 0,
    Left = 1,
    Above = 2,
    Below = 3,
}

/// <summary>O que mudou numa conferência do monitor do PC (ver <see cref="IPcMonitorPresence"/>).</summary>
public enum PcMonitorChange
{
    None = 0,
    /// <summary>O monitor do PC está desligado e o virtual entrou no lugar dele.</summary>
    Covered = 1,
    /// <summary>O monitor do PC voltou e o virtual saiu.</summary>
    Restored = 2,
    /// <summary>O monitor do PC está desligado e não deu para usar o virtual.</summary>
    NotCovered = 3,
}

public sealed record VirtualDisplayDriverStatus(
    bool IsAvailable,
    string DriverName,
    string Details);

public sealed record VirtualDisplaySessionRequest(
    bool UseVirtualDisplay,
    int FallbackDisplayIndex,
    int Width,
    int Height,
    int RefreshRateHz,
    VirtualDisplayPlacement Placement = VirtualDisplayPlacement.Right);

public sealed record VirtualDisplayActivationResult(
    bool IsVirtualDisplayActive,
    int TargetDisplayIndex,
    string DriverName,
    string StatusMessage,
    DisplayInfo? VirtualDisplayInfo = null);
