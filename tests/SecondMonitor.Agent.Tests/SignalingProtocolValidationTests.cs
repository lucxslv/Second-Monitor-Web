using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SecondMonitor.Agent.Capture;
using SecondMonitor.Agent.Configuration;
using SecondMonitor.Agent.Networking;
using SecondMonitor.Agent.Session;
using Xunit;

namespace SecondMonitor.Agent.Tests;

public class SignalingProtocolValidationTests
{
    private static SignalingWebSocketHandler CreateTestHandler(out PairingPinManager pinManager)
    {
        var options = new AgentOptions();
        pinManager = new PairingPinManager(TimeSpan.FromMinutes(5));
        var rateLimiter = new AuthRateLimiter();
        var sessionManager = new SessionManager(options, pinManager, rateLimiter);
        var iceConfig = new IceServerConfigurationService(options);
        var captureFactory = new CompositeScreenCaptureFactory();
        var metrics = new PerformanceMetricsCollector(options);
        var streamFactory = new FakeVideoStreamSessionFactory();

        return new SignalingWebSocketHandler(
            options,
            sessionManager,
            iceConfig,
            captureFactory,
            metrics,
            streamFactory);
    }

    private sealed class FakeVideoStreamSessionFactory : IVideoStreamSessionFactory
    {
        public IVideoStreamSession CreateSession() => new FakeVideoStreamSession();
    }

    private sealed class FakeVideoStreamSession : IVideoStreamSession
    {
        public event Action<IceCandidateDto>? OnLocalIceCandidate { add { } remove { } }
        public event Action<string>? OnConnectionStateChanged;

        public Task<string> InitializeAndCreateOfferAsync(
            int displayIndex,
            int width,
            int height,
            int fps,
            IReadOnlyList<IceServerDto> iceServers,
            string iceTransportPolicy,
            CancellationToken ct)
        {
            return Task.FromResult("v=0\r\no=- 123 1 IN IP4 127.0.0.1\r\ns=SecondMonitor\r\nt=0 0\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\n");
        }

        public Task ApplyRemoteAnswerAsync(string sdpAnswer, CancellationToken ct)
        {
            OnConnectionStateChanged?.Invoke("connected");
            return Task.CompletedTask;
        }

        public Task AddRemoteIceCandidateAsync(IceCandidateDto candidate, CancellationToken ct) =>
            Task.CompletedTask;

        public Task SetTargetQualityAsync(int bitrateKbps, int fps, CancellationToken ct) =>
            Task.CompletedTask;

        public Task<string> CreateIceRestartOfferAsync(bool forceRelay, CancellationToken ct) =>
            Task.FromResult("v=0\r\no=- 123 2 IN IP4 127.0.0.1\r\ns=SecondMonitor\r\nt=0 0\r\na=ice-options:trickle ice-restart\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\n");

        public void RequestKeyFrame() { }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task SensitiveCommands_WithoutValidSessionToken_ShouldBeRejectedWithUnauthorized()
    {
        var handler = CreateTestHandler(out _);
        var raw = """{"type":"start_session","sessionToken":"invalid-token","displayIndex":0,"width":1280,"height":720,"fps":30}""";

        var response = await handler.ProcessMessageAsync("192.168.1.20", raw, CancellationToken.None);
        Assert.Equal("error", response.Type);
        Assert.Equal("UNAUTHORIZED", response.ErrorCode);
        Assert.True(response.ShouldCloseConnection);
    }

    [Fact]
    public async Task PayloadExceeding64Kb_ShouldBeRejectedImmediately()
    {
        var handler = CreateTestHandler(out _);
        var oversized = new string('A', 65537);

        var response = await handler.ProcessMessageAsync("192.168.1.20", oversized, CancellationToken.None);
        Assert.Equal("error", response.Type);
        Assert.Equal("PAYLOAD_TOO_LARGE", response.ErrorCode);
        Assert.True(response.ShouldCloseConnection);
    }

    [Fact]
    public void IsOriginAllowed_ShouldRejectUntrustedCrossOrigin()
    {
        var handler = CreateTestHandler(out _);
        Assert.True(handler.IsOriginAllowed("http://192.168.1.10:5000", "192.168.1.10:5000"));
        Assert.False(handler.IsOriginAllowed("https://malicious.example.com", "192.168.1.10:5000"));
    }

