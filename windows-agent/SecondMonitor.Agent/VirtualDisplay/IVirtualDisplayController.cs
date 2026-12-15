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

    /// <summary>
    /// Com a sessão transmitindo um monitor do PC, confere se ele foi desligado
    /// (o virtual entra no lugar) ou se voltou (o virtual sai). Plugar o monitor
    /// virtual leva alguns segundos: chamar fora de laços que não podem parar.
    /// </summary>
    Task<PcMonitorChange> CheckPcMonitorAsync(CancellationToken ct = default) => Task.FromResult(PcMonitorChange.None);
}
