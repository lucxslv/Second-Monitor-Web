using SecondMonitor.Agent.Capture;
using SecondMonitor.Agent.Configuration;
using SecondMonitor.Agent.Session;
using SecondMonitor.Agent.VirtualDisplay;
using Xunit;

namespace SecondMonitor.Agent.Tests;

public sealed class VirtualDisplayLifecycleTests
{
    private sealed class FakeDriverAdapter : IVirtualDisplayDriverAdapter
    {
        private readonly bool _available;
        private int _nextSlot;

        public string DriverName => "Fake IDD Adapter";
        public int PlugCalls { get; private set; }
        public int UnplugCalls { get; private set; }
        public int PingCalls { get; private set; }
        public List<int> UnpluggedSlots { get; } = new();

        public FakeDriverAdapter(bool available = true)
        {
            _available = available;
        }

        public VirtualDisplayDriverStatus Probe() =>
            new(_available, DriverName, _available ? "Driver Fake pronto" : "Driver Fake ausente");

        public Task<int?> PlugMonitorAsync(CancellationToken ct)
        {
            if (!_available)
            {
                return Task.FromResult<int?>(null);
            }

            PlugCalls++;
            return Task.FromResult<int?>(_nextSlot++);
        }

        public Task<bool> UnplugMonitorAsync(int slotIndex, CancellationToken ct)
        {
            UnplugCalls++;
            UnpluggedSlots.Add(slotIndex);
            return Task.FromResult(true);
        }

        public Task<bool> PingWatchdogAsync(int slotIndex, CancellationToken ct)
        {
            PingCalls++;
            return Task.FromResult(true);
        }
    }

    private sealed class FakeTopologyConfigurator : IDisplayTopologyConfigurator
    {
        private readonly FakeCaptureSource _captureSource;
        private readonly bool _shouldSucceed;

        public FakeTopologyConfigurator(FakeCaptureSource captureSource, bool shouldSucceed = true)
        {
            _captureSource = captureSource;
            _shouldSucceed = shouldSucceed;
        }

        public Task<DisplayInfo?> ConfigureAndLocateVirtualDisplayAsync(
            IReadOnlyList<DisplayInfo> previousDisplays,
            int width,
            int height,
            int refreshRateHz,
            VirtualDisplayPlacement placement,
            CancellationToken ct)
        {
            if (!_shouldSucceed)
            {
                return Task.FromResult<DisplayInfo?>(null);
            }

            var primary = previousDisplays.FirstOrDefault(d => d.IsPrimary) ?? previousDisplays[0];
            var (targetX, targetY) = Win32DisplayTopologyConfigurator.CalculateExtendedBounds(
                primary,
                width,
                height,
                placement);

            var virtualDisplay = new DisplayInfo(
                Index: 1,
                Name: @"\\.\DISPLAY2",
                Width: width,
                Height: height,
                BoundsX: targetX,
                BoundsY: targetY,
                IsPrimary: false);

            _captureSource.SetVirtualDisplay(virtualDisplay);
            return Task.FromResult<DisplayInfo?>(virtualDisplay);
        }
    }

    private sealed class FakeCaptureSource : IScreenCaptureSource
    {
        private DisplayInfo? _virtualDisplay;

        public void SetVirtualDisplay(DisplayInfo? display) => _virtualDisplay = display;

        public IReadOnlyList<DisplayInfo> GetAvailableDisplays()
        {
            var list = new List<DisplayInfo>
            {
                new(0, @"\\.\DISPLAY1", 1920, 1080, 0, 0, true)
            };
            if (_virtualDisplay is not null)
            {
                list.Add(_virtualDisplay);
            }

            return list;
        }

        public bool IsRunning => false;
        public Task StartAsync(int displayIndex, int targetWidth, int targetHeight, CancellationToken ct) => Task.CompletedTask;
        public ValueTask<RawFrame?> CaptureFrameAsync(CancellationToken ct) => ValueTask.FromResult<RawFrame?>(null);
        public ValueTask StopAsync() => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public void Dispose() { }
    }

