namespace SecondMonitor.Agent.VirtualDisplay;

public interface IVirtualDisplayDriverAdapter
{
    string DriverName { get; }
    VirtualDisplayDriverStatus Probe();
    Task<int?> PlugMonitorAsync(CancellationToken ct);
    Task<bool> UnplugMonitorAsync(int slotIndex, CancellationToken ct);
    Task<bool> PingWatchdogAsync(int slotIndex, CancellationToken ct);
}
