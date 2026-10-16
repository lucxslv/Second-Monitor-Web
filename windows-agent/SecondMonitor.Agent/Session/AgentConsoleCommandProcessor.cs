using SecondMonitor.Agent.Input;

namespace SecondMonitor.Agent.Session;

public sealed class AgentConsoleCommandProcessor
{
    private readonly PairingPinManager _pinManager;
    private readonly SessionManager _sessionManager;
    private readonly IInputCommandChannel? _inputChannel;

    public AgentConsoleCommandProcessor(
        PairingPinManager pinManager,
        SessionManager sessionManager,
        IInputCommandChannel? inputChannel = null)
    {
        _pinManager = pinManager ?? throw new ArgumentNullException(nameof(pinManager));
        _sessionManager = sessionManager ?? throw new ArgumentNullException(nameof(sessionManager));
        _inputChannel = inputChannel;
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
                await _sessionManager.RevokeSessionAsync("Revogado pelo operador via console [R]").ConfigureAwait(false);
                return $"[REVOKE] Sessão revogada. Estado atual: {_sessionManager.CurrentState}";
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

            case 'S':
            {
                string activePin = _pinManager.GetActivePin(nowUtc) ?? "(consumido/expirado)";
                string sessionId = _sessionManager.ActiveSessionId ?? "(nenhuma)";
                string inputStatus = _inputChannel is null
                    ? "N/A"
                    : (_inputChannel.IsEnabled ? "Ativo" : "SomenteVisualizacao");
                return $"[STATUS] Estado={_sessionManager.CurrentState} | Sessão={sessionId} | CapturaAtiva={_sessionManager.IsCaptureAllowed} | ControleRemoto={inputStatus} | PIN={activePin}";
            }

            default:
                return "[HELP] Comandos: [P] Gerar novo PIN | [R] Revogar sessão ativa | [I] Alternar controle remoto | [S] Exibir status";
        }
    }
}
