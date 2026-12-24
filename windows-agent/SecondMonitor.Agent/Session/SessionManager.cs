using System.Security.Cryptography;
using System.Text;
using SecondMonitor.Agent.Configuration;

namespace SecondMonitor.Agent.Session;

/// <summary>O que um token de sessão ainda vale (ver <see cref="SessionManager.GetTokenStatus"/>).</summary>
public enum SessionTokenStatus
{
    /// <summary>Nunca existiu, venceu, foi revogado ou é de antes de o agente reiniciar.</summary>
    Unknown,

    /// <summary>É o da sessão atual.</summary>
    Active,

    /// <summary>A transmissão dele caiu; o dono pode retomar (<see cref="SessionManager.TryResumeAsync"/>).</summary>
    Suspended,

    /// <summary>Outro cliente autorizado assumiu o lugar dele.</summary>
    Replaced,
}

public sealed class SessionManager : IAsyncDisposable
{
    /// <summary>Quantos tokens substituídos são lembrados; além disso, o mais antigo sai.</summary>
    internal const int MaxReplacedTokens = 32;

    private readonly AgentOptions _options;
    private readonly PairingPinManager _pinManager;
    private readonly AuthRateLimiter _rateLimiter;
    private readonly SemaphoreSlim _mutex = new(1, 1);

    private SessionState _currentState = SessionState.Disconnected;
    private SessionContext? _activeSession;

    // Sessão cuja transmissão caiu (rede, PC congelado). A autorização continua
    // valendo: antes ela morria junto com o vídeo, e uma queda de 10 s virava
    // "digite um novo PIN".
    private SessionContext? _suspendedSession;

    // Tokens trocados por outro cliente, do mais antigo ao mais novo: quem perdeu
    // o lugar precisa saber disso, senão os dois ficariam se derrubando ao
    // reconectar sozinhos. Guardar só o último não basta: com A dormindo, uma
    // recarga da página de B já apagava o de A. A lista é trocada inteira, nunca
    // alterada, porque GetTokenStatus a lê sem o _mutex.
    private ReplacedToken[] _replacedTokens = [];
    private long _generationId;
    private Func<Task>? _activeSessionTeardownCallback;

    public event Action<SessionState, string>? OnStateChanged;