    [Fact]
    public async Task SevenStepSignalingFlow_ShouldEmitOfferFromAgent_AndDrainEarlyIceCandidatesAfterAnswer()
    {
        var handler = CreateTestHandler(out var pinManager);
        var pin = pinManager.GenerateNewPin(DateTimeOffset.UtcNow);

        // 1 & 2: Auth
        var authRes = await handler.ProcessMessageAsync(
            "192.168.1.20",
            $$"""{"type":"auth_request","pin":"{{pin}}","clientName":"Chromebook"}""",
            CancellationToken.None);
        Assert.Equal("auth_response", authRes.Type);
        Assert.NotNull(authRes.SessionToken);

        // 3 & 4: Start session -> Agent creates Offer
        var startRes = await handler.ProcessMessageAsync(
            "192.168.1.20",
            $$"""{"type":"start_session","sessionToken":"{{authRes.SessionToken}}","displayIndex":0,"width":1280,"height":720,"fps":30}""",
            CancellationToken.None);
        Assert.Equal("webrtc_offer", startRes.Type);
        Assert.Contains("v=0", startRes.Sdp);

        // 6a: Early ICE candidate arrives BEFORE SDP Answer -> queued
        var iceEarlyRes = await handler.ProcessMessageAsync(
            "192.168.1.20",
            $$"""{"type":"ice_candidate","sessionToken":"{{authRes.SessionToken}}","candidate":"candidate:1 1 UDP 2130706431 192.168.1.20 50000 typ host","sdpMid":"0","sdpMLineIndex":0}""",
            CancellationToken.None);
        Assert.Equal("ice_ack", iceEarlyRes.Type);
        Assert.True(iceEarlyRes.Queued);

        // 5: SDP Answer arrives -> applies remote description & drains queued ICE candidates
        var answerRes = await handler.ProcessMessageAsync(
            "192.168.1.20",
            $$"""{"type":"webrtc_answer","sessionToken":"{{authRes.SessionToken}}","sdp":"v=0\r\no=- 0 0 IN IP4 127.0.0.1\r\ns=-\r\nt=0 0\r\n"}""",
            CancellationToken.None);
        Assert.Equal("answer_ack", answerRes.Type);
        Assert.Equal(1, answerRes.DrainedIceCandidatesCount);
    }

    [Fact]
    public async Task ConsoleCommandProcessor_ShouldRotatePin_RevokeSession_AndFormatStatus()
    {
        var options = new AgentOptions();
        var pinManager = new PairingPinManager(TimeSpan.FromMinutes(5));
        var rateLimiter = new AuthRateLimiter();
        var sessionManager = new SessionManager(options, pinManager, rateLimiter);
        var processor = new AgentConsoleCommandProcessor(pinManager, sessionManager);

        string pin1 = pinManager.GenerateNewPin(DateTimeOffset.UtcNow);
        var auth = await sessionManager.AuthenticateAsync("192.168.1.20", pin1, "Chromebook", DateTimeOffset.UtcNow);
        Assert.True(auth.Success);
        Assert.Equal(SessionState.Authorized, sessionManager.CurrentState);

        string pinOutput = await processor.ExecuteCommandAsync('P');
        Assert.Contains("PIN", pinOutput);
        Assert.NotNull(pinManager.GetActivePin(DateTimeOffset.UtcNow));

        string statusOutput = await processor.ExecuteCommandAsync('S');
        Assert.Contains("Authorized", statusOutput);

        string revokeOutput = await processor.ExecuteCommandAsync('R');
        Assert.Contains("Disconnected", revokeOutput);
        Assert.Equal(SessionState.Disconnected, sessionManager.CurrentState);
    }

