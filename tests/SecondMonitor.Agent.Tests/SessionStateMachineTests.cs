using System;
using System.Threading.Tasks;
using SecondMonitor.Agent.Configuration;
using SecondMonitor.Agent.Session;
using Xunit;

namespace SecondMonitor.Agent.Tests;

public class SessionStateMachineTests
{
    [Fact]
    public async Task FullLifecycle_ShouldTransitionThroughExpectedStates_AndRespectCaptureIdleRule()
    {
        var options = new AgentOptions { DisconnectGracePeriodSeconds = 8 };
        var pinManager = new PairingPinManager(TimeSpan.FromMinutes(5));
        var rateLimiter = new AuthRateLimiter();
        var manager = new SessionManager(options, pinManager, rateLimiter);

        var now = DateTimeOffset.UtcNow;
        var pin = pinManager.GenerateNewPin(now);

        Assert.Equal(SessionState.Disconnected, manager.CurrentState);
        Assert.False(manager.IsCaptureAllowed);

        var auth = await manager.AuthenticateAsync("192.168.1.10", pin, "Chromebook", now);
        Assert.True(auth.Success);
        Assert.Equal(SessionState.Authorized, manager.CurrentState);
        Assert.False(manager.IsCaptureAllowed);

        var lease = await manager.BeginNegotiationAsync(auth.SessionToken!, 0, 1280, 720, 30, now);
        Assert.Equal(SessionState.Negotiating, manager.CurrentState);
        Assert.True(manager.IsCaptureAllowed);

        await manager.MarkConnectedAsync(lease.GenerationId);
        Assert.Equal(SessionState.Connected, manager.CurrentState);
        Assert.True(manager.IsCaptureAllowed);

        // Interrupção transitória -> Recovering -> Recuperação dentro de 8s
        await manager.HandleTransportDisconnectedAsync(lease.GenerationId, now.AddSeconds(10));
        Assert.Equal(SessionState.Recovering, manager.CurrentState);
        Assert.True(manager.IsCaptureAllowed);

        await manager.HandleTransportRestoredAsync(lease.GenerationId, now.AddSeconds(14));
        Assert.Equal(SessionState.Connected, manager.CurrentState);

        // Nova interrupção transitória -> expira janela de 8s -> Failed -> Disconnected
        await manager.HandleTransportDisconnectedAsync(lease.GenerationId, now.AddSeconds(20));
        await manager.EvaluateRecoveryDeadlineAsync(now.AddSeconds(29));
        Assert.Equal(SessionState.Disconnected, manager.CurrentState);
        Assert.False(manager.IsCaptureAllowed);
    }

    [Fact]
    public async Task ConcurrentBeginNegotiation_ShouldIncrementGenerationId_AndInvalidatePreviousGeneration()
    {
        var options = new AgentOptions();
        var pinManager = new PairingPinManager(TimeSpan.FromMinutes(5));
        var rateLimiter = new AuthRateLimiter();
        var manager = new SessionManager(options, pinManager, rateLimiter);
        var now = DateTimeOffset.UtcNow;
        var pin = pinManager.GenerateNewPin(now);

        var auth = await manager.AuthenticateAsync("192.168.1.10", pin, "Chromebook", now);
        var t1 = manager.BeginNegotiationAsync(auth.SessionToken!, 0, 1280, 720, 30, now);
        var t2 = manager.BeginNegotiationAsync(auth.SessionToken!, 0, 1280, 720, 30, now);

        var leases = await Task.WhenAll(t1, t2);
        Assert.NotEqual(leases[0].GenerationId, leases[1].GenerationId);
        Assert.Equal(Math.Max(leases[0].GenerationId, leases[1].GenerationId), manager.GenerationId);
    }

    [Fact]
    public async Task RevokeSession_ShouldImmediatelyInvalidateToken_AndStopCapture()
    {
        var options = new AgentOptions();
        var pinManager = new PairingPinManager(TimeSpan.FromMinutes(5));
        var rateLimiter = new AuthRateLimiter();
        var manager = new SessionManager(options, pinManager, rateLimiter);
        var now = DateTimeOffset.UtcNow;
        var pin = pinManager.GenerateNewPin(now);

        var auth = await manager.AuthenticateAsync("192.168.1.10", pin, "Chromebook", now);
        var lease = await manager.BeginNegotiationAsync(auth.SessionToken!, 0, 1280, 720, 30, now);
        await manager.MarkConnectedAsync(lease.GenerationId);

        await manager.RevokeSessionAsync("User revoked from console");
        Assert.Equal(SessionState.Disconnected, manager.CurrentState);
        Assert.False(manager.ValidateToken(auth.SessionToken, now));
        Assert.False(manager.IsCaptureAllowed);
    }
}