    private static async Task<(SessionManager SessionManager, PairingPinManager PinManager, string Token, DateTimeOffset Now)> CreateSessionAsync(AgentOptions options)
    {
        var now = new DateTimeOffset(2026, 10, 16, 12, 0, 0, TimeSpan.Zero);
        var pinManager = new PairingPinManager(TimeSpan.FromMinutes(options.PinExpirationMinutes));
        var rateLimiter = new AuthRateLimiter();
        var sessionManager = new SessionManager(options, pinManager, rateLimiter);
        string pin = pinManager.GenerateNewPin(now);
        var auth = await sessionManager.AuthenticateAsync("192.168.1.50", pin, "Chromebook", now);
        Assert.NotNull(auth.SessionToken);
        return (sessionManager, pinManager, auth.SessionToken!, now);
    }

    [Fact]
    public async Task AcquireForSessionAsync_WhenDriverNotAvailable_FallsBackToPhysicalMonitorCleanly()
    {
        // Review Focus #3: Fallback transparente quando nenhum driver IDD está instalado
        var options = new AgentOptions();
        var (sessionManager, _, _, _) = await CreateSessionAsync(options);
        var capture = new FakeCaptureSource();
        var adapter = new FakeDriverAdapter(available: false);
        var topology = new FakeTopologyConfigurator(capture);

        await using var lifecycle = new VirtualDisplayLifecycleManager(
            options,
            sessionManager,
            capture,
            adapter,
            topology);

        var result = await lifecycle.AcquireForSessionAsync(
            new VirtualDisplaySessionRequest(
                UseVirtualDisplay: true,
                FallbackDisplayIndex: 0,
                Width: 1280,
                Height: 720,
                RefreshRateHz: 30,
                Placement: VirtualDisplayPlacement.Right),
            CancellationToken.None);

        Assert.False(result.IsVirtualDisplayActive);
        Assert.Equal(0, result.TargetDisplayIndex);
        Assert.Null(lifecycle.ActiveVirtualDisplayIndex);
        Assert.Equal(0, adapter.PlugCalls);
    }

    [Fact]
    public async Task LifecycleManager_PreservesVirtualDisplayDuringRecovering_AndUnplugsOnRevokeOrDisconnect()
    {
        // Review Focus #1 & #2: Preservação em Recovering (grace period 8s) e remoção imediata em Revoked/Disconnected
        var options = new AgentOptions { DisconnectGracePeriodSeconds = 8 };
        var (sessionManager, _, token, now) = await CreateSessionAsync(options);
        var capture = new FakeCaptureSource();
        var adapter = new FakeDriverAdapter(available: true);
        var topology = new FakeTopologyConfigurator(capture);

        await using var lifecycle = new VirtualDisplayLifecycleManager(
            options,
            sessionManager,
            capture,
            adapter,
            topology);

        var acquired = await lifecycle.AcquireForSessionAsync(
            new VirtualDisplaySessionRequest(true, 0, 1280, 720, 30, VirtualDisplayPlacement.Right),
            CancellationToken.None);

        Assert.True(acquired.IsVirtualDisplayActive);
        Assert.Equal(1, acquired.TargetDisplayIndex);
        Assert.True(lifecycle.IsVirtualDisplayActive);
        Assert.Equal(1, lifecycle.ActiveVirtualDisplayIndex);
        Assert.Equal(1, adapter.PlugCalls);

        var lease = await sessionManager.BeginNegotiationAsync(token, acquired.TargetDisplayIndex, 1280, 720, 30, now);
        await sessionManager.MarkConnectedAsync(lease.GenerationId);

        // Oscilação transitória de rede -> Recovering (1s) -> Connected
        await sessionManager.HandleTransportDisconnectedAsync(lease.GenerationId, now.AddSeconds(1));
        Assert.Equal(SessionState.Recovering, sessionManager.CurrentState);
        // Review Focus #2: NÃO deve desplugar durante Recovering!
        Assert.True(lifecycle.IsVirtualDisplayActive);
        Assert.Equal(0, adapter.UnplugCalls);

        await sessionManager.HandleTransportRestoredAsync(lease.GenerationId, now.AddSeconds(2));
        Assert.Equal(SessionState.Connected, sessionManager.CurrentState);
        Assert.True(lifecycle.IsVirtualDisplayActive);
        Assert.Equal(0, adapter.UnplugCalls);

        // Review Focus #1: Revogação da sessão deve remover imediatamente o monitor virtual
        await sessionManager.RevokeSessionAsync("Operador revogou");
        Assert.False(lifecycle.IsVirtualDisplayActive);
        Assert.Null(lifecycle.ActiveVirtualDisplayIndex);
        Assert.Equal(1, adapter.UnplugCalls);
    }

