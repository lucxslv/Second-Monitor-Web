using SecondMonitor.Agent.Capture;

namespace SecondMonitor.Agent.VirtualDisplay;

public enum VirtualDisplayPlacement
{
    Right = 0,
    Left = 1,
    Above = 2,
    Below = 3,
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
