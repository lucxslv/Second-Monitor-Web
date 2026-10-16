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
}