    [Fact]
    public async Task AcquireForSessionAsync_WhenCalledRepeatedlyForRenegotiation_DoesNotLeakMonitorSlots()
    {
        // Review Focus #5: Re-negociação sem vazamento de slots de monitor virtual
        var options = new AgentOptions();
        var (sessionManager, _, _, _) = await CreateSessionAsync(options);
        var capture = new FakeCaptureSource();
        var adapter = new FakeDriverAdapter(available: true);
        var topology = new FakeTopologyConfigurator(capture);

        await using var lifecycle = new VirtualDisplayLifecycleManager(
            options,
            sessionManager,
            capture,
            adapter,
            topology);

        var first = await lifecycle.AcquireForSessionAsync(
            new VirtualDisplaySessionRequest(true, 0, 1280, 720, 30, VirtualDisplayPlacement.Right),
            CancellationToken.None);
        Assert.True(first.IsVirtualDisplayActive);
        Assert.Equal(1, adapter.PlugCalls);
        Assert.Equal(0, adapter.UnplugCalls);

        // Segunda chamada (ex.: troca para 1920x1080 à Esquerda) deve liberar o slot anterior antes de plugar ou reconfigurar
        var second = await lifecycle.AcquireForSessionAsync(
            new VirtualDisplaySessionRequest(true, 0, 1920, 1080, 60, VirtualDisplayPlacement.Left),
            CancellationToken.None);

        Assert.True(second.IsVirtualDisplayActive);
        Assert.NotNull(second.VirtualDisplayInfo);
        Assert.Equal(-1920, second.VirtualDisplayInfo!.BoundsX);
        Assert.Equal(1920, second.VirtualDisplayInfo.Width);

        // Ao encerrar no final, todos os slots abertos foram desplugados (PlugCalls == UnplugCalls)
        await lifecycle.ReleaseActiveVirtualDisplayAsync();
        Assert.False(lifecycle.IsVirtualDisplayActive);
        Assert.Equal(adapter.PlugCalls, adapter.UnplugCalls);
    }

    [Fact]
    public async Task ConsoleCommandV_ReportsStatusAndReleasesActiveVirtualDisplay()
    {
        var options = new AgentOptions();
        var (sessionManager, pinManager, _, _) = await CreateSessionAsync(options);
        var capture = new FakeCaptureSource();
        var adapter = new FakeDriverAdapter(available: true);
        var topology = new FakeTopologyConfigurator(capture);

        await using var lifecycle = new VirtualDisplayLifecycleManager(
            options,
            sessionManager,
            capture,
            adapter,
            topology);

        var processor = new AgentConsoleCommandProcessor(pinManager, sessionManager, null, lifecycle);

        string idleStatus = await processor.ExecuteCommandAsync('V');
        Assert.Contains("Fake IDD Adapter", idleStatus);

        await lifecycle.AcquireForSessionAsync(
            new VirtualDisplaySessionRequest(true, 0, 1280, 720, 30, VirtualDisplayPlacement.Right),
            CancellationToken.None);
        Assert.True(lifecycle.IsVirtualDisplayActive);

        string releaseOutput = await processor.ExecuteCommandAsync('V');
        Assert.Contains("desconectado", releaseOutput, StringComparison.OrdinalIgnoreCase);
        Assert.False(lifecycle.IsVirtualDisplayActive);
        Assert.Equal(1, adapter.UnplugCalls);
    }

