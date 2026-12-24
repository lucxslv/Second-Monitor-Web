using SecondMonitor.Agent.Input;
using SecondMonitor.Agent.VirtualDisplay;

namespace SecondMonitor.Agent.Session;

public sealed class AgentConsoleCommandProcessor
{
    private readonly PairingPinManager _pinManager;
    private readonly SessionManager _sessionManager;
    private readonly IInputCommandChannel? _inputChannel;
    private readonly IVirtualDisplayController? _virtualDisplayController;
    private readonly IPairedDeviceStore? _pairedDeviceStore;

    public AgentConsoleCommandProcessor(
        PairingPinManager pinManager,
        SessionManager sessionManager,
        IInputCommandChannel? inputChannel = null,
        IVirtualDisplayController? virtualDisplayController = null,
        IPairedDeviceStore? pairedDeviceStore = null)
    {
        _pinManager = pinManager ?? throw new ArgumentNullException(nameof(pinManager));
        _sessionManager = sessionManager ?? throw new ArgumentNullException(nameof(sessionManager));
        _inputChannel = inputChannel;
        _virtualDisplayController = virtualDisplayController;
        _pairedDeviceStore = pairedDeviceStore;
    }

    public async Task<string> ExecuteCommandAsync(char keyChar)
    {
        char upper = char.ToUpperInvariant(keyChar);
        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;

        switch (upper)
        {
            case 'P':
            {
                string newPin = _pinManager.GenerateNewPin(nowUtc);
                var exp = _pinManager.GetActivePinExpiration(nowUtc);
                return $"[PIN] Novo PIN One-Time gerado: {newPin} (expira em {exp:HH:mm:ss} UTC)";
            }

            case 'R':
            {
                // Chaves primeiro: o cliente se reconecta sozinho assim que perde a
                // sessão, e entraria de novo com uma chave ainda não apagada.
                try
                {
                    if (_pairedDeviceStore is not null)
                    {
                        await _pairedDeviceStore.RevokeAllDevicesAsync().ConfigureAwait(false);
                    }
                }
                finally
                {
                    await _sessionManager.RevokeSessionAsync("Revogado pelo operador via console [R]").ConfigureAwait(false);
                }
                return $"[REVOKE] Sessão revogada e dispositivos despareados. Estado atual: {_sessionManager.CurrentState}";
            }

            case 'I':
            {
                if (_inputChannel is null)
                {
                    return "[INPUT] Canal de controle remoto não configurado.";
                }

                bool nextEnabled = !_inputChannel.IsEnabled;
                _inputChannel.SetEnabled(nextEnabled);
                string modeLabel = nextEnabled ? "Controle Ativo (Mouse + Teclado)" : "Somente Visualização ( entradas bloqueadas e liberadas )";
                return $"[INPUT] Modo alterado para: {modeLabel}";
            }

            case 'V':
            {
                if (_virtualDisplayController is null)
                {
                    return "[VDD] Controlador de monitor virtual não configurado.";
                }

                if (_virtualDisplayController.IsVirtualDisplayActive)
                {
                    await _virtualDisplayController.ReleaseActiveVirtualDisplayAsync().ConfigureAwait(false);
                    return "[VDD] Monitor virtual ativo foi desconectado com segurança.";
                }

                var driverStatus = _virtualDisplayController.GetDriverStatus();
                return $"[VDD] Driver={driverStatus.DriverName} | Disponível={driverStatus.IsAvailable} | Ativo=False | Detalhes={driverStatus.Details}";
            }

            case 'S':
            {
                string activePin = _pinManager.GetActivePin(nowUtc) ?? "(consumido/expirado)";
                string sessionId = _sessionManager.ActiveSessionId ?? "(nenhuma)";
                string inputStatus = _inputChannel is null
                    ? "N/A"
                    : (_inputChannel.IsEnabled ? "Ativo" : "SomenteVisualizacao");
                string vddStatus = _virtualDisplayController is null
                    ? "N/A"
                    : (_virtualDisplayController.IsVirtualDisplayActive
                        ? $"Ativo(Display#{_virtualDisplayController.ActiveVirtualDisplayIndex})"
                        : "Inativo");
                return $"[STATUS] Estado={_sessionManager.CurrentState} | Sessão={sessionId} | CapturaAtiva={_sessionManager.IsCaptureAllowed} | ControleRemoto={inputStatus} | MonitorVirtual={vddStatus} | PIN={activePin}";
            }

            default:
                return "[HELP] Comandos: [P] Gerar novo PIN | [R] Revogar sessão ativa | [I] Alternar controle remoto | [V] Status/Liberar monitor virtual | [S] Exibir status";
        }
    }
}
