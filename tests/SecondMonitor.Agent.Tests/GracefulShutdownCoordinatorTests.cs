using Microsoft.Extensions.Logging.Abstractions;
using SecondMonitor.Agent.Input;
using SecondMonitor.Agent.Session;
using SecondMonitor.Agent.VirtualDisplay;
using Xunit;

namespace SecondMonitor.Agent.Tests;

public sealed class GracefulShutdownCoordinatorTests
{
    private sealed class MockVirtualDisplayController : IVirtualDisplayController
    {
        public int TeardownCount { get; private set; }
        public bool ThrowOnTeardown { get; set; }
        public int TeardownDelayMs { get; set; }
        public bool IsVirtualDisplayActive => false;
        public int? ActiveVirtualDisplayIndex => null;

        public Task<VirtualDisplayActivationResult> AcquireForSessionAsync(VirtualDisplaySessionRequest request, CancellationToken ct) =>
            Task.FromResult(new VirtualDisplayActivationResult(false, 0, "Mock", "Mock"));

        public async Task ReleaseActiveVirtualDisplayAsync(CancellationToken ct = default)
        {
            TeardownCount++;
            if (TeardownDelayMs > 0)
            {
                await Task.Delay(TeardownDelayMs, ct);
            }
            if (ThrowOnTeardown)
            {
                throw new InvalidOperationException("Teardown error");
            }
        }

        public VirtualDisplayDriverStatus GetDriverStatus() => new(true, "Mock", "Mock Details");
        public Task TickWatchdogAsync(CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class MockInputCommandChannel : IInputCommandChannel
    {
        public int ReleaseCount { get; private set; }
        public bool IsEnabled => true;

        public void SetEnabled(bool enabled) { }
        public int ReleaseAllPressedInputs()
        {
            ReleaseCount++;
            return 0;
        }

        public InputCommandResult ProcessCommand(InputCommandDto command, DateTimeOffset nowUtc) =>
            new(true, "OK", 0, command.ClientTimestampMs);

        public int EvaluateIdleWatchdog(DateTimeOffset nowUtc) => 0;
    }

    [Fact]
    public async Task InitiateShutdownAsync_InvokesTeardownAndReleaseInputsOnce()
    {
        var vdd = new MockVirtualDisplayController();
        var input = new MockInputCommandChannel();

        var coordinator = new GracefulShutdownCoordinator(
            vdd,
            input,
            signalingHandler: null,
            logger: NullLogger<GracefulShutdownCoordinator>.Instance,
            teardownTimeoutMs: 1000);

        await coordinator.InitiateShutdownAsync("Test shutdown");

        Assert.Equal(1, vdd.TeardownCount);
        Assert.Equal(1, input.ReleaseCount);
        Assert.True(coordinator.IsShutdownInitiated);
    }

    [Fact]
    public async Task InitiateShutdownAsync_IsIdempotent_SecondCallNoOps()
    {
        var vdd = new MockVirtualDisplayController();
        var input = new MockInputCommandChannel();

        var coordinator = new GracefulShutdownCoordinator(
            vdd,
            input,
            signalingHandler: null,
            logger: NullLogger<GracefulShutdownCoordinator>.Instance,
            teardownTimeoutMs: 1000);

        await coordinator.InitiateShutdownAsync("First call");
        await coordinator.InitiateShutdownAsync("Second call");

        Assert.Equal(1, vdd.TeardownCount);
        Assert.Equal(1, input.ReleaseCount);
    }

    [Fact]
    public async Task InitiateShutdownAsync_WhenTeardownThrows_DoesNotCrash()
    {
        var vdd = new MockVirtualDisplayController { ThrowOnTeardown = true };
        var input = new MockInputCommandChannel();

        var coordinator = new GracefulShutdownCoordinator(
            vdd,
            input,
            signalingHandler: null,
            logger: NullLogger<GracefulShutdownCoordinator>.Instance,
            teardownTimeoutMs: 1000);

        var exception = await Record.ExceptionAsync(() => coordinator.InitiateShutdownAsync("Exception test"));
        Assert.Null(exception);
        Assert.Equal(1, input.ReleaseCount);
    }
}
