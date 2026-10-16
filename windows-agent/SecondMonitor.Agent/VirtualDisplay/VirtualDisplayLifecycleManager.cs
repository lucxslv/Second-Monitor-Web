using SecondMonitor.Agent.Capture;
using SecondMonitor.Agent.Configuration;
using SecondMonitor.Agent.Session;

namespace SecondMonitor.Agent.VirtualDisplay;

/// <summary>
/// Orquestra o ciclo de vida efêmero do monitor virtual IDD.
/// Garante que o monitor virtual exista exclusivamente enquanto a sessão estiver ativa
/// (Negotiating, Connected ou durante a janela de recuperação Recovering de 8s),
/// removendo-o imediatamente em Disconnected, Revoked, Expired, Failed ou DisposeAsync.
/// </summary>
public sealed class VirtualDisplayLifecycleManager : IVirtualDisplayController
{
    private readonly AgentOptions _options;
    private readonly SessionManager _sessionManager;
    private readonly IScreenCaptureSource _captureSource;
    private readonly IVirtualDisplayDriverAdapter _driverAdapter;
    private readonly IDisplayTopologyConfigurator _topologyConfigurator;
    private readonly SemaphoreSlim _mutex = new(1, 1);

    private int? _activeSlotIndex;
    private int? _activeDisplayIndex;
    private string? _activeDeviceName;
    private CancellationTokenSource? _watchdogCts;
    private Task? _watchdogTask;
    private bool _disposed;

    public VirtualDisplayLifecycleManager(
        AgentOptions options,
        SessionManager sessionManager,
        IScreenCaptureSource captureSource,
        IVirtualDisplayDriverAdapter driverAdapter,
        IDisplayTopologyConfigurator topologyConfigurator)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _sessionManager = sessionManager ?? throw new ArgumentNullException(nameof(sessionManager));
        _captureSource = captureSource ?? throw new ArgumentNullException(nameof(captureSource));
        _driverAdapter = driverAdapter ?? throw new ArgumentNullException(nameof(driverAdapter));
        _topologyConfigurator = topologyConfigurator ?? throw new ArgumentNullException(nameof(topologyConfigurator));

