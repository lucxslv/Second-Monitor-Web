using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SecondMonitor.Agent.Configuration;
using SecondMonitor.Agent.Session;

namespace SecondMonitor.Agent.Networking;

public sealed class IceRestartCoordinator : IIceRestartCoordinator
{
    private readonly SessionManager _sessionManager;
    private readonly AgentOptions _options;
    private readonly ILogger<IceRestartCoordinator> _logger;
    private readonly int _phase1DurationMs;
    private readonly object _syncLock = new();

    private CancellationTokenSource? _phase2Cts;
    private Task? _phase2Task;
    private bool _isRecovering;
    private int _currentRecoveryPhase;
    private int _disposed;

    public event Func<bool, CancellationToken, Task>? OnIceRestartOfferRequired;

    public bool IsRecovering
    {
        get
        {
            lock (_syncLock)
            {
                return _isRecovering;
            }
        }
        private set
        {
            lock (_syncLock)
            {
                _isRecovering = value;
            }
        }
    }

    public int CurrentRecoveryPhase
    {
        get
        {
            lock (_syncLock)
            {
                return _currentRecoveryPhase;
            }
        }
        private set
        {
            lock (_syncLock)
            {
                _currentRecoveryPhase = value;
            }
        }
    }

    public IceRestartCoordinator(
        SessionManager sessionManager,
        IOptions<AgentOptions> options,
        ILogger<IceRestartCoordinator> logger,
        int phase1DurationMs = 4000)
    {
        _sessionManager = sessionManager ?? throw new ArgumentNullException(nameof(sessionManager));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _phase1DurationMs = Math.Max(10, phase1DurationMs);
    }

    public async Task NotifyConnectionStateChangedAsync(string state, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(state))
        {
            return;
        }

        string normalized = state.Trim().ToLowerInvariant();

        if (normalized == "disconnected")
        {
            await HandleDisconnectedStateAsync(ct).ConfigureAwait(false);
        }
        else if (normalized == "connected")
        {
            await HandleConnectedStateAsync().ConfigureAwait(false);
        }
        else if (normalized == "failed" || normalized == "closed")
        {
            CancelActiveRecovery();
        }
    }

    private async Task HandleDisconnectedStateAsync(CancellationToken ct)
    {
        lock (_syncLock)
        {
            if (_isRecovering || (_sessionManager.CurrentState != SessionState.Connected && _sessionManager.CurrentState != SessionState.Recovering))
            {
                return;
            }

            _isRecovering = true;
            _currentRecoveryPhase = 1;
        }

        _logger.LogWarning("WebRTC transport transitório 'disconnected' detectado. Iniciando Fase 1 de ICE Restart.");
        if (_sessionManager.CurrentState == SessionState.Connected)
        {
            await _sessionManager.HandleTransportDisconnectedAsync(_sessionManager.GenerationId, DateTimeOffset.UtcNow).ConfigureAwait(false);
        }

        // Dispara oferta de ICE Restart (Fase 1: Direto / STUN)
        if (OnIceRestartOfferRequired is not null)
        {
            try
            {
                await OnIceRestartOfferRequired.Invoke(false, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Falha ao emitir oferta de ICE Restart na Fase 1.");
            }
        }

        // Agenda transição para Fase 2 (Escalada para TURN relay)
        lock (_syncLock)
        {
            _phase2Cts?.Cancel();
            _phase2Cts?.Dispose();
            _phase2Cts = new CancellationTokenSource();
            CancellationToken phase2Token = _phase2Cts.Token;

            _phase2Task = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(_phase1DurationMs, phase2Token).ConfigureAwait(false);
                    await ExecutePhase2EscalationAsync(phase2Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Cancelamento esperado se reconectar antes do timeout
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Erro no temporizador de escalada para Fase 2 de ICE Restart.");
                }
            }, phase2Token);
        }
    }

    private async Task ExecutePhase2EscalationAsync(CancellationToken ct)
    {
        Func<bool, CancellationToken, Task>? offerCallback = null;

        lock (_syncLock)
        {
            if (!_isRecovering || _sessionManager.CurrentState != SessionState.Recovering)
            {
                return;
            }

            bool hasTurn = _options.IceServers.Any(s => s.Urls.Any(u =>
                u.StartsWith("turn:", StringComparison.OrdinalIgnoreCase) ||
                u.StartsWith("turns:", StringComparison.OrdinalIgnoreCase)));

            if (!hasTurn)
            {
                // Review Focus #3: Sem TURN configurado, não lança exceção e mantém modo direto
                _logger.LogInformation("Fase 2 de ICE Restart alcançada, mas nenhum servidor TURN está configurado. Mantendo tentativa direta.");
                return;
            }

            _currentRecoveryPhase = 2;
            offerCallback = OnIceRestartOfferRequired;
        }

        _logger.LogWarning("Fase 2 de ICE Restart: Escalando para forceRelay: true via servidor TURN.");
        if (offerCallback is not null)
        {
            try
            {
                await offerCallback.Invoke(true, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Falha ao emitir oferta de ICE Restart na Fase 2.");
            }
        }
    }

    private async Task HandleConnectedStateAsync()
    {
        bool wasRecovering;
        lock (_syncLock)
        {
            wasRecovering = _isRecovering;
            CancelActiveRecoveryInternal();
        }

        if (wasRecovering && _sessionManager.CurrentState == SessionState.Recovering)
        {
            _logger.LogInformation("Conexão WebRTC restabelecida com sucesso dentro do grace period.");
            await _sessionManager.HandleTransportRestoredAsync(_sessionManager.GenerationId, DateTimeOffset.UtcNow).ConfigureAwait(false);
        }
    }

    public void CancelActiveRecovery()
    {
        lock (_syncLock)
        {
            CancelActiveRecoveryInternal();
        }
    }

    private void CancelActiveRecoveryInternal()
    {
        _isRecovering = false;
        _currentRecoveryPhase = 0;

        if (_phase2Cts is not null)
        {
            try
            {
                _phase2Cts.Cancel();
                _phase2Cts.Dispose();
            }
            catch
            {
                // Ignore cancellation exceptions
            }
            _phase2Cts = null;
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return ValueTask.CompletedTask;
        }

        CancelActiveRecovery();
        return ValueTask.CompletedTask;
    }
}