    [Fact]
    public async Task AcquireForSessionAsync_WhenTopologyThrowsOrCancelled_UnplugsSlotToPreventOrphanMonitor()
    {
        // CRITICAL-3: Se a configuração da topologia falhar ou for cancelada, o slot recém-plugado DEVE ser desplugado!
        var options = new AgentOptions();
        var (sessionManager, _, _, _) = await CreateSessionAsync(options);
        var capture = new FakeCaptureSource();
        var adapter = new FakeDriverAdapter(available: true);
        var throwingTopology = new ThrowingTopologyConfigurator();

        await using var lifecycle = new VirtualDisplayLifecycleManager(
            options,
            sessionManager,
            capture,
            adapter,
            throwingTopology);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            lifecycle.AcquireForSessionAsync(
                new VirtualDisplaySessionRequest(true, 0, 1280, 720, 30, VirtualDisplayPlacement.Right),
                CancellationToken.None));

        Assert.False(lifecycle.IsVirtualDisplayActive);
        Assert.Equal(1, adapter.PlugCalls);
        Assert.Equal(1, adapter.UnplugCalls);
    }

    [Fact]
    public async Task AcquireForSessionAsync_WhenSessionNotActive_RejectsWithoutPluggingSlot()
    {
        // IMPORTANT-3: Se a sessão já estiver desconectada ou revogada, rejeita sem plugar monitor IDD
        var options = new AgentOptions();
        var (sessionManager, _, _, _) = await CreateSessionAsync(options);
        await sessionManager.RevokeSessionAsync("Revogado");

        var capture = new FakeCaptureSource();
        var adapter = new FakeDriverAdapter(available: true);
        var topology = new FakeTopologyConfigurator(capture);

        await using var lifecycle = new VirtualDisplayLifecycleManager(
            options,
            sessionManager,
            capture,
            adapter,
            topology);

        var result = await lifecycle.AcquireForSessionAsync(
            new VirtualDisplaySessionRequest(true, 0, 1280, 720, 30, VirtualDisplayPlacement.Right),
            CancellationToken.None);

        Assert.False(result.IsVirtualDisplayActive);
        Assert.Equal(0, adapter.PlugCalls);
    }

    [Fact]
    public async Task AcquireForSessionAsync_RunsWatchdogHeartbeatPeriodically()
    {
        var options = new AgentOptions { EnableVirtualDisplay = true };
        var (sessionManager, _, _, _) = await CreateSessionAsync(options);
        var captureSource = new FakeCaptureSource();
        var driver = new FakeDriverAdapter(available: true);
        var topology = new FakeTopologyConfigurator(captureSource, shouldSucceed: true);

        await using var manager = new VirtualDisplayLifecycleManager(
            options, sessionManager, captureSource, driver, topology);

        var result = await manager.AcquireForSessionAsync(
            new VirtualDisplaySessionRequest(true, 0, 1920, 1080, 60, VirtualDisplayPlacement.Right),
            CancellationToken.None);

        Assert.True(result.IsVirtualDisplayActive);

        // Aguarda execução do loop de watchdog (150ms por tick)
        await Task.Delay(350);
        Assert.True(driver.PingCalls >= 2, $"Esperado ao menos 2 pings de watchdog, obtido {driver.PingCalls}");

        await manager.ReleaseActiveVirtualDisplayAsync(CancellationToken.None);
        int pingsAfterRelease = driver.PingCalls;
        await Task.Delay(250);
        Assert.Equal(pingsAfterRelease, driver.PingCalls);
    }

    private sealed class ThrowingTopologyConfigurator : IDisplayTopologyConfigurator
    {
        public Task<DisplayInfo?> ConfigureAndLocateVirtualDisplayAsync(
            IReadOnlyList<DisplayInfo> previousDisplays,
            int width,
            int height,
            int refreshRateHz,
            VirtualDisplayPlacement placement,
            CancellationToken ct)
        {
            throw new InvalidOperationException("Falha simulada na configuração de topologia.");
        }
    }
}
