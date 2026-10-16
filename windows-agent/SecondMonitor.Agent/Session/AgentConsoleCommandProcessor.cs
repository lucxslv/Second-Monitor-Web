namespace SecondMonitor.Agent.Session;

public sealed class AgentConsoleCommandProcessor
{
    private readonly PairingPinManager _pinManager;
    private readonly SessionManager _sessionManager;

    public AgentConsoleCommandProcessor(
        PairingPinManager pinManager,
        SessionManager sessionManager)
    {
        _pinManager = pinManager ?? throw new ArgumentNullException(nameof(pinManager));
        _sessionManager = sessionManager ?? throw new ArgumentNullException(nameof(sessionManager));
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

            case 'S':
            {
                string activePin = _pinManager.GetActivePin(nowUtc) ?? "(consumido/expirado)";
                string sessionId = _sessionManager.ActiveSessionId ?? "(nenhuma)";
                return $"[STATUS] Estado={_sessionManager.CurrentState} | Sessão={sessionId} | CapturaAtiva={_sessionManager.IsCaptureAllowed} | PIN={activePin}";
            }

            default:
                return "[HELP] Comandos: [P] Gerar novo PIN | [R] Revogar sessão ativa | [S] Exibir status";
        }
    }
}
