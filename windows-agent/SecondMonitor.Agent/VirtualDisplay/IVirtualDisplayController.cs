namespace SecondMonitor.Agent.VirtualDisplay;

public interface IVirtualDisplayController : IAsyncDisposable
{
    bool IsVirtualDisplayActive { get; }

    int? ActiveVirtualDisplayIndex { get; }

    VirtualDisplayDriverStatus GetDriverStatus();

    Task<VirtualDisplayActivationResult> AcquireForSessionAsync(
        VirtualDisplaySessionRequest request,
        CancellationToken ct);

    Task ReleaseActiveVirtualDisplayAsync(CancellationToken ct = default);

    Task TickWatchdogAsync(CancellationToken ct = default);
}