        _sessionManager.OnStateChanged += HandleSessionStateChanged;
    }

    public bool IsVirtualDisplayActive => _activeSlotIndex.HasValue && _activeDisplayIndex.HasValue;

    public int? ActiveVirtualDisplayIndex => _activeDisplayIndex;

    public VirtualDisplayDriverStatus GetDriverStatus()
    {
        if (!_options.EnableVirtualDisplay)
        {
            return new VirtualDisplayDriverStatus(
                false,
                _driverAdapter.DriverName,
                "Monitor virtual desativado na configuração (EnableVirtualDisplay=false).");
        }

        return _driverAdapter.Probe();
    }

    public async Task<VirtualDisplayActivationResult> AcquireForSessionAsync(
        VirtualDisplaySessionRequest request,
        CancellationToken ct)
    {
        await _mutex.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Review Focus #5: Se já existir um slot virtual ativo de negociação anterior,
            // libera-o antes de adquirir ou reconfigurar para evitar vazamento de monitores virtuais.
            if (_activeSlotIndex.HasValue)
            {
                await ReleaseSlotInternalAsync(CancellationToken.None).ConfigureAwait(false);
            }

            int fallbackIndex = Math.Max(0, request.FallbackDisplayIndex);

            // IMPORTANT-3: Rejeita e não aloca slot se a sessão não estiver ativa
            if (_sessionManager.CurrentState is not (SessionState.Authenticating or SessionState.Authorized or SessionState.Negotiating or SessionState.Connected or SessionState.Recovering))
            {
                return new VirtualDisplayActivationResult(
                    IsVirtualDisplayActive: false,
                    TargetDisplayIndex: fallbackIndex,
                    DriverName: _driverAdapter.DriverName,
                    StatusMessage: "Sessão não está em estado ativo.",
                    VirtualDisplayInfo: null);
            }

            if (!request.UseVirtualDisplay || !_options.EnableVirtualDisplay)
            {
                return new VirtualDisplayActivationResult(
                    IsVirtualDisplayActive: false,
                    TargetDisplayIndex: fallbackIndex,
                    DriverName: _driverAdapter.DriverName,
                    StatusMessage: "Usando monitor físico selecionado.",
                    VirtualDisplayInfo: null);
            }

            VirtualDisplayDriverStatus probe = _driverAdapter.Probe();
            if (!probe.IsAvailable)
            {
                // Review Focus #3: Fallback transparente quando nenhum driver IDD está instalado
                return new VirtualDisplayActivationResult(
                    IsVirtualDisplayActive: false,
                    TargetDisplayIndex: fallbackIndex,
                    DriverName: probe.DriverName,
                    StatusMessage: $"Fallback para monitor físico #{fallbackIndex}: {probe.Details}",
                    VirtualDisplayInfo: null);
            }

            IReadOnlyList<DisplayInfo> previousDisplays = _captureSource.GetAvailableDisplays();
            int? slotIndex = await _driverAdapter.PlugMonitorAsync(ct).ConfigureAwait(false);
            if (!slotIndex.HasValue)
            {
                return new VirtualDisplayActivationResult(
                    IsVirtualDisplayActive: false,
                    TargetDisplayIndex: fallbackIndex,
                    DriverName: probe.DriverName,
                    StatusMessage: $"Falha ao conectar monitor virtual via {probe.DriverName}; usando monitor físico #{fallbackIndex}.",
                    VirtualDisplayInfo: null);
            }

            // Inicia o heartbeat do watchdog imediatamente para manter o monitor conectado
            // enquanto o Windows PnP e DWM negociam a topologia (evita timeout do driver Parsec VDD).
            StartWatchdogLoop(slotIndex.Value);

            int width = request.Width > 0 ? request.Width : _options.DefaultWidth;
            int height = request.Height > 0 ? request.Height : _options.DefaultHeight;
            int refreshRateHz = request.RefreshRateHz is > 0 and <= 120 ? request.RefreshRateHz : _options.DefaultFps;

            // CRITICAL-3: Proteger contra cancelamento ou exceção durante a detecção/configuração da topologia
            DisplayInfo? configuredDisplay;
            try
            {
                configuredDisplay = await _topologyConfigurator.ConfigureAndLocateVirtualDisplayAsync(
                    previousDisplays,
                    width,
                    height,
                    refreshRateHz,
                    request.Placement,
                    ct).ConfigureAwait(false);
            }
            catch
            {
                StopWatchdogLoop();
                // IMPORTANT-2: Garantir que o slot recém-plugado seja sempre removido mesmo em cancelamento de ct
                await _driverAdapter.UnplugMonitorAsync(slotIndex.Value, CancellationToken.None).ConfigureAwait(false);
                throw;
            }

            if (configuredDisplay is null)
            {
                StopWatchdogLoop();
                // Garante que o slot recém-plugado não fique órfão caso a topologia falhe
                _ = await _driverAdapter.UnplugMonitorAsync(slotIndex.Value, CancellationToken.None).ConfigureAwait(false);
                return new VirtualDisplayActivationResult(
                    IsVirtualDisplayActive: false,
                    TargetDisplayIndex: fallbackIndex,
                    DriverName: probe.DriverName,
                    StatusMessage: $"Monitor virtual conectado, mas não foi possível configurar topologia estendida; revertido para monitor #{fallbackIndex}.",
                    VirtualDisplayInfo: null);
            }

            _activeSlotIndex = slotIndex.Value;
            _activeDisplayIndex = configuredDisplay.Index;
            _activeDeviceName = configuredDisplay.Name;

            return new VirtualDisplayActivationResult(
                IsVirtualDisplayActive: true,
                TargetDisplayIndex: configuredDisplay.Index,
                DriverName: probe.DriverName,
                StatusMessage: $"Monitor virtual ativo ({configuredDisplay.Name} {configuredDisplay.Width}x{configuredDisplay.Height} em X={configuredDisplay.BoundsX}, Y={configuredDisplay.BoundsY}).",
                VirtualDisplayInfo: configuredDisplay);
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async Task ReleaseActiveVirtualDisplayAsync(CancellationToken ct = default)
    {
        if (_disposed)
        {
            return;
        }

        await _mutex.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await ReleaseSlotInternalAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async Task TickWatchdogAsync(CancellationToken ct = default)
    {
        if (_disposed || !_activeSlotIndex.HasValue)
        {
            return;
        }

        await _mutex.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_activeSlotIndex.HasValue)
            {
                _ = await _driverAdapter.PingWatchdogAsync(_activeSlotIndex.Value, ct).ConfigureAwait(false);
            }
        }
        catch
        {
            // Ignorar falha transitória de ping
        }
        finally
        {
            _mutex.Release();
        }
    }

    private void StartWatchdogLoop(int slotIndex)
    {
        StopWatchdogLoop();
        _watchdogCts = new CancellationTokenSource();
        var token = _watchdogCts.Token;

        _watchdogTask = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(150));
            try
            {
                while (!token.IsCancellationRequested && await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                {
                    await _driverAdapter.PingWatchdogAsync(slotIndex, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Normal cancellation
            }
            catch
            {
                // Ignorar exceções em loop de background
            }
        }, token);
    }

    private void StopWatchdogLoop()
    {
        if (_watchdogCts is not null)
        {
            try
            {
                _watchdogCts.Cancel();
                _watchdogCts.Dispose();
            }
            catch
            {
                // Ignorar exceções de cancelamento
            }

            _watchdogCts = null;
            _watchdogTask = null;
        }
    }

    private async Task ReleaseSlotInternalAsync(CancellationToken ct)
    {
        StopWatchdogLoop();

        if (!_activeSlotIndex.HasValue)
        {
            _activeDisplayIndex = null;
            return;
        }

        int slotToRelease = _activeSlotIndex.Value;
        string? deviceToDetach = _activeDeviceName;
        _activeSlotIndex = null;
        _activeDisplayIndex = null;
        _activeDeviceName = null;

        if (!string.IsNullOrEmpty(deviceToDetach))
        {
            try
            {
                await _topologyConfigurator.DetachDisplayAsync(deviceToDetach, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Ignorar falha de detach
            }
        }

        try
        {
            _ = await _driverAdapter.UnplugMonitorAsync(slotToRelease, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Garantir limpeza sem propagar exceções de IOCTL/Named Pipe no encerramento
        }
    }

    private void HandleSessionStateChanged(SessionState state, string reason)
    {
        // Review Focus #1 & #2:
        // Preserva o monitor virtual durante Negotiating, Connected e Recovering (grace period de 8s).
        // Despluga imediatamente em Disconnected, Revoked, Expired ou Failed.
        if (state is SessionState.Disconnected or SessionState.Revoked or SessionState.Expired or SessionState.Failed)
        {
            ReleaseActiveVirtualDisplayAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        StopWatchdogLoop();
        _sessionManager.OnStateChanged -= HandleSessionStateChanged;
        await ReleaseActiveVirtualDisplayAsync(CancellationToken.None).ConfigureAwait(false);
        _disposed = true;
        _mutex.Dispose();
    }
}