    [Fact]
    public async Task UnauthenticatedSocketDisconnect_ShouldNotDetachAuthenticatedSessionSocket()
    {
        var handler = CreateTestHandler(out var pinManager);
        string pin = pinManager.GenerateNewPin(DateTimeOffset.UtcNow);

        var authSocket = new FakeTrackingWebSocket();
        var intruderSocket = new FakeTrackingWebSocket();

        var authRes = await handler.ProcessMessageForSocketAsync(
            authSocket,
            "192.168.1.20",
            $$"""{"type":"auth_request","pin":"{{pin}}","clientName":"Chromebook"}""",
            CancellationToken.None);
        Assert.True(authRes.Success);

        // Intruder socket connects, fails auth, and closes
        await handler.ProcessMessageForSocketAsync(
            intruderSocket,
            "192.168.1.99",
            """{"type":"auth_request","pin":"000000","clientName":"Intruder"}""",
            CancellationToken.None);
        handler.NotifySocketClosed(intruderSocket);

        // Authenticated socket must still remain registered as the active session socket
        Assert.True(handler.IsActiveSessionSocket(authSocket));
    }

    [Fact]
    public async Task WebSocketInputCommandAndToggle_InConnectedSession_ShouldProcessInputAndReturnInputAck()
    {
        var options = new AgentOptions();
        var pinManager = new PairingPinManager(TimeSpan.FromMinutes(5));
        var rateLimiter = new AuthRateLimiter();
        var sessionManager = new SessionManager(options, pinManager, rateLimiter);
        var iceConfig = new IceServerConfigurationService(options);
        var captureFactory = new CompositeScreenCaptureFactory();
        var metrics = new PerformanceMetricsCollector(options);
        var streamFactory = new FakeVideoStreamSessionFactory();
        var fakeSender = new FakeSignalingInputSender();
        using var inputChannel = new SecondMonitor.Agent.Input.InputCommandChannel(
            options,
            sessionManager,
            captureFactory.CreateCaptureSource(),
            fakeSender,
            new SecondMonitor.Agent.Input.PressedInputStateTracker());

        var handler = new SignalingWebSocketHandler(
            options,
            sessionManager,
            iceConfig,
            captureFactory,
            metrics,
            streamFactory,
            inputChannel);

        string pin = pinManager.GenerateNewPin(DateTimeOffset.UtcNow);
        var authRes = await handler.ProcessMessageAsync(
            "192.168.1.20",
            $$"""{"type":"auth_request","pin":"{{pin}}","clientName":"Chromebook"}""",
            CancellationToken.None);
        string token = authRes.SessionToken!;

        await handler.ProcessMessageAsync(
            "192.168.1.20",
            $$"""{"type":"start_session","sessionToken":"{{token}}","displayIndex":0,"width":1280,"height":720,"fps":30}""",
            CancellationToken.None);

        // Answer triggers FakeVideoStreamSession -> Connected
        await handler.ProcessMessageAsync(
            "192.168.1.20",
            $$"""{"type":"webrtc_answer","sessionToken":"{{token}}","sdp":"v=0\r\n"}""",
            CancellationToken.None);

        var inputRes = await handler.ProcessMessageAsync(
            "192.168.1.20",
            $$"""{"type":"input_command","sessionToken":"{{token}}","seq":7,"clientTimestampMs":1700000000123,"action":"key_down","code":"KeyA"}""",
            CancellationToken.None);

        Assert.Equal("input_ack", inputRes.Type);
        Assert.True(inputRes.Success);
        Assert.Equal("OK", inputRes.StatusCode);
        Assert.Equal(1700000000123L, inputRes.ClientTimestampMs);
        Assert.Single(fakeSender.Keys);

        // Toggle input to View-Only via WebSocket -> must release held KeyA
        var toggleRes = await handler.ProcessMessageAsync(
            "192.168.1.20",
            $$"""{"type":"input_toggle","sessionToken":"{{token}}","enabled":false}""",
            CancellationToken.None);

        Assert.Equal("input_mode_changed", toggleRes.Type);
        Assert.False(toggleRes.InputEnabled);
        Assert.Equal(2, fakeSender.Keys.Count);
        Assert.False(fakeSender.Keys[1].IsDown);
    }

