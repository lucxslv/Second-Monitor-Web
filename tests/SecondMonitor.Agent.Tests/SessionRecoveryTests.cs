using SecondMonitor.Agent.Capture;
using SecondMonitor.Agent.Configuration;
using SecondMonitor.Agent.Networking;
using SecondMonitor.Agent.Session;
using SecondMonitor.Agent.VirtualDisplay;
using Xunit;

namespace SecondMonitor.Agent.Tests;

/// <summary>
/// Uma queda da transmissão não encerra o acesso: o cliente retoma com o mesmo
/// token. Antes, qualquer queda de ~10 s virava "digite um novo PIN".
/// </summary>
public sealed class SessionRecoveryTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    // ---------- SessionManager ----------

    [Fact]
    public async Task GracePeriodExceeded_SuspendsTheSession_AndTheOwnerResumesWithTheSameToken()
    {
        var (sessions, _, token) = await ConnectedSessionAsync();
        await sessions.HandleTransportDisconnectedAsync(sessions.GenerationId, Now);
        await sessions.EvaluateRecoveryDeadlineAsync(Now.AddSeconds(9));

        Assert.Equal(SessionState.Disconnected, sessions.CurrentState);
        Assert.False(sessions.ValidateToken(token, Now));
        Assert.Equal(SessionTokenStatus.Suspended, sessions.GetTokenStatus(token, Now));

        Assert.Equal(SessionTokenStatus.Active, await sessions.TryResumeAsync(token, Now.AddSeconds(20)));
        Assert.Equal(SessionState.Authorized, sessions.CurrentState);
        Assert.False(sessions.IsCaptureAllowed); // só volta a capturar com start_session
        await sessions.BeginNegotiationAsync(token, 0, 1280, 720, 30, Now.AddSeconds(21));
        Assert.Equal(SessionState.Negotiating, sessions.CurrentState);
    }

    [Fact]
    public async Task TransportFailure_SuspendsTheSession()
    {
        var (sessions, _, token) = await ConnectedSessionAsync();
        await sessions.HandleTransportFailedAsync(sessions.GenerationId, "failed");
        Assert.Equal(SessionTokenStatus.Suspended, sessions.GetTokenStatus(token, Now));
    }

    [Fact]
    public async Task ResumingALiveSession_DoesNotDisturbIt()
    {
        var (sessions, _, token) = await ConnectedSessionAsync();
        long generation = sessions.GenerationId;

        Assert.Equal(SessionTokenStatus.Active, await sessions.TryResumeAsync(token, Now));
        Assert.Equal(SessionState.Connected, sessions.CurrentState);
        Assert.Equal(generation, sessions.GenerationId);
    }

    [Fact]
    public async Task RevokedOrEndedSessions_CannotBeResumed()
    {
        var (revoked, _, revokedToken) = await ConnectedSessionAsync();
        await revoked.HandleTransportFailedAsync(revoked.GenerationId, "failed");
        await revoked.RevokeSessionAsync("painel");
        Assert.Equal(SessionTokenStatus.Unknown, await revoked.TryResumeAsync(revokedToken, Now));
        Assert.Equal(SessionState.Disconnected, revoked.CurrentState);

        var (ended, _, endedToken) = await ConnectedSessionAsync();
        await ended.EndSessionAsync(endedToken);
        Assert.Equal(SessionTokenStatus.Unknown, await ended.TryResumeAsync(endedToken, Now));
    }

    [Fact]
    public async Task RevokingFromThePc_ErasesTheKeys_BeforeTheClientCanReconnect()
    {
        string file = Path.Combine(Path.GetTempPath(), $"sm-{Guid.NewGuid():N}.json");
        try
        {
            var (sessions, _, _) = await ConnectedSessionAsync();
            var store = new PairedDeviceStore(file);
            string key = await store.RegisterDeviceAsync("Chromebook");
            bool? keyWorkedWhenTheClientFoundOut = null;
            sessions.OnStateChanged += (state, _) =>
            {
                if (state == SessionState.Revoked)
                {
                    keyWorkedWhenTheClientFoundOut = Task.Run(() => store.ValidateDeviceTokenAsync(key)).GetAwaiter().GetResult();
                }
            };

            await new AgentConsoleCommandProcessor(new PairingPinManager(TimeSpan.FromMinutes(5)), sessions, pairedDeviceStore: store)
                .ExecuteCommandAsync('R');

            Assert.False(keyWorkedWhenTheClientFoundOut);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task TheReplacedClient_IsToldSo_EvenIfItsSessionHadAlreadyDropped()
    {
        var (sessions, _, first) = await ConnectedSessionAsync();
        await sessions.HandleTransportFailedAsync(sessions.GenerationId, "failed");
        var second = await sessions.AuthenticateWithPrevalidatedTokenAsync("192.168.1.11", "outro", Now);

        Assert.Equal(SessionTokenStatus.Replaced, await sessions.TryResumeAsync(first, Now));
        Assert.Equal(SessionTokenStatus.Active, sessions.GetTokenStatus(second.SessionToken, Now));
        Assert.Equal(SessionTokenStatus.Unknown, sessions.GetTokenStatus("qualquer-coisa", Now));
    }

    [Fact]
    public async Task EveryReplacedClient_IsToldSo_NotOnlyTheLastOne()
    {
        var (sessions, _, first) = await ConnectedSessionAsync();
        string second = await TakeOverAsync(sessions, "192.168.1.11");
        string third = await TakeOverAsync(sessions, "192.168.1.12");

        Assert.Equal(SessionTokenStatus.Replaced, await sessions.TryResumeAsync(first, Now));
        Assert.Equal(SessionTokenStatus.Replaced, await sessions.TryResumeAsync(second, Now));
        Assert.True(sessions.ValidateToken(third, Now));
    }

    [Fact]
    public async Task ReplacedClients_AreForgotten_AfterTheTokenLifetime_AndWhenRevoked()
    {
        var (sessions, _, first) = await ConnectedSessionAsync();
        string second = await TakeOverAsync(sessions, "192.168.1.11", Now.AddHours(1));
        await TakeOverAsync(sessions, "192.168.1.12", Now.AddHours(2));

        Assert.Equal(SessionTokenStatus.Replaced, sessions.GetTokenStatus(first, Now.AddHours(8.9)));
        Assert.Equal(SessionTokenStatus.Unknown, sessions.GetTokenStatus(first, Now.AddHours(9)));
        Assert.Equal(SessionTokenStatus.Replaced, sessions.GetTokenStatus(second, Now.AddHours(9)));

        await sessions.RevokeSessionAsync("painel");
        Assert.Equal(SessionTokenStatus.Unknown, sessions.GetTokenStatus(second, Now.AddHours(9)));
    }

    [Fact]
    public async Task ReplacedClients_AreRememberedUpToALimit_TheOldestGoesFirst()
    {
        var (sessions, _, first) = await ConnectedSessionAsync();
        string second = await TakeOverAsync(sessions, "192.168.1.11");
        for (int i = 1; i < SessionManager.MaxReplacedTokens; i++)
        {
            await TakeOverAsync(sessions, "192.168.1.11");
        }

        Assert.Equal(SessionTokenStatus.Replaced, sessions.GetTokenStatus(first, Now));
        await TakeOverAsync(sessions, "192.168.1.11");
        Assert.Equal(SessionTokenStatus.Unknown, sessions.GetTokenStatus(first, Now));
        Assert.Equal(SessionTokenStatus.Replaced, sessions.GetTokenStatus(second, Now));
    }

    [Fact]
    public async Task ConnectedSession_NeverExpires_ButAnIdleTokenDoes()
    {
        var (sessions, _, token) = await ConnectedSessionAsync();
        for (int hour = 1; hour <= 30; hour++)
        {
            await sessions.EvaluateRecoveryDeadlineAsync(Now.AddHours(hour));
        }

        Assert.Equal(SessionState.Connected, sessions.CurrentState);
        Assert.True(sessions.ValidateToken(token, Now.AddHours(30)));

        await sessions.HandleTransportFailedAsync(sessions.GenerationId, "failed");
        Assert.Equal(SessionTokenStatus.Suspended, sessions.GetTokenStatus(token, Now.AddHours(37)));
        Assert.Equal(SessionTokenStatus.Unknown, sessions.GetTokenStatus(token, Now.AddHours(39)));

        var idle = await sessions.AuthenticateWithPrevalidatedTokenAsync("192.168.1.10", "teste", Now);
        await sessions.EvaluateRecoveryDeadlineAsync(Now.AddHours(9));
        Assert.Equal(SessionTokenStatus.Unknown, sessions.GetTokenStatus(idle.SessionToken, Now.AddHours(9)));
        Assert.Equal(SessionState.Disconnected, sessions.CurrentState);
    }

    [Fact]
    public async Task WrongPinFromAnotherDevice_DoesNotDropTheRunningSession()
    {
        var (sessions, _, token) = await ConnectedSessionAsync();
        var states = new List<SessionState>();
        sessions.OnStateChanged += (state, _) => states.Add(state);

        var attempt = await sessions.AuthenticateAsync("192.168.1.99", "000000", "intruso", Now);

        Assert.False(attempt.Success);
        Assert.Empty(states);
        Assert.Equal(SessionState.Connected, sessions.CurrentState);
        Assert.True(sessions.IsCaptureAllowed);
        Assert.True(sessions.ValidateToken(token, Now));
    }

    [Fact]
    public async Task AFailingStateListener_DoesNotStopTheOthersNorTheCleanup()
    {
        var (sessions, _, _) = await ConnectedSessionAsync();
        bool cleaned = false;
        var seen = new List<SessionState>();
        sessions.RegisterTeardownCallback(() => { cleaned = true; return Task.CompletedTask; });
        sessions.OnStateChanged += (_, _) => throw new InvalidOperationException("driver");
        sessions.OnStateChanged += (state, _) => seen.Add(state);

        await sessions.HandleTransportFailedAsync(sessions.GenerationId, "failed");

        Assert.True(cleaned);
        Assert.Equal([SessionState.Failed, SessionState.Disconnected], seen);
    }

    // ---------- protocolo ----------

    [Fact]
    public async Task Protocol_AfterAFailure_TheClientIsAskedToResume_AndStreamsAgain()
    {
        var (sessions, handler, token) = await ConnectedSessionAsync();
        await sessions.HandleTransportFailedAsync(sessions.GenerationId, "failed");

        var lost = await SendAsync(handler, "client_metrics", token);
        Assert.Equal("SESSION_SUSPENDED", lost.ErrorCode);
        Assert.False(lost.ShouldCloseConnection);

        var resumed = await SendAsync(handler, "resume_session", token);
        Assert.Equal("session_resumed", resumed.Type);
        Assert.Equal("Authorized", resumed.State);
        Assert.Equal(token, resumed.SessionToken);
        Assert.NotNull(resumed.Displays);
        Assert.NotNull(resumed.IceServers);

        Assert.Equal("webrtc_offer", (await SendAsync(handler, "start_session", token)).Type);
    }

    [Fact]
    public async Task RepeatedKeyframeRequests_DoNotRestartAHealthyConnection()
    {
        var factory = new FakeStreamFactory();
        var (_, handler, token) = await ConnectedSessionAsync(factory);
        for (int i = 0; i < 6; i++)
        {
            Assert.Equal("keyframe_ack", (await SendAsync(handler, "request_keyframe", token)).Type);
        }

        Assert.Equal(6, factory.Last!.KeyFrames);
        Assert.Equal(0, factory.Last.IceRestarts);
    }

    [Fact]
    public async Task Protocol_ResumeSaysWhyItWasRefused()
    {
        var (sessions, handler, token) = await ConnectedSessionAsync();

        await sessions.AuthenticateWithPrevalidatedTokenAsync("192.168.1.11", "outro", Now);
        Assert.Equal("SESSION_REPLACED", (await SendAsync(handler, "resume_session", token)).ErrorCode);
        Assert.Equal("SESSION_REPLACED", (await SendAsync(handler, "client_metrics", token)).ErrorCode);

        // Ninguém transmitindo: quem tem uma chave salva pode entrar com ela.
        var unknown = await SendAsync(handler, "resume_session", "de-antes-do-agente-reiniciar");
        Assert.Equal("UNAUTHORIZED", unknown.ErrorCode);
        Assert.False(unknown.ShouldCloseConnection); // o cliente se autentica pela mesma conexão
    }

    [Fact]
    public async Task Protocol_ASleepingDevice_DoesNotTakeTheStream_AfterTheOtherOneReloadsThePage()
    {
        var (sessions, handler, sleeping) = await ConnectedSessionAsync();
        await TakeOverAsync(sessions, "192.168.1.11");
        string reloaded = await TakeOverAsync(sessions, "192.168.1.11"); // F5: entra de novo com a chave salva

        // UNAUTHORIZED aqui faz a página entrar com a chave e derrubar quem está em uso.
        Assert.Equal("SESSION_REPLACED", (await SendAsync(handler, "resume_session", sleeping)).ErrorCode);
        Assert.Equal("webrtc_offer", (await SendAsync(handler, "start_session", reloaded)).Type);
    }

    [Fact]
    public async Task Protocol_AfterTheAgentRestarts_ASleepingDevice_DoesNotTakeTheStreamInUse()
    {
        // Agente recém-iniciado: não conhece nenhum token de antes, mas outro
        // aparelho já voltou com a chave salva e está transmitindo.
        var factory = new FakeStreamFactory();
        var (sessions, handler, inUse) = await ConnectedSessionAsync(factory);

        Assert.Equal("SESSION_REPLACED", (await SendAsync(handler, "resume_session", "de-antes-do-agente-reiniciar")).ErrorCode);

        Assert.Equal(SessionState.Connected, sessions.CurrentState);
        Assert.True(sessions.ValidateToken(inUse, Now));
        Assert.Equal(1, factory.Alive);
    }

    [Fact]
    public async Task Protocol_EndingASuspendedSession_ForgetsIt()
    {
        var (sessions, handler, token) = await ConnectedSessionAsync();
        await sessions.HandleTransportFailedAsync(sessions.GenerationId, "failed");

        Assert.Equal("session_ended", (await SendAsync(handler, "session_end", token)).Type);
        Assert.Equal("UNAUTHORIZED", (await SendAsync(handler, "resume_session", token)).ErrorCode);
    }

    [Fact]
    public async Task StreamFailingInTheMiddleOfAStart_DoesNotDeadlock()
    {
        // A limpeza da queda espera a troca de stream, e a troca espera o mutex
        // da sessão: com a limpeza dentro do mutex, os dois paravam para sempre.
        var display = new GatedDisplayController();
        var (sessions, handler, token) = await ConnectedSessionAsync(display: display);
        display.Close();

        var start = SendAsync(handler, "start_session", token);
        await display.Waiting.WaitAsync(TimeSpan.FromSeconds(5)); // já segura a troca de stream
        var failure = sessions.HandleTransportFailedAsync(sessions.GenerationId, "failed");
        display.Open();

        await failure.WaitAsync(TimeSpan.FromSeconds(5));
        var refused = await start.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("SESSION_SUSPENDED", refused.ErrorCode);

        await SendAsync(handler, "resume_session", token);
        Assert.Equal("webrtc_offer", (await SendAsync(handler, "start_session", token)).Type);
    }

    [Fact]
    public async Task ManyFailuresAndRestartsAtOnce_LeaveNoStreamBehind()
    {
        var factory = new FakeStreamFactory { DisposeDelayMs = 2 };
        var (sessions, handler, token) = await ConnectedSessionAsync(factory);

        for (int i = 0; i < 40; i++)
        {
            await Task.WhenAll(
                Task.Run(() => sessions.HandleTransportFailedAsync(sessions.GenerationId, "failed")),
                Task.Run(async () =>
                {
                    await SendAsync(handler, "resume_session", token);
                    await SendAsync(handler, "start_session", token);
                })).WaitAsync(TimeSpan.FromSeconds(10));
        }

        await SendAsync(handler, "resume_session", token);
        Assert.Equal("webrtc_offer", (await SendAsync(handler, "start_session", token)).Type);
        Assert.Equal(1, factory.Alive);
    }

    [Fact]
    public async Task LateCloseOfTheOldStream_DoesNotTouchTheNewOne()
    {
        var factory = new FakeStreamFactory();
        var (sessions, handler, token) = await ConnectedSessionAsync(factory);
        var old = factory.Last!;
        Assert.Equal("webrtc_offer", (await SendAsync(handler, "start_session", token)).Type);
        factory.Last!.Raise("connected");
        Assert.Equal(SessionState.Connected, sessions.CurrentState);

        old.Raise("closed");
        old.Raise("disconnected");

        Assert.Equal(SessionState.Connected, sessions.CurrentState);
        Assert.Equal(1, factory.Alive);
    }

    [Fact]
    public async Task StreamThatFailsToStart_IsDisposed()
    {
        var factory = new FakeStreamFactory();
        var (_, handler, token) = await ConnectedSessionAsync(factory);
        factory.FailToStart = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(handler, "start_session", token));

        Assert.Equal(0, factory.Alive);
    }

    // ---------- aparelhos pareados ----------

    [Fact]
    public async Task PairedKey_IsStillAccepted_WhileAnotherProgramHoldsTheFile()
    {
        string path = Path.Combine(Path.GetTempPath(), $"pareados-{Guid.NewGuid():N}.json");
        try
        {
            string token = await new PairedDeviceStore(path).RegisterDeviceAsync("Chromebook");
            var afterRestart = new PairedDeviceStore(path);
            using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var validation = afterRestart.ValidateDeviceTokenAsync(token);
                await Task.Delay(150);
                locked.Close();
                Assert.True(await validation);
            }

            // Aberto para leitura sem permitir troca: não dá para gravar o último uso.
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.True(await afterRestart.ValidateDeviceTokenAsync(token));
            }
        }
        finally
        {
            foreach (string file in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(path) + "*"))
            {
                File.Delete(file);
            }
        }
    }

    // ---------- registro ----------

    [Fact]
    public void EventLog_KeepsTheReasonOnDisk_AndNeverThrows()
    {
        string directory = Directory.CreateTempSubdirectory("sessoes-").FullName;
        try
        {
            new SessionEventLog(directory).Write("[session] Failed: motivo");
            Assert.Contains("[session] Failed: motivo", File.ReadAllText(Path.Combine(directory, SessionEventLog.FileName)));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }

        new SessionEventLog(directory).Write("pasta que não existe mais");
        new SessionEventLog(null).Write("sem pasta");
    }

    // ---------- apoio ----------

    private static async Task<(SessionManager Sessions, SignalingWebSocketHandler Handler, string Token)> ConnectedSessionAsync(
        FakeStreamFactory? factory = null, IVirtualDisplayController? display = null)
    {
        var options = new AgentOptions { MetricsLogDirectory = "" };
        var sessions = new SessionManager(options, new PairingPinManager(TimeSpan.FromMinutes(5)), new AuthRateLimiter());
        factory ??= new FakeStreamFactory();
        var handler = new SignalingWebSocketHandler(
            options, sessions, new IceServerConfigurationService(options), new CompositeScreenCaptureFactory(),
            new PerformanceMetricsCollector(options), factory, virtualDisplayController: display);
        var auth = await sessions.AuthenticateWithPrevalidatedTokenAsync("192.168.1.10", "teste", Now);
        Assert.Equal("webrtc_offer", (await SendAsync(handler, "start_session", auth.SessionToken!)).Type);
        factory.Last!.Raise("connected");
        Assert.Equal(SessionState.Connected, sessions.CurrentState);
        return (sessions, handler, auth.SessionToken!);
    }

    /// <summary>Um aparelho entra com a chave salva e assume o lugar de quem estava.</summary>
    private static async Task<string> TakeOverAsync(SessionManager sessions, string clientIp, DateTimeOffset? at = null) =>
        (await sessions.AuthenticateWithPrevalidatedTokenAsync(clientIp, "outro", at ?? Now)).SessionToken!;

    private static Task<SignalingResponseEnvelope> SendAsync(SignalingWebSocketHandler handler, string type, string token) =>
        handler.ProcessMessageAsync(
            "192.168.1.10",
            $$"""{"type":"{{type}}","sessionToken":"{{token}}","displayIndex":0,"width":1280,"height":720,"fps":30}""",
            CancellationToken.None);

    /// <summary>Sem monitor virtual; fechado, segura o start_session no meio.</summary>
    private sealed class GatedDisplayController : IVirtualDisplayController
    {
        private readonly TaskCompletionSource _waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource? _gate;

        public Task Waiting => _waiting.Task;
        public bool IsVirtualDisplayActive => false;
        public int? ActiveVirtualDisplayIndex => null;

        public void Close() => _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Open()
        {
            _gate?.SetResult();
            _gate = null;
        }

        public VirtualDisplayDriverStatus GetDriverStatus() => new(false, "teste", "");

        public async Task<VirtualDisplayActivationResult> AcquireForSessionAsync(VirtualDisplaySessionRequest request, CancellationToken ct)
        {
            if (_gate is { } gate)
            {
                _waiting.TrySetResult();
                await gate.Task;
            }

            return new VirtualDisplayActivationResult(false, request.FallbackDisplayIndex, "teste", "", null);
        }

        public Task ReleaseActiveVirtualDisplayAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task TickWatchdogAsync(CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeStreamFactory : IVideoStreamSessionFactory
    {
        private int _alive;

        public FakeStream? Last { get; private set; }
        public bool FailToStart { get; set; }
        public int DisposeDelayMs { get; init; }
        public int Alive => Volatile.Read(ref _alive);

        public IVideoStreamSession CreateSession()
        {
            Interlocked.Increment(ref _alive);
            return Last = new FakeStream(this);
        }

        public sealed class FakeStream(FakeStreamFactory owner) : IVideoStreamSession
        {
            private int _disposed;

            public event Action<IceCandidateDto>? OnLocalIceCandidate { add { } remove { } }
            public event Action<string>? OnConnectionStateChanged;

            public void Raise(string state) => OnConnectionStateChanged?.Invoke(state);

            public Task<string> InitializeAndCreateOfferAsync(
                int displayIndex, int width, int height, int fps,
                IReadOnlyList<IceServerDto> iceServers, string iceTransportPolicy, CancellationToken ct) =>
                owner.FailToStart
                    ? Task.FromException<string>(new InvalidOperationException("captura indisponível"))
                    : Task.FromResult("v=0\r\n");

            public Task ApplyRemoteAnswerAsync(string sdpAnswer, CancellationToken ct) => Task.CompletedTask;
            public Task AddRemoteIceCandidateAsync(IceCandidateDto candidate, CancellationToken ct) => Task.CompletedTask;
            public Task SetTargetQualityAsync(int bitrateKbps, int fps, CancellationToken ct) => Task.CompletedTask;
            public int KeyFrames { get; private set; }
            public int IceRestarts { get; private set; }
            public void RequestKeyFrame() => KeyFrames++;

            public Task<string> CreateIceRestartOfferAsync(bool forceRelay, CancellationToken ct)
            {
                IceRestarts++;
                return Task.FromResult("v=0\r\n");
            }

            public async ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    Interlocked.Decrement(ref owner._alive);
                    await Task.Delay(owner.DisposeDelayMs);
                }
            }
        }
    }
}
