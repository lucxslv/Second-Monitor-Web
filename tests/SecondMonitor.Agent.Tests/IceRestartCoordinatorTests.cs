using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SecondMonitor.Agent.Configuration;
using SecondMonitor.Agent.Networking;
using SecondMonitor.Agent.Session;
using Xunit;

namespace SecondMonitor.Agent.Tests;

public sealed class IceRestartCoordinatorTests
{
    private static async Task<(SessionManager Manager, PairingPinManager PinManager)> CreateConnectedSessionManagerAsync(AgentOptions options)
    {
        var pinManager = new PairingPinManager(TimeSpan.FromMinutes(5));
        var rateLimiter = new AuthRateLimiter();
        var sessionManager = new SessionManager(options, pinManager, rateLimiter);

        string pin = pinManager.GenerateNewPin(DateTimeOffset.UtcNow);
        var auth = await sessionManager.AuthenticateAsync("127.0.0.1", pin, "client", DateTimeOffset.UtcNow);
        Assert.NotNull(auth.SessionToken);

        var lease = await sessionManager.BeginNegotiationAsync(auth.SessionToken, 0, 1280, 720, 30, DateTimeOffset.UtcNow);
        Assert.NotNull(lease);

        await sessionManager.MarkConnectedAsync(lease.GenerationId);
        Assert.Equal(SessionState.Connected, sessionManager.CurrentState);

        return (sessionManager, pinManager);
    }

    [Fact]
    public async Task NotifyConnectionStateChanged_WhenDisconnected_TransitionsToRecoveringAndFiresPhase1()
    {
        var options = new AgentOptions();
        var (sessionManager, _) = await CreateConnectedSessionManagerAsync(options);

        var coordinator = new IceRestartCoordinator(
            sessionManager,
            Options.Create(options),
            NullLogger<IceRestartCoordinator>.Instance);

        bool offerFired = false;
        bool receivedForceRelay = true;
        coordinator.OnIceRestartOfferRequired += (forceRelay, ct) =>
        {
            offerFired = true;
            receivedForceRelay = forceRelay;
            return Task.CompletedTask;
        };

        await coordinator.NotifyConnectionStateChangedAsync("disconnected", CancellationToken.None);

        Assert.Equal(SessionState.Recovering, sessionManager.CurrentState);
        Assert.True(coordinator.IsRecovering);
        Assert.Equal(1, coordinator.CurrentRecoveryPhase);
        Assert.True(offerFired);
        Assert.False(receivedForceRelay); // Phase 1 is direct / not forceRelay
    }

    [Fact]
    public async Task NotifyConnectionStateChanged_WhenReconnected_CancelsRecoveryAndReturnsToConnected()
    {
        var options = new AgentOptions();
        var (sessionManager, _) = await CreateConnectedSessionManagerAsync(options);

        var coordinator = new IceRestartCoordinator(
            sessionManager,
            Options.Create(options),
            NullLogger<IceRestartCoordinator>.Instance);

        await coordinator.NotifyConnectionStateChangedAsync("disconnected", CancellationToken.None);
        Assert.True(coordinator.IsRecovering);

        await coordinator.NotifyConnectionStateChangedAsync("connected", CancellationToken.None);
        Assert.False(coordinator.IsRecovering);
        Assert.Equal(0, coordinator.CurrentRecoveryPhase);
        Assert.Equal(SessionState.Connected, sessionManager.CurrentState);
    }

    [Fact]
    public async Task Phase2_WhenTurnIsConfigured_EscalatesToForceRelayAfterTimeout()
    {
        var options = new AgentOptions
        {
            IceServers = new List<IceServerOption>
            {
                new() { Urls = new List<string> { "turn:turn.mycorp.com:3478" }, Username = "u", Credential = "c" }
            }
        };
        var (sessionManager, _) = await CreateConnectedSessionManagerAsync(options);

        var coordinator = new IceRestartCoordinator(
            sessionManager,
            Options.Create(options),
            NullLogger<IceRestartCoordinator>.Instance,
            phase1DurationMs: 30); // Fast timeout for testing

        bool phase2Fired = false;
        bool phase2ForceRelay = false;
        coordinator.OnIceRestartOfferRequired += (forceRelay, ct) =>
        {
            if (forceRelay)
            {
                phase2Fired = true;
                phase2ForceRelay = true;
            }
            return Task.CompletedTask;
        };

        await coordinator.NotifyConnectionStateChangedAsync("disconnected", CancellationToken.None);

        // Wait for Phase 2 timer to trigger
        for (int i = 0; i < 20 && !phase2Fired; i++)
        {
            await Task.Delay(20);
        }

        Assert.True(phase2Fired);
        Assert.True(phase2ForceRelay);
        Assert.Equal(2, coordinator.CurrentRecoveryPhase);
    }

    [Fact]
    public async Task Phase2_WhenNoTurnConfigured_DoesNotThrowAndMaintainsDirectMode()
    {
        // Review Focus #3: Escalada para TURN Relay Sem Servidor Configurado
        var options = new AgentOptions
        {
            IceServers = new List<IceServerOption>
            {
                new() { Urls = new List<string> { "stun:stun.l.google.com:19302" } } // Only STUN, no TURN
            }
        };
        var (sessionManager, _) = await CreateConnectedSessionManagerAsync(options);

        var coordinator = new IceRestartCoordinator(
            sessionManager,
            Options.Create(options),
            NullLogger<IceRestartCoordinator>.Instance,
            phase1DurationMs: 30);

        bool phase2RelayFired = false;
        coordinator.OnIceRestartOfferRequired += (forceRelay, ct) =>
        {
            if (forceRelay) phase2RelayFired = true;
            return Task.CompletedTask;
        };

        await coordinator.NotifyConnectionStateChangedAsync("disconnected", CancellationToken.None);
        await Task.Delay(90);

        // Does not crash, stays in recovery, never fired forceRelay without TURN
        Assert.False(phase2RelayFired);
        Assert.True(coordinator.IsRecovering);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("closed")]
    public async Task NotifyConnectionStateChanged_WhenFailedOrClosed_CancelsRecovery(string terminalState)
    {
        var options = new AgentOptions();
        var (sessionManager, _) = await CreateConnectedSessionManagerAsync(options);

        var coordinator = new IceRestartCoordinator(
            sessionManager,
            Options.Create(options),
            NullLogger<IceRestartCoordinator>.Instance);

        await coordinator.NotifyConnectionStateChangedAsync("disconnected", CancellationToken.None);
        Assert.True(coordinator.IsRecovering);

        await coordinator.NotifyConnectionStateChangedAsync(terminalState, CancellationToken.None);
        Assert.False(coordinator.IsRecovering);
        Assert.Equal(0, coordinator.CurrentRecoveryPhase);
    }
}