    [Fact]
    public async Task StartSession_WithUseVirtualDisplayTrue_ShouldAcquireVirtualDisplayAndTargetItForCapture()
    {
        var options = new AgentOptions();
        var pinManager = new PairingPinManager(TimeSpan.FromMinutes(5));
        var rateLimiter = new AuthRateLimiter();
        var sessionManager = new SessionManager(options, pinManager, rateLimiter);
        var iceConfig = new IceServerConfigurationService(options);
        var captureFactory = new CompositeScreenCaptureFactory();
        var metrics = new PerformanceMetricsCollector(options);
        var streamFactory = new CapturingVideoStreamSessionFactory();
        var fakeVddController = new FakeSignalingVirtualDisplayController();

        var handler = new SignalingWebSocketHandler(
            options,
            sessionManager,
            iceConfig,
            captureFactory,
            metrics,
            streamFactory,
            inputCommandChannel: null,
            virtualDisplayController: fakeVddController);

        string pin = pinManager.GenerateNewPin(DateTimeOffset.UtcNow);
        var authRes = await handler.ProcessMessageAsync(
            "192.168.1.20",
            $$"""{"type":"auth_request","pin":"{{pin}}","clientName":"Chromebook"}""",
            CancellationToken.None);

        Assert.True(authRes.VirtualDisplaySupported);
        Assert.Equal("Test IDD Driver", authRes.VirtualDisplayDriverName);

        var startRes = await handler.ProcessMessageAsync(
            "192.168.1.20",
            $$"""{"type":"start_session","sessionToken":"{{authRes.SessionToken}}","displayIndex":0,"useVirtualDisplay":true,"virtualDisplayPlacement":"Left","width":1600,"height":900,"fps":60}""",
            CancellationToken.None);

        Assert.Equal("webrtc_offer", startRes.Type);
        Assert.True(startRes.VirtualDisplayActive);
        Assert.Equal(2, startRes.ActiveDisplayIndex);
        Assert.NotNull(fakeVddController.LastRequest);
        Assert.True(fakeVddController.LastRequest!.UseVirtualDisplay);
        Assert.Equal(SecondMonitor.Agent.VirtualDisplay.VirtualDisplayPlacement.Left, fakeVddController.LastRequest.Placement);
        Assert.Equal(2, streamFactory.LastInitializedDisplayIndex);
        Assert.Equal(2, sessionManager.ActiveSession?.DisplayIndex);

        // Test Above placement
        await handler.ProcessMessageAsync(
            "192.168.1.20",
            $$"""{"type":"start_session","sessionToken":"{{authRes.SessionToken}}","displayIndex":0,"useVirtualDisplay":true,"virtualDisplayPlacement":"Above","width":1920,"height":1080,"fps":60}""",
            CancellationToken.None);
        Assert.Equal(SecondMonitor.Agent.VirtualDisplay.VirtualDisplayPlacement.Above, fakeVddController.LastRequest.Placement);

        // Test Below placement
        await handler.ProcessMessageAsync(
            "192.168.1.20",
            $$"""{"type":"start_session","sessionToken":"{{authRes.SessionToken}}","displayIndex":0,"useVirtualDisplay":true,"virtualDisplayPlacement":"Below","width":1920,"height":1080,"fps":60}""",
            CancellationToken.None);
        Assert.Equal(SecondMonitor.Agent.VirtualDisplay.VirtualDisplayPlacement.Below, fakeVddController.LastRequest.Placement);
    }

    [Fact]
    public async Task ProcessMessageAsync_WhenInvalidPairedTokenSent_ReturnsExplicitUnauthorizedError()
    {
        var options = new AgentOptions();
        var pinManager = new PairingPinManager(TimeSpan.FromMinutes(10));
        var rateLimiter = new AuthRateLimiter();
        var sessionManager = new SessionManager(options, pinManager, rateLimiter);
        var iceConfig = new IceServerConfigurationService(options);
        var captureFactory = new CompositeScreenCaptureFactory();
        var metrics = new PerformanceMetricsCollector(options);
        var streamFactory = new CapturingVideoStreamSessionFactory();
        var pairedStore = new PairedDeviceStore(Path.Combine(Path.GetTempPath(), "test_pair_" + Guid.NewGuid().ToString("N") + ".json"));

        var handler = new SignalingWebSocketHandler(
            options,
            sessionManager,
            iceConfig,
            captureFactory,
            metrics,
            streamFactory,
            pairedDeviceStore: pairedStore);

        var authRes = await handler.ProcessMessageAsync(
            "192.168.1.50",
            """{"type":"auth_request","pairedToken":"invalid_or_revoked_token","clientName":"Chromebook"}""",
            CancellationToken.None);

        Assert.Equal("auth_response", authRes.Type);
        Assert.False(authRes.Success);
        Assert.Equal("UNAUTHORIZED", authRes.ErrorCode);
    }

