using System.Security.Cryptography;
using System.Text;
using SecondMonitor.Agent.Configuration;

namespace SecondMonitor.Agent.Session;

public sealed class SessionManager : IAsyncDisposable
{
    private readonly AgentOptions _options;
    private readonly PairingPinManager _pinManager;
    private readonly AuthRateLimiter _rateLimiter;
    private readonly SemaphoreSlim _mutex = new(1, 1);

    private SessionState _currentState = SessionState.Disconnected;
    private SessionContext? _activeSession;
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

            TransitionTo(SessionState.Authenticating, "PIN verification started");

            bool valid = _pinManager.TryConsumePin(pin, nowUtc);
            if (!valid)
            {
                var outcome = _rateLimiter.RecordFailure(clientIp, nowUtc);
                if (outcome.GlobalLimitTriggered)
                {
                    _pinManager.InvalidateActivePin();
                }

                TransitionTo(SessionState.Disconnected, "Invalid or expired PIN");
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

            // Se havia sessão anterior, limpa-a antes de autorizar a nova
            await TeardownActiveResourcesInternalAsync().ConfigureAwait(false);

            string sessionId = Guid.NewGuid().ToString("N")[..12];
            string sessionToken = GenerateSecureToken();
            DateTimeOffset expiresAt = nowUtc.AddHours(Math.Max(1, _options.SessionTokenExpirationHours));

            _activeSession = new SessionContext
            {
                SessionId = sessionId,
                SessionToken = sessionToken,
                ClientIp = clientIp,
                ClientName = string.IsNullOrWhiteSpace(clientName) ? "Chromebook-Web" : clientName.Trim(),
                CreatedAtUtc = nowUtc,
                ExpiresAtUtc = expiresAt,
                Width = _options.DefaultWidth,
                Height = _options.DefaultHeight,
                Fps = _options.DefaultFps
            };

            TransitionTo(SessionState.Authorized, $"Session {sessionId} authorized");
            return new AuthResult(true, sessionId, sessionToken, expiresAt, null, null, TimeSpan.Zero);
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async Task<AuthResult> AuthenticateWithPrevalidatedTokenAsync(string clientIp, string clientName, DateTimeOffset nowUtc)
    {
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
            await TeardownActiveResourcesInternalAsync().ConfigureAwait(false);

            string sessionId = Guid.NewGuid().ToString("N")[..12];
            string sessionToken = GenerateSecureToken();
            DateTimeOffset expiresAt = nowUtc.AddHours(Math.Max(1, _options.SessionTokenExpirationHours));

            _activeSession = new SessionContext
            {
                SessionId = sessionId,
                SessionToken = sessionToken,
                ClientIp = clientIp,
                ClientName = string.IsNullOrWhiteSpace(clientName) ? "Chromebook-Web" : clientName.Trim(),
                CreatedAtUtc = nowUtc,
                ExpiresAtUtc = expiresAt,
                Width = _options.DefaultWidth,
                Height = _options.DefaultHeight,
                Fps = _options.DefaultFps
            };

            TransitionTo(SessionState.Authorized, $"Session {sessionId} authorized via paired device");
            return new AuthResult(true, sessionId, sessionToken, expiresAt, null, null, TimeSpan.Zero);
        }
        finally
        {
            _mutex.Release();
        }
    }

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

        byte[] expected = Encoding.UTF8.GetBytes(session.SessionToken);
        byte[] actual = Encoding.UTF8.GetBytes(sessionToken.Trim());
        if (expected.Length != actual.Length)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(expected, actual);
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
        await _mutex.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_activeSession is null)
            {
                return;
            }

            if (nowUtc >= _activeSession.ExpiresAtUtc)
            {
                TransitionTo(SessionState.Expired, "Session token TTL reached");
                await TeardownActiveResourcesInternalAsync().ConfigureAwait(false);
                TransitionTo(SessionState.Disconnected, "Cleaned up expired session");
                return;
            }

            if (_currentState == SessionState.Recovering && _activeSession.DisconnectedSinceUtc.HasValue)
            {
                TimeSpan elapsed = nowUtc - _activeSession.DisconnectedSinceUtc.Value;
                if (elapsed > TimeSpan.FromSeconds(_options.DisconnectGracePeriodSeconds))
                {
                    TransitionTo(SessionState.Failed, "Disconnect grace period exceeded");
                    await TeardownActiveResourcesInternalAsync().ConfigureAwait(false);
                    TransitionTo(SessionState.Disconnected, "Cleaned up failed session");
                }
            }
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async Task HandleTransportFailedAsync(long generationId, string reason)
    {
        await _mutex.WaitAsync().ConfigureAwait(false);
        try
        {
            if (generationId != _generationId || _activeSession is null)
            {
                return;
            }

            TransitionTo(SessionState.Failed, reason);
            await TeardownActiveResourcesInternalAsync().ConfigureAwait(false);
            TransitionTo(SessionState.Disconnected, "Cleaned up after transport failure");
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async Task RevokeSessionAsync(string reason)
    {
        await _mutex.WaitAsync().ConfigureAwait(false);
        try
        {
            TransitionTo(SessionState.Revoked, reason);
            await TeardownActiveResourcesInternalAsync().ConfigureAwait(false);
            TransitionTo(SessionState.Disconnected, "Session revoked and resources released");
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async Task EndSessionAsync(string? sessionToken)
    {
        await _mutex.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_activeSession is null)
            {
                return;
            }

            await TeardownActiveResourcesInternalAsync().ConfigureAwait(false);
            TransitionTo(SessionState.Disconnected, "Session ended cleanly");
        }
        finally
        {
            _mutex.Release();
        }
    }

    private async Task TeardownActiveResourcesInternalAsync()
    {
        Interlocked.Increment(ref _generationId);
        _activeSession = null;

        var callback = _activeSessionTeardownCallback;
        _activeSessionTeardownCallback = null;
        if (callback is not null)
        {
            try
            {
                await callback().ConfigureAwait(false);
            }
            catch
            {
                // Garantir limpeza sem propagar falha de socket/peer já fechado
            }
        }
    }

    private void TransitionTo(SessionState nextState, string reason)
    {
        _currentState = nextState;
        OnStateChanged?.Invoke(nextState, reason);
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
        await _mutex.WaitAsync().ConfigureAwait(false);
        try
        {
            await TeardownActiveResourcesInternalAsync().ConfigureAwait(false);
            TransitionTo(SessionState.Disconnected, "SessionManager disposed");
        }
        finally
        {
            _mutex.Release();
            _mutex.Dispose();
        }
    }
}
