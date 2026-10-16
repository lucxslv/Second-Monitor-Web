using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SecondMonitor.Agent.Input;
using SecondMonitor.Agent.Networking;
using SecondMonitor.Agent.VirtualDisplay;

namespace SecondMonitor.Agent.Session;

public sealed class GracefulShutdownCoordinator : IAsyncDisposable
{
    private delegate bool ConsoleCtrlDelegate(int ctrlType);

    private const int CtrlCEvent = 0;
    private const int CtrlBreakEvent = 1;
    private const int CtrlCloseEvent = 2;
    private const int CtrlLogoffEvent = 5;
    private const int CtrlShutdownEvent = 6;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleCtrlHandler(ConsoleCtrlDelegate? handler, bool add);

    private readonly IVirtualDisplayController? _virtualDisplayController;
    private readonly IInputCommandChannel? _inputChannel;
    private readonly SignalingWebSocketHandler? _signalingHandler;
    private readonly ILogger<GracefulShutdownCoordinator> _logger;
    private readonly int _teardownTimeoutMs;
    private readonly ConsoleCtrlDelegate? _ctrlHandler;

    private int _shutdownInitiated;

    public bool IsShutdownInitiated => Volatile.Read(ref _shutdownInitiated) == 1;

    public GracefulShutdownCoordinator(
        IVirtualDisplayController? virtualDisplayController = null,
        IInputCommandChannel? inputChannel = null,
        SignalingWebSocketHandler? signalingHandler = null,
        ILogger<GracefulShutdownCoordinator>? logger = null,
        int teardownTimeoutMs = 2000)
    {
        _virtualDisplayController = virtualDisplayController;
        _inputChannel = inputChannel;
        _signalingHandler = signalingHandler;
        _logger = logger ?? NullLogger<GracefulShutdownCoordinator>.Instance;
        _teardownTimeoutMs = Math.Max(200, teardownTimeoutMs);

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            try
            {
                _ctrlHandler = HandleWin32ConsoleCtrl;
                SetConsoleCtrlHandler(_ctrlHandler, true);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Falha ao registrar SetConsoleCtrlHandler no Windows.");
            }
        }
    }

    private bool HandleWin32ConsoleCtrl(int ctrlType)
    {
        string eventName = ctrlType switch
        {
            CtrlCEvent => "CTRL_C",
            CtrlBreakEvent => "CTRL_BREAK",
            CtrlCloseEvent => "CTRL_CLOSE",
            CtrlLogoffEvent => "CTRL_LOGOFF",
            CtrlShutdownEvent => "CTRL_SHUTDOWN",
            _ => $"UNKNOWN_{ctrlType}"
        };

        _logger.LogWarning("Evento do sistema Windows capturado ({Event}). Iniciando encerramento limpo.", eventName);
        try
        {
            InitiateShutdownAsync($"Win32 {eventName}").GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Erro durante encerramento via console handler.");
        }

        return true;
    }

    public async Task InitiateShutdownAsync(string reason, CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _shutdownInitiated, 1) == 1)
        {
            return;
        }

        _logger.LogInformation("Encerramento seguro do Agente iniciado. Motivo: {Reason}", reason);

        // 1. Liberação imediata de entradas (evita botões ou teclas presos na máquina host)
        try
        {
            if (_inputChannel is not null)
            {
                int released = _inputChannel.ReleaseAllPressedInputs();
                _logger.LogInformation("Teclas e botões de mouse liberados no encerramento: {Count}.", released);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Erro ao liberar entradas no encerramento.");
        }

        // 2. Desmontagem forçada do monitor virtual IDD com CancellationToken.None e timeout curto
        if (_virtualDisplayController is not null)
        {
            try
            {
                using var timeoutCts = new CancellationTokenSource(_teardownTimeoutMs);
                await _virtualDisplayController.ReleaseActiveVirtualDisplayAsync(timeoutCts.Token).ConfigureAwait(false);
                _logger.LogInformation("Monitor virtual IDD desmontado com sucesso durante encerramento.");
            }
            catch (OperationCanceledException)
            {
                _logger.LogWarning("Timeout de {Ms}ms atingido ao desmontar monitor virtual no encerramento.", _teardownTimeoutMs);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Erro ao desmontar monitor virtual durante encerramento.");
            }
        }

        // 3. Fechamento de WebSockets de sinalização
        if (_signalingHandler is not null)
        {
            try
            {
                await _signalingHandler.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Erro ao finalizar manipulador de sinalização no encerramento.");
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && _ctrlHandler is not null)
        {
            try
            {
                SetConsoleCtrlHandler(_ctrlHandler, false);
            }
            catch
            {
                // Ignore unregistration errors
            }
        }

        await InitiateShutdownAsync("DisposeAsync").ConfigureAwait(false);
    }
}
