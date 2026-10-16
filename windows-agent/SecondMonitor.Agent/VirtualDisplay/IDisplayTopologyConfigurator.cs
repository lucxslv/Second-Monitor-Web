using SecondMonitor.Agent.Capture;

namespace SecondMonitor.Agent.VirtualDisplay;

public interface IDisplayTopologyConfigurator
{
    Task<DisplayInfo?> ConfigureAndLocateVirtualDisplayAsync(
        IReadOnlyList<DisplayInfo> previousDisplays,
        int width,
        int height,
        int refreshRateHz,
        VirtualDisplayPlacement placement,
        CancellationToken ct);

    Task DetachDisplayAsync(string deviceName, CancellationToken ct = default) => Task.CompletedTask;
}
