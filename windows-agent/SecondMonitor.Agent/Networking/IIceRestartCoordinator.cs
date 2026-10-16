namespace SecondMonitor.Agent.Networking;

public interface IIceRestartCoordinator : IAsyncDisposable
{
    event Func<bool, CancellationToken, Task>? OnIceRestartOfferRequired;

    Task NotifyConnectionStateChangedAsync(string state, CancellationToken ct);
    void CancelActiveRecovery();
    bool IsRecovering { get; }
    int CurrentRecoveryPhase { get; }
}
