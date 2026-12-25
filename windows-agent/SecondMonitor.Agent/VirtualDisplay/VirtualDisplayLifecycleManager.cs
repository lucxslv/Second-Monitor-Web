using SecondMonitor.Agent.Capture;
using SecondMonitor.Agent.Configuration;
using SecondMonitor.Agent.Session;
using SecondMonitor.Agent.Streaming;

namespace SecondMonitor.Agent.VirtualDisplay;

/// <summary>
/// Orquestra o ciclo de vida efêmero do monitor virtual IDD.
/// Garante que o monitor virtual exista exclusivamente enquanto a sessão estiver ativa
/// (Negotiating, Connected ou durante a janela de recuperação Recovering de 8s),
/// removendo-o imediatamente em Disconnected, Revoked, Expired, Failed ou DisposeAsync.
///
/// O monitor virtual entra por dois motivos: a sessão pediu ("estender"), ou ela
/// transmite um monitor do PC que foi desligado. Sem monitor o Windows desenha a
/// tela ~11 vezes por segundo (ver <see cref="IPcMonitorPresence"/>); o virtual
/// tem o próprio relógio e a imagem volta a ser fluida.
/// </summary>
public sealed class VirtualDisplayLifecycleManager : IVirtualDisplayController
{
    /// <summary>Ritmo de <see cref="CheckPcMonitorAsync"/>. As esperas abaixo são contadas em conferências.</summary>
    public const int PcMonitorCheckIntervalMs = 500;
    // Leituras seguidas para agir: trocar o arranjo tira e põe monitores por instantes.
    internal const int ReadingsToAct = 2;
    // Sem driver ou com falha ao plugar, tenta de novo depois de 30 s.
    internal const int ChecksBetweenAttempts = 60;
    // O monitor voltou e sumiu de novo em menos de 1 min (TV que liga e desliga
    // a conexão): exige o dobro de leituras para tirar o virtual outra vez.
    internal const int ChecksOfStableMonitor = 120;

    private const string PcMonitorOffMessage =
        "O monitor do PC está desligado: a imagem vem do monitor virtual, para continuar fluida.";

    private readonly AgentOptions _options;
    private readonly SessionManager _sessionManager;
    private readonly IScreenCaptureSource _captureSource;
    private readonly IVirtualDisplayDriverAdapter _driverAdapter;
    private readonly IDisplayTopologyConfigurator _topologyConfigurator;
    private readonly IPcMonitorPresence? _pcMonitor;
    private readonly SemaphoreSlim _mutex = new(1, 1);

    private int? _activeSlotIndex;
    private int? _activeDisplayIndex;
    private string? _activeDeviceName;
    private CancellationTokenSource? _watchdogCts;
    private Task? _watchdogTask;
    private bool _disposed;

    // O que a sessão em andamento pediu; null sem sessão.
    private VirtualDisplaySessionRequest? _sessionRequest;
    // O virtual está no lugar do monitor desligado, e não porque a sessão pediu.
    private bool _coversPcMonitor;
    private int _pcMonitorReadings;
    private int _readingsToRestore = ReadingsToAct;
    private int _checksToSkip;
    private int _checksSinceRestore = ChecksOfStableMonitor;
    private bool _notCoveredReported;