    [Fact]
    public async Task ProcessMessageAsync_WhenValidPairedTokenSent_DoesNotReRegisterNewToken()
    {
        var options = new AgentOptions();
        var pinManager = new PairingPinManager(TimeSpan.FromMinutes(10));
        var rateLimiter = new AuthRateLimiter();
        var sessionManager = new SessionManager(options, pinManager, rateLimiter);
        var iceConfig = new IceServerConfigurationService(options);
        var captureFactory = new CompositeScreenCaptureFactory();
        var metrics = new PerformanceMetricsCollector(options);
        var streamFactory = new CapturingVideoStreamSessionFactory();
        var pairedStore = new PairedDeviceStore(Path.Combine(Path.GetTempPath(), "test_pair_" + Guid.NewGuid().ToString("N") + ".json"));
        string validToken = await pairedStore.RegisterDeviceAsync("Chromebook Original");

        var handler = new SignalingWebSocketHandler(
            options,
            sessionManager,
            iceConfig,
            captureFactory,
            metrics,
            streamFactory,
            pairedDeviceStore: pairedStore);

        var authRes = await handler.ProcessMessageAsync(
            "192.168.1.50",
            $$"""{"type":"auth_request","pairedToken":"{{validToken}}","rememberDevice":true,"clientName":"Chromebook Original"}""",
            CancellationToken.None);

        Assert.Equal("auth_response", authRes.Type);
        Assert.True(authRes.Success);
        Assert.Null(authRes.PairedToken);
        var devices = await pairedStore.ListDevicesAsync();
        Assert.Single(devices);
    }

    private sealed class CapturingVideoStreamSessionFactory : IVideoStreamSessionFactory
    {
        public int? LastInitializedDisplayIndex { get; private set; }
        public List<bool> AudioEnabledCalls { get; } = new();
        public List<int> TargetFpsCalls { get; } = new();

        public IVideoStreamSession CreateSession() => new CapturingVideoStreamSession(this);

        private sealed class CapturingVideoStreamSession(CapturingVideoStreamSessionFactory parent) : IVideoStreamSession
        {
            public event Action<IceCandidateDto>? OnLocalIceCandidate { add { } remove { } }
            public event Action<string>? OnConnectionStateChanged { add { } remove { } }

            public Task<string> InitializeAndCreateOfferAsync(
                int displayIndex,
                int width,
                int height,
                int fps,
                IReadOnlyList<IceServerDto> iceServers,
                string iceTransportPolicy,
                CancellationToken ct)
            {
                parent.LastInitializedDisplayIndex = displayIndex;
                return Task.FromResult("v=0\r\n");
            }