    public SessionManager(
        AgentOptions options,
        PairingPinManager pinManager,
        AuthRateLimiter rateLimiter)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _pinManager = pinManager ?? throw new ArgumentNullException(nameof(pinManager));
        _rateLimiter = rateLimiter ?? throw new ArgumentNullException(nameof(rateLimiter));
    }

    public SessionState CurrentState => _currentState;

    public long GenerationId => Interlocked.Read(ref _generationId);

    public string? ActiveSessionId => _activeSession?.SessionId;

    public SessionContext? ActiveSession => _activeSession;

    /// <summary>
    /// Disciplina de ociosidade: captura e codificação só podem existir em Negotiating, Connected ou Recovering.
    /// </summary>
    public bool IsCaptureAllowed =>
        _currentState is SessionState.Negotiating or SessionState.Connected or SessionState.Recovering;

    public void RegisterTeardownCallback(Func<Task>? callback)
    {
        _activeSessionTeardownCallback = callback;
    }

    public async Task<AuthResult> AuthenticateAsync(
        string clientIp,
        string? pin,
        string? clientName,
        DateTimeOffset nowUtc)
    {
        AuthResult result;
        Func<Task>? teardown;
        await _mutex.WaitAsync().ConfigureAwait(false);
        try
        {
            var preCheck = _rateLimiter.CheckPreAuth(clientIp, nowUtc);
            if (!preCheck.IsAllowed)
            {
                return new AuthResult(
                    false,
                    null,
                    null,
                    null,
                    "RATE_LIMITED",
                    preCheck.Reason,
                    preCheck.RetryAfter);
            }

            // Um PIN errado, vindo de qualquer aparelho da rede, não pode derrubar
            // a sessão que está transmitindo: o estado só muda se não houver uma.
            bool idle = _activeSession is null;
            if (idle)
            {
                TransitionTo(SessionState.Authenticating, "PIN verification started");
            }

            bool valid = _pinManager.TryConsumePin(pin, nowUtc);
            if (!valid)
            {
                var outcome = _rateLimiter.RecordFailure(clientIp, nowUtc);
                if (outcome.GlobalLimitTriggered)
                {
                    _pinManager.InvalidateActivePin();
                }

                if (idle)
                {
                    TransitionTo(SessionState.Disconnected, "Invalid or expired PIN");
                }

                return new AuthResult(
                    false,
                    null,
                    null,
                    null,
                    "INVALID_PIN",
                    outcome.GlobalLimitTriggered
                        ? "Global rate limit triggered; active PIN invalidated."
                        : "Invalid or expired pairing PIN.",
                    outcome.NextDelay);
            }

            _rateLimiter.RecordSuccess(clientIp);
            (result, teardown) = AuthorizeNewSession(clientIp, clientName, "authorized", nowUtc);
        }
        finally
        {
            _mutex.Release();
        }

        await RunTeardownAsync(teardown).ConfigureAwait(false);
        return result;
    }

    public async Task<AuthResult> AuthenticateWithPrevalidatedTokenAsync(string clientIp, string clientName, DateTimeOffset nowUtc)
    {
        AuthResult result;
        Func<Task>? teardown;
        await _mutex.WaitAsync().ConfigureAwait(false);
        try
        {
            var preCheck = _rateLimiter.CheckPreAuth(clientIp, nowUtc);
            if (!preCheck.IsAllowed)
            {
                return new AuthResult(
                    false,
                    null,
                    null,
                    null,
                    "RATE_LIMITED",
                    preCheck.Reason,
                    preCheck.RetryAfter);
            }

            _rateLimiter.RecordSuccess(clientIp);
            (result, teardown) = AuthorizeNewSession(clientIp, clientName, "authorized via paired device", nowUtc);
        }
        finally
        {
            _mutex.Release();
        }

        await RunTeardownAsync(teardown).ConfigureAwait(false);
        return result;
    }

    /// <summary>Troca a sessão atual por uma nova. Chamar com o <see cref="_mutex"/>.</summary>
    private (AuthResult Result, Func<Task>? Teardown) AuthorizeNewSession(
        string clientIp, string? clientName, string how, DateTimeOffset nowUtc)
    {
        string? previousToken = (_activeSession ?? _suspendedSession)?.SessionToken;
        var teardown = DetachActiveSession();
        _suspendedSession = null;
        if (previousToken is not null)
        {
            _replacedTokens =
            [
                .. _replacedTokens.Where(t => nowUtc < t.ForgetAtUtc).TakeLast(MaxReplacedTokens - 1),
                new ReplacedToken(previousToken, nowUtc + TokenLifetime),
            ];
        }

        var session = new SessionContext
        {
            SessionId = Guid.NewGuid().ToString("N")[..12],
            SessionToken = GenerateSecureToken(),
            ClientIp = clientIp,
            ClientName = string.IsNullOrWhiteSpace(clientName) ? "Chromebook-Web" : clientName.Trim(),
            CreatedAtUtc = nowUtc,
            ExpiresAtUtc = nowUtc + TokenLifetime,
            Width = _options.DefaultWidth,
            Height = _options.DefaultHeight,
            Fps = _options.DefaultFps
        };
        _activeSession = session;

        TransitionTo(SessionState.Authorized, $"Session {session.SessionId} {how}");
        return (new AuthResult(true, session.SessionId, session.SessionToken, session.ExpiresAtUtc, null, null, TimeSpan.Zero), teardown);
    }

    /// <summary>
    /// Prazo do token sem transmitir. Uma sessão conectada não vence: ela era
    /// encerrada no meio do uso 8 h depois do pareamento.
    /// </summary>
    private TimeSpan TokenLifetime => TimeSpan.FromHours(Math.Max(1, _options.SessionTokenExpirationHours));

    public bool ValidateToken(string? sessionToken, DateTimeOffset nowUtc)
    {
        var session = _activeSession;
        if (session is null || string.IsNullOrWhiteSpace(sessionToken))
        {
            return false;
        }

        if (_currentState is SessionState.Disconnected or SessionState.Revoked or SessionState.Expired or SessionState.Failed)
        {
            return false;
        }

        if (nowUtc >= session.ExpiresAtUtc)
        {
            return false;
        }

        return TokensMatch(session.SessionToken, sessionToken);
    }

    /// <summary>
    /// Por que <see cref="ValidateToken"/> recusou um token: quem o tem precisa
    /// saber se retoma, se parou porque outro cliente assumiu ou se autentica de novo.
    /// </summary>
    public SessionTokenStatus GetTokenStatus(string? sessionToken, DateTimeOffset nowUtc)
    {
        if (ValidateToken(sessionToken, nowUtc))
        {
            return SessionTokenStatus.Active;
        }

        if (string.IsNullOrWhiteSpace(sessionToken))
        {
            return SessionTokenStatus.Unknown;
        }

        if (_suspendedSession is { } suspended && nowUtc < suspended.ExpiresAtUtc &&
            TokensMatch(suspended.SessionToken, sessionToken))
        {
            return SessionTokenStatus.Suspended;
        }

        return _replacedTokens.Any(t => nowUtc < t.ForgetAtUtc && TokensMatch(t.Token, sessionToken))
            ? SessionTokenStatus.Replaced
            : SessionTokenStatus.Unknown;
    }

    /// <summary>
    /// Reativa a sessão cuja transmissão caiu: volta a Authorized, com o mesmo
    /// token, pronta para um novo start_session. Se o token já é o da sessão
    /// atual não muda nada (a conexão WebSocket caiu, mas o vídeo não).
    /// Com outro cliente transmitindo, um token desconhecido (o agente reiniciou,
    /// o prazo venceu) também perdeu o lugar: responder Unknown faria a página
    /// entrar sozinha com a chave salva e derrubar quem está em uso.
    /// </summary>
    public async Task<SessionTokenStatus> TryResumeAsync(string? sessionToken, DateTimeOffset nowUtc)
    {
        await _mutex.WaitAsync().ConfigureAwait(false);
        try
        {
            var status = GetTokenStatus(sessionToken, nowUtc);
            if (status == SessionTokenStatus.Unknown && IsCaptureAllowed)
            {
                return SessionTokenStatus.Replaced;
            }

            if (status != SessionTokenStatus.Suspended)
            {
                return status;
            }

            _activeSession = _suspendedSession!;
            _suspendedSession = null;
            _activeSession.ExpiresAtUtc = nowUtc + TokenLifetime;
            _activeSession.DisconnectedSinceUtc = null;
            TransitionTo(SessionState.Authorized, $"Session {_activeSession.SessionId} resumed");
            return SessionTokenStatus.Active;
        }
        finally
        {
            _mutex.Release();
        }
    }

    private sealed record ReplacedToken(string Token, DateTimeOffset ForgetAtUtc);

    private static bool TokensMatch(string expectedToken, string actualToken)
    {
        byte[] expected = Encoding.UTF8.GetBytes(expectedToken);
        byte[] actual = Encoding.UTF8.GetBytes(actualToken.Trim());
        return expected.Length == actual.Length && CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    public async Task<NegotiationLease> BeginNegotiationAsync(
        string sessionToken,
        int displayIndex,
        int width,
        int height,
        int fps,
        DateTimeOffset nowUtc)
    {
        await _mutex.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!ValidateToken(sessionToken, nowUtc) || _activeSession is null)
            {
                throw new UnauthorizedAccessException("Session token is invalid or expired.");
            }

            // Incrementa GenerationId sob exclusão mútua para invalidar qualquer negociação concorrente anterior
            long nextGeneration = Interlocked.Increment(ref _generationId);

            _activeSession.DisplayIndex = Math.Max(0, displayIndex);
            _activeSession.Width = width > 0 ? width : _options.DefaultWidth;
            _activeSession.Height = height > 0 ? height : _options.DefaultHeight;
            _activeSession.Fps = fps is > 0 and <= 60 ? fps : _options.DefaultFps;
            _activeSession.DisconnectedSinceUtc = null;

            TransitionTo(SessionState.Negotiating, $"Negotiating generation {nextGeneration}");

            return new NegotiationLease(
                _activeSession.SessionId,
                nextGeneration,
                _activeSession.DisplayIndex,
                _activeSession.Width,
                _activeSession.Height,
                _activeSession.Fps);
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async Task MarkConnectedAsync(long generationId)
    {
        await _mutex.WaitAsync().ConfigureAwait(false);
        try
        {
            if (generationId != _generationId || _activeSession is null)
            {
                return;
            }

            _activeSession.DisconnectedSinceUtc = null;
            TransitionTo(SessionState.Connected, $"Generation {generationId} media connected");
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async Task HandleTransportDisconnectedAsync(long generationId, DateTimeOffset nowUtc)
    {
        await _mutex.WaitAsync().ConfigureAwait(false);
        try
        {
            if (generationId != _generationId || _activeSession is null)
            {
                return;
            }

            if (_currentState is SessionState.Connected or SessionState.Negotiating)
            {
                _activeSession.DisconnectedSinceUtc = nowUtc;
                TransitionTo(SessionState.Recovering, "Transport disconnected; grace period started");
            }
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async Task HandleTransportRestoredAsync(long generationId, DateTimeOffset nowUtc)
    {
        await _mutex.WaitAsync().ConfigureAwait(false);
        try
        {
            if (generationId != _generationId || _activeSession is null)
            {
                return;
            }

            if (_currentState == SessionState.Recovering && _activeSession.DisconnectedSinceUtc.HasValue)
            {
                TimeSpan elapsed = nowUtc - _activeSession.DisconnectedSinceUtc.Value;
                if (elapsed <= TimeSpan.FromSeconds(_options.DisconnectGracePeriodSeconds))
                {
                    _activeSession.DisconnectedSinceUtc = null;
                    TransitionTo(SessionState.Connected, "Transport recovered within grace period");
                }
            }
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async Task EvaluateRecoveryDeadlineAsync(DateTimeOffset nowUtc)
    {
        Func<Task>? teardown = null;
        await _mutex.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_suspendedSession is not null && nowUtc >= _suspendedSession.ExpiresAtUtc)
            {
                _suspendedSession = null;
            }

            if (_activeSession is null)
            {
                return;
            }

            if (_currentState == SessionState.Connected)
            {
                _activeSession.ExpiresAtUtc = nowUtc + TokenLifetime;
                return;
            }

            if (nowUtc >= _activeSession.ExpiresAtUtc)
            {
                teardown = CloseActiveSession(SessionState.Expired, "Session token TTL reached", "Cleaned up expired session");
            }
            else if (_currentState == SessionState.Recovering && _activeSession.DisconnectedSinceUtc.HasValue &&
                     nowUtc - _activeSession.DisconnectedSinceUtc.Value > TimeSpan.FromSeconds(_options.DisconnectGracePeriodSeconds))
            {
                _suspendedSession = _activeSession;
                teardown = CloseActiveSession(
                    SessionState.Failed, "Disconnect grace period exceeded", "Cleaned up failed session; waiting for the client to resume");
            }
        }
        finally
        {
            _mutex.Release();
        }

        await RunTeardownAsync(teardown).ConfigureAwait(false);
    }

    public async Task HandleTransportFailedAsync(long generationId, string reason)
    {
        Func<Task>? teardown;
        await _mutex.WaitAsync().ConfigureAwait(false);
        try
        {
            if (generationId != _generationId || _activeSession is null)
            {
                return;
            }

            _suspendedSession = _activeSession;
            teardown = CloseActiveSession(
                SessionState.Failed, reason, "Cleaned up after transport failure; waiting for the client to resume");
        }
        finally
        {
            _mutex.Release();
        }

        await RunTeardownAsync(teardown).ConfigureAwait(false);
    }

    public async Task RevokeSessionAsync(string reason)
    {
        Func<Task>? teardown;
        await _mutex.WaitAsync().ConfigureAwait(false);
        try
        {
            _suspendedSession = null;
            _replacedTokens = [];
            teardown = CloseActiveSession(SessionState.Revoked, reason, "Session revoked and resources released");
        }
        finally
        {
            _mutex.Release();
        }

        await RunTeardownAsync(teardown).ConfigureAwait(false);
    }

    public async Task EndSessionAsync(string? sessionToken)
    {
        Func<Task>? teardown;
        await _mutex.WaitAsync().ConfigureAwait(false);
        try
        {
            _suspendedSession = null;
            if (_activeSession is null)
            {
                return;
            }

            teardown = DetachActiveSession();
            TransitionTo(SessionState.Disconnected, "Session ended cleanly");
        }
        finally
        {
            _mutex.Release();
        }

        await RunTeardownAsync(teardown).ConfigureAwait(false);
    }

    private Func<Task>? CloseActiveSession(SessionState finalState, string reason, string cleanupReason)
    {
        TransitionTo(finalState, reason);
        var teardown = DetachActiveSession();
        TransitionTo(SessionState.Disconnected, cleanupReason);
        return teardown;
    }

    /// <summary>
    /// Tira a sessão do ar e devolve a limpeza dela. Quem chama a executa depois
    /// de soltar o <see cref="_mutex"/>: a limpeza espera a troca de stream do
    /// SignalingWebSocketHandler, que por sua vez espera este mutex ao negociar.
    /// Com a limpeza aqui dentro, uma queda no instante de um start_session
    /// travava os dois para sempre.
    /// </summary>
    private Func<Task>? DetachActiveSession()
    {
        Interlocked.Increment(ref _generationId);
        _activeSession = null;
        return Interlocked.Exchange(ref _activeSessionTeardownCallback, null);
    }

    private static async Task RunTeardownAsync(Func<Task>? teardown)
    {
        if (teardown is null)
        {
            return;
        }

        try
        {
            await teardown().ConfigureAwait(false);
        }
        catch
        {
            // Garantir limpeza sem propagar falha de socket/peer já fechado
        }
    }

    private void TransitionTo(SessionState nextState, string reason)
    {
        _currentState = nextState;
        foreach (var listener in OnStateChanged?.GetInvocationList() ?? [])
        {
            try
            {
                ((Action<SessionState, string>)listener)(nextState, reason);
            }
            catch (Exception ex)
            {
                // Falha de quem escuta (ex.: driver do monitor virtual) não pode
                // interromper a troca de estado no meio.
                Console.Error.WriteLine($"[session] falha ao avisar a mudança para {nextState}: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    private static string GenerateSecureToken()
    {
        byte[] bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }

    public async ValueTask DisposeAsync()
    {
        Func<Task>? teardown;
        await _mutex.WaitAsync().ConfigureAwait(false);
        try
        {
            _suspendedSession = null;
            teardown = DetachActiveSession();
            TransitionTo(SessionState.Disconnected, "SessionManager disposed");
        }
        finally
        {
            _mutex.Release();
        }

        await RunTeardownAsync(teardown).ConfigureAwait(false);
        _mutex.Dispose();
    }
}