    public VirtualDisplayLifecycleManager(
        AgentOptions options,
        SessionManager sessionManager,
        IScreenCaptureSource captureSource,
        IVirtualDisplayDriverAdapter driverAdapter,
        IDisplayTopologyConfigurator topologyConfigurator,
        IPcMonitorPresence? pcMonitor = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _sessionManager = sessionManager ?? throw new ArgumentNullException(nameof(sessionManager));
        _captureSource = captureSource ?? throw new ArgumentNullException(nameof(captureSource));
        _driverAdapter = driverAdapter ?? throw new ArgumentNullException(nameof(driverAdapter));
        _topologyConfigurator = topologyConfigurator ?? throw new ArgumentNullException(nameof(topologyConfigurator));
        _pcMonitor = pcMonitor;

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
            // PC sem monitor: o virtual é a única tela, e continua sendo numa nova
            // negociação (tirar e pôr levaria segundos e piscaria a imagem).
            DisplayInfo? onlyDisplay = _activeSlotIndex.HasValue ? FindVirtualAsOnlyDisplay() : null;
            bool keepVirtual = onlyDisplay is not null && !request.UseVirtualDisplay;

            // Review Focus #5: Se já existir um slot virtual ativo de negociação anterior,
            // libera-o antes de adquirir ou reconfigurar para evitar vazamento de monitores virtuais.
            if (_activeSlotIndex.HasValue && !keepVirtual)
            {
                await ReleaseSlotInternalAsync(CancellationToken.None).ConfigureAwait(false);
            }

            int fallbackIndex = Math.Max(0, request.FallbackDisplayIndex);
            _sessionRequest = null;
            _pcMonitorReadings = 0;
            _checksToSkip = 0;
            _notCoveredReported = false;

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

            _sessionRequest = request;
            if (keepVirtual)
            {
                _coversPcMonitor = true;
                return new VirtualDisplayActivationResult(
                    IsVirtualDisplayActive: true,
                    TargetDisplayIndex: onlyDisplay!.Index,
                    DriverName: _driverAdapter.DriverName,
                    StatusMessage: PcMonitorOffMessage,
                    VirtualDisplayInfo: onlyDisplay);
            }

            bool pcWithoutMonitor = onlyDisplay is not null ||
                                    (_options.EnableVirtualDisplay && _pcMonitor?.IsDesktopStalled() == true);
            if (request.UseVirtualDisplay && _options.EnableVirtualDisplay)
            {
                return await PlugAsync(request, request.Width, request.Height, pcWithoutMonitor, ct).ConfigureAwait(false);
            }

            if (pcWithoutMonitor)
            {
                var cover = await CoverPcMonitorAsync(request, ct).ConfigureAwait(false);
                if (cover.IsVirtualDisplayActive)
                {
                    return cover with { StatusMessage = PcMonitorOffMessage };
                }
            }

            return new VirtualDisplayActivationResult(
                IsVirtualDisplayActive: false,
                TargetDisplayIndex: fallbackIndex,
                DriverName: _driverAdapter.DriverName,
                StatusMessage: "Usando monitor físico selecionado.",
                VirtualDisplayInfo: null);
        }
        finally
        {
            _mutex.Release();
        }
    }

    /// <summary>O monitor virtual ativo, se ele for a única tela do PC.</summary>
    private DisplayInfo? FindVirtualAsOnlyDisplay()
    {
        IReadOnlyList<DisplayInfo> displays = _captureSource.GetAvailableDisplays();
        return displays.Count == 1 && DisplaySelection.SameDevice(displays[0].Name, _activeDeviceName) ? displays[0] : null;
    }

    /// <summary>
    /// Pluga o monitor virtual e o põe na área de trabalho. Sem sucesso, o slot
    /// já foi devolvido ao driver.
    /// </summary>
    private async Task<VirtualDisplayActivationResult> PlugAsync(
        VirtualDisplaySessionRequest request,
        int requestedWidth,
        int requestedHeight,
        bool pcWithoutMonitor,
        CancellationToken ct)
    {
        int fallbackIndex = Math.Max(0, request.FallbackDisplayIndex);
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

        int width = requestedWidth > 0 ? requestedWidth : _options.DefaultWidth;
        int height = requestedHeight > 0 ? requestedHeight : _options.DefaultHeight;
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

            if (configuredDisplay is not null && pcWithoutMonitor)
            {
                configuredDisplay = await _topologyConfigurator.DropEmptyOutputsAsync(configuredDisplay, ct).ConfigureAwait(false);
            }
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

    public async Task<PcMonitorChange> CheckPcMonitorAsync(CancellationToken ct = default)
    {
        if (_disposed || _pcMonitor is null || !_options.EnableVirtualDisplay)
        {
            return PcMonitorChange.None;
        }

        await _mutex.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_sessionRequest is not { } request || _sessionManager.CurrentState != SessionState.Connected)
            {
                _pcMonitorReadings = 0;
                return PcMonitorChange.None;
            }

            _checksSinceRestore++;
            if (_checksToSkip > 0)
            {
                _checksToSkip--;
                return PcMonitorChange.None;
            }

            bool changed = _coversPcMonitor
                ? _pcMonitor.IsRealMonitorConnected()
                : !_activeSlotIndex.HasValue && _pcMonitor.IsDesktopStalled();
            _pcMonitorReadings = changed ? _pcMonitorReadings + 1 : 0;
            if (_pcMonitorReadings < (_coversPcMonitor ? _readingsToRestore : ReadingsToAct))
            {
                return PcMonitorChange.None;
            }

            _pcMonitorReadings = 0;
            if (_coversPcMonitor)
            {
                Console.Error.WriteLine("[monitor] o monitor do PC voltou; tirando o monitor virtual");
                await ReleaseSlotInternalAsync(CancellationToken.None).ConfigureAwait(false);
                _checksSinceRestore = 0;
                return PcMonitorChange.Restored;
            }

            if ((await CoverPcMonitorAsync(request, ct).ConfigureAwait(false)).IsVirtualDisplayActive)
            {
                return PcMonitorChange.Covered;
            }

            _checksToSkip = ChecksBetweenAttempts;
            bool firstFailure = !_notCoveredReported;
            _notCoveredReported = true;
            return firstFailure ? PcMonitorChange.NotCovered : PcMonitorChange.None;
        }
        finally
        {
            _mutex.Release();
        }
    }

    /// <summary>
    /// Põe o monitor virtual no lugar do monitor desligado, no tamanho do vídeo
    /// da sessão: a tela do cliente passa a ser a única, e cada pixel do Windows
    /// vira um pixel do vídeo. Antes copiava a resolução do monitor desligado, e
    /// 1920x1080 encolhido em 1366x768 deixava o texto minúsculo no Chromebook.
    /// A conta é a mesma do vídeo já negociado, então a proporção não muda.
    /// </summary>
    private async Task<VirtualDisplayActivationResult> CoverPcMonitorAsync(VirtualDisplaySessionRequest request, CancellationToken ct)
    {
        IReadOnlyList<DisplayInfo> displays = _captureSource.GetAvailableDisplays();
        DisplayInfo? empty = displays.FirstOrDefault(d => d.IsPrimary) ?? displays.FirstOrDefault();
        var (width, height) = VideoFrameGeometry.FitToSource(
            request.Width, request.Height, empty?.Width ?? 0, empty?.Height ?? 0);
        VirtualDisplayActivationResult result;
        try
        {
            result = await PlugAsync(
                request,
                width,
                height,
                pcWithoutMonitor: true,
                ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result = new VirtualDisplayActivationResult(
                IsVirtualDisplayActive: false,
                TargetDisplayIndex: Math.Max(0, request.FallbackDisplayIndex),
                DriverName: _driverAdapter.DriverName,
                StatusMessage: $"Falha ao usar o monitor virtual: {ex.Message}");
        }

        Console.Error.WriteLine($"[monitor] PC sem monitor ligado e o Windows desenhando a tela devagar. {result.StatusMessage}");
        if (result.IsVirtualDisplayActive)
        {
            _coversPcMonitor = true;
            _readingsToRestore = _checksSinceRestore < ChecksOfStableMonitor
                ? Math.Min(_readingsToRestore * 2, ChecksOfStableMonitor)
                : ReadingsToAct;
        }

        return result;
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
            _sessionRequest = null;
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
        _coversPcMonitor = false;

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