            public Task ApplyRemoteAnswerAsync(string sdpAnswer, CancellationToken ct) => Task.CompletedTask;
            public Task AddRemoteIceCandidateAsync(IceCandidateDto candidate, CancellationToken ct) => Task.CompletedTask;
            public Task SetTargetQualityAsync(int bitrateKbps, int fps, CancellationToken ct)
            {
                parent.TargetFpsCalls.Add(fps);
                return Task.CompletedTask;
            }
            public Task<string> CreateIceRestartOfferAsync(bool forceRelay, CancellationToken ct) => Task.FromResult("v=0\r\n");
            public void RequestKeyFrame() { }
            public void SetAudioEnabled(bool enabled) => parent.AudioEnabledCalls.Add(enabled);
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task Audio_StartSessionAndSetAudio_ReachTheStreamSession()
    {
        var options = new AgentOptions();
        var pinManager = new PairingPinManager(TimeSpan.FromMinutes(5));
        var sessionManager = new SessionManager(options, pinManager, new AuthRateLimiter());
        var streamFactory = new CapturingVideoStreamSessionFactory();
        var handler = new SignalingWebSocketHandler(
            options,
            sessionManager,
            new IceServerConfigurationService(options),
            new CompositeScreenCaptureFactory(),
            new PerformanceMetricsCollector(options),
            streamFactory);

        var pin = pinManager.GenerateNewPin(DateTimeOffset.UtcNow);
        var auth = await handler.ProcessMessageAsync(
            "192.168.1.20",
            $$"""{"type":"auth_request","pin":"{{pin}}","clientName":"Chromebook"}""",
            CancellationToken.None);
        string token = auth.SessionToken!;

        var start = await handler.ProcessMessageAsync(
            "192.168.1.20",
            $$"""{"type":"start_session","sessionToken":"{{token}}","displayIndex":0,"width":1280,"height":720,"fps":30,"audioEnabled":false}""",
            CancellationToken.None);
        Assert.Equal("webrtc_offer", start.Type);
        Assert.Equal(new[] { false }, streamFactory.AudioEnabledCalls);

        var on = await handler.ProcessMessageAsync(
            "192.168.1.20",
            $$"""{"type":"set_audio","sessionToken":"{{token}}","enabled":true}""",
            CancellationToken.None);
        Assert.Equal("audio_state", on.Type);
        Assert.True(on.AudioEnabled);
        Assert.Equal(new[] { false, true }, streamFactory.AudioEnabledCalls);

        var invalid = await handler.ProcessMessageAsync(
            "192.168.1.20",
            $$"""{"type":"set_audio","sessionToken":"{{token}}","enabled":"sim"}""",
            CancellationToken.None);
        Assert.Equal("INVALID_AUDIO_STATE", invalid.ErrorCode);
        Assert.False(invalid.ShouldCloseConnection);
        Assert.Equal(2, streamFactory.AudioEnabledCalls.Count);
    }

    [Fact]
    public async Task PcMonitorTurnedOff_RestoresTheFpsAndTellsTheClient()
    {
        var options = new AgentOptions();
        var pinManager = new PairingPinManager(TimeSpan.FromMinutes(5));
        var streamFactory = new CapturingVideoStreamSessionFactory();
        var virtualDisplay = new FakeSignalingVirtualDisplayController();
        var quality = new SecondMonitor.Agent.Streaming.AdaptiveQualityController();
        var handler = new SignalingWebSocketHandler(
            options,
            new SessionManager(options, pinManager, new AuthRateLimiter()),
            new IceServerConfigurationService(options),
            new CompositeScreenCaptureFactory(),
            new PerformanceMetricsCollector(options),
            streamFactory,
            virtualDisplayController: virtualDisplay,
            adaptiveQualityController: quality);
        var socket = new FakeTrackingWebSocket();
        string pin = pinManager.GenerateNewPin(DateTimeOffset.UtcNow);
        var auth = await handler.ProcessMessageForSocketAsync(
            socket, "192.168.1.20", $$"""{"type":"auth_request","pin":"{{pin}}","clientName":"Chromebook"}""", CancellationToken.None);
        await handler.ProcessMessageForSocketAsync(
            socket, "192.168.1.20", $$"""{"type":"start_session","sessionToken":"{{auth.SessionToken}}","displayIndex":0,"width":1280,"height":720,"fps":60}""", CancellationToken.None);

        await handler.CheckPcMonitorAsync(CancellationToken.None);
        Assert.Empty(socket.Sent);

        // A captura lenta do monitor anterior baixou o teto de fps.
        for (int i = 1; i <= 12; i++)
        {
            quality.ProcessMetricsSample(new SecondMonitor.Agent.Streaming.ClientMetricsSample(
                RttMs: 5, JitterMs: 3, PacketsLost: 0, PacketsReceived: i * 500, FramesDecoded: i * 50, FramesDropped: 0,
                RenderedFps: 11, AvgDecodeTimeMs: 2, ServerFrameTimeMs: 40, ServerBusyRatio: 0.95));
        }
        Assert.True(quality.EffectiveFps < 60);

        // Sem monitor virtual para cobrir, nada melhorou: só avisa.
        streamFactory.TargetFpsCalls.Clear();
        virtualDisplay.NextPcMonitorChange = SecondMonitor.Agent.VirtualDisplay.PcMonitorChange.NotCovered;
        await handler.CheckPcMonitorAsync(CancellationToken.None);
        Assert.Empty(streamFactory.TargetFpsCalls);

        virtualDisplay.NextPcMonitorChange = SecondMonitor.Agent.VirtualDisplay.PcMonitorChange.Covered;
        await handler.CheckPcMonitorAsync(CancellationToken.None);
        Assert.Equal([60], streamFactory.TargetFpsCalls);

        Assert.Equal(
            ["""{"type":"pc_monitor","state":"not_covered"}""", """{"type":"pc_monitor","state":"covered"}"""],
            socket.Sent);
    }

    private sealed class FakeSignalingVirtualDisplayController : SecondMonitor.Agent.VirtualDisplay.IVirtualDisplayController
    {
        public bool IsVirtualDisplayActive { get; private set; }
        public int? ActiveVirtualDisplayIndex { get; private set; }
        public SecondMonitor.Agent.VirtualDisplay.VirtualDisplaySessionRequest? LastRequest { get; private set; }
        public SecondMonitor.Agent.VirtualDisplay.PcMonitorChange NextPcMonitorChange { get; set; }

        public Task<SecondMonitor.Agent.VirtualDisplay.PcMonitorChange> CheckPcMonitorAsync(CancellationToken ct = default) =>
            Task.FromResult(NextPcMonitorChange);

        public SecondMonitor.Agent.VirtualDisplay.VirtualDisplayDriverStatus GetDriverStatus() =>
            new(true, "Test IDD Driver", "Ready");

        public Task<SecondMonitor.Agent.VirtualDisplay.VirtualDisplayActivationResult> AcquireForSessionAsync(
            SecondMonitor.Agent.VirtualDisplay.VirtualDisplaySessionRequest request,
            CancellationToken ct)
        {
            LastRequest = request;
            IsVirtualDisplayActive = request.UseVirtualDisplay;
            ActiveVirtualDisplayIndex = request.UseVirtualDisplay ? 2 : null;
            return Task.FromResult(new SecondMonitor.Agent.VirtualDisplay.VirtualDisplayActivationResult(
                IsVirtualDisplayActive: request.UseVirtualDisplay,
                TargetDisplayIndex: request.UseVirtualDisplay ? 2 : request.FallbackDisplayIndex,
                DriverName: "Test IDD Driver",
                StatusMessage: "Virtual display #2 active",
                VirtualDisplayInfo: new DisplayInfo(2, @"\\.\DISPLAY3", request.Width, request.Height, -request.Width, 0, false)));
        }

        public Task ReleaseActiveVirtualDisplayAsync(CancellationToken ct = default)
        {
            IsVirtualDisplayActive = false;
            ActiveVirtualDisplayIndex = null;
            return Task.CompletedTask;
        }

        public Task TickWatchdogAsync(CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeSignalingInputSender : SecondMonitor.Agent.Input.ILowLevelInputSender
    {
        public List<(ushort Vk, bool IsExtended, bool IsDown)> Keys { get; } = [];
        public SecondMonitor.Agent.Input.VirtualDesktopBounds GetVirtualDesktopBounds() => new(0, 0, 1920, 1080);
        public void SendMouseMove(int absoluteVirtualX, int absoluteVirtualY) { }
        public void SendMouseButton(SecondMonitor.Agent.Input.MouseButton button, bool isDown) { }
        public void SendMouseWheel(int deltaX, int deltaY) { }
        public void SendKey(ushort virtualKey, bool isExtended, bool isDown) => Keys.Add((virtualKey, isExtended, isDown));
    }

    private sealed class FakeTrackingWebSocket : System.Net.WebSockets.WebSocket
    {
        public List<string> Sent { get; } = [];
        public override System.Net.WebSockets.WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override System.Net.WebSockets.WebSocketState State => System.Net.WebSockets.WebSocketState.Open;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public override Task CloseAsync(System.Net.WebSockets.WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(System.Net.WebSockets.WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Dispose() { }
        public override Task<System.Net.WebSockets.WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public override Task SendAsync(ArraySegment<byte> buffer, System.Net.WebSockets.WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            Sent.Add(System.Text.Encoding.UTF8.GetString(buffer));
            return Task.CompletedTask;
        }
    }
}
