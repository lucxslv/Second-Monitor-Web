using System.Runtime.InteropServices;
using SecondMonitor.Agent.Capture;
using SecondMonitor.Agent.Configuration;
using SecondMonitor.Agent.Session;
using SecondMonitor.Agent.VirtualDisplay;
using Xunit;
using static SecondMonitor.Agent.VirtualDisplay.DisplayPaths;

namespace SecondMonitor.Agent.Tests;

/// <summary>
/// Monitor do PC desligado durante a transmissão: sem monitor o Windows desenha
/// a tela ~11 vezes por segundo, e o monitor virtual entra no lugar dele.
/// </summary>
public sealed class MissingPcMonitorTests
{
    private const string Tv = @"\\.\DISPLAY1";
    private const string Virtual = @"\\.\DISPLAY9";

    /// <summary>PC simulado: uma TV que liga e desliga, e o monitor virtual.</summary>
    private sealed class FakePc : IScreenCaptureSource, IPcMonitorPresence, IVirtualDisplayDriverAdapter, IDisplayTopologyConfigurator
    {
        private DisplayInfo? _virtual;
        private bool _emptyOutputOnDesktop;

        public bool TvOn { get; set; } = true;
        public bool DriverAvailable { get; set; } = true;
        public bool ConfigureFails { get; set; }
        public int Plugged { get; private set; }
        public int Unplugged { get; private set; }
        public int StallReadings { get; private set; }

        // Sem nenhum monitor, o Windows mantém a saída da TV na área de trabalho.
        public IReadOnlyList<DisplayInfo> GetAvailableDisplays()
        {
            bool tvOutput = TvOn || _virtual is null || _emptyOutputOnDesktop;
            var displays = new List<DisplayInfo>();
            if (tvOutput)
            {
                displays.Add(new DisplayInfo(0, Tv, 1920, 1080, 0, 0, true));
            }

            if (_virtual is not null)
            {
                displays.Add(_virtual with { Index = displays.Count, BoundsX = tvOutput ? 1920 : 0, IsPrimary = !tvOutput });
            }

            return displays;
        }

        public bool IsRealMonitorConnected() => TvOn;

        public bool IsDesktopStalled()
        {
            StallReadings++;
            return !TvOn && _virtual is null;
        }

        public string DriverName => "Driver simulado";
        public VirtualDisplayDriverStatus Probe() => new(DriverAvailable, DriverName, DriverAvailable ? "pronto" : "não instalado");

        public Task<int?> PlugMonitorAsync(CancellationToken ct) => Task.FromResult<int?>(Plugged++);

        public Task<bool> UnplugMonitorAsync(int slotIndex, CancellationToken ct)
        {
            Unplugged++;
            _virtual = null;
            return Task.FromResult(true);
        }

        public Task<bool> PingWatchdogAsync(int slotIndex, CancellationToken ct) => Task.FromResult(true);

        public Task<DisplayInfo?> ConfigureAndLocateVirtualDisplayAsync(
            IReadOnlyList<DisplayInfo> previousDisplays,
            int width,
            int height,
            int refreshRateHz,
            VirtualDisplayPlacement placement,
            CancellationToken ct)
        {
            if (ConfigureFails)
            {
                throw new InvalidOperationException("o Windows recusou o arranjo");
            }

            _virtual = new DisplayInfo(0, Virtual, width, height, 0, 0, false);
            _emptyOutputOnDesktop = !TvOn;
            return Task.FromResult<DisplayInfo?>(GetAvailableDisplays()[^1]);
        }

        public Task<DisplayInfo> DropEmptyOutputsAsync(DisplayInfo display, CancellationToken ct)
        {
            _emptyOutputOnDesktop = false;
            return Task.FromResult(GetAvailableDisplays().Single(d => d.Name == display.Name));
        }

        public bool IsRunning => false;
        public Task StartAsync(int displayIndex, int targetWidth, int targetHeight, CancellationToken ct) => Task.CompletedTask;
        public ValueTask<RawFrame?> CaptureFrameAsync(CancellationToken ct) => ValueTask.FromResult<RawFrame?>(null);
        public ValueTask StopAsync() => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public void Dispose() { }
    }

    private sealed class Agent : IAsyncDisposable
    {
        private static readonly DateTimeOffset Now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
        private readonly string _token;

        private Agent(SessionManager sessions, VirtualDisplayLifecycleManager lifecycle, string token) =>
            (Sessions, Lifecycle, _token) = (sessions, lifecycle, token);

        public SessionManager Sessions { get; }
        public VirtualDisplayLifecycleManager Lifecycle { get; }

        public static async Task<Agent> CreateAsync(FakePc pc, bool enableVirtualDisplay = true)
        {
            var options = new AgentOptions { EnableVirtualDisplay = enableVirtualDisplay };
            var pins = new PairingPinManager(TimeSpan.FromMinutes(5));
            var sessions = new SessionManager(options, pins, new AuthRateLimiter());
            var auth = await sessions.AuthenticateAsync("192.168.1.50", pins.GenerateNewPin(Now), "Chromebook", Now);
            return new Agent(sessions, new VirtualDisplayLifecycleManager(options, sessions, pc, pc, pc, pc), auth.SessionToken!);
        }

        /// <summary>Abre a transmissão até "conectado", em "Estender" ou "Duplicar".</summary>
        public async Task<VirtualDisplayActivationResult> StartStreamAsync(bool extend = false, int width = 1366, int height = 768)
        {
            var result = await Lifecycle.AcquireForSessionAsync(
                new VirtualDisplaySessionRequest(extend, 0, width, height, 60, VirtualDisplayPlacement.Right),
                CancellationToken.None);
            var lease = await Sessions.BeginNegotiationAsync(_token, result.TargetDisplayIndex, width, height, 60, Now);
            await Sessions.MarkConnectedAsync(lease.GenerationId);
            return result;
        }

        /// <summary>Faz as conferências seguidas e devolve só as que mudaram algo.</summary>
        public async Task<List<PcMonitorChange>> CheckAsync(int times)
        {
            var changes = new List<PcMonitorChange>();
            for (int i = 0; i < times; i++)
            {
                PcMonitorChange change = await Lifecycle.CheckPcMonitorAsync();
                if (change != PcMonitorChange.None)
                {
                    changes.Add(change);
                }
            }

            return changes;
        }

        public ValueTask DisposeAsync() => Lifecycle.DisposeAsync();
    }

    private const int Enough = VirtualDisplayLifecycleManager.ReadingsToAct;

    // ---------- "Duplicar" com a TV desligada no meio ----------

    [Theory]
    [InlineData(1366, 768, 1366, 768)]    // tela do Chromebook: texto em tamanho normal
    [InlineData(1920, 1080, 1920, 1080)]  // quem escolheu Full HD continua com Full HD
    [InlineData(2256, 1504, 1920, 1080)]  // nunca maior que o monitor do PC, e na proporção dele
    public async Task TvTurnedOff_VirtualDisplayBecomesTheOnlyScreenWithTheStreamSize(
        int requestedWidth, int requestedHeight, int width, int height)
    {
        var pc = new FakePc();
        await using var agent = await Agent.CreateAsync(pc);
        Assert.False((await agent.StartStreamAsync(width: requestedWidth, height: requestedHeight)).IsVirtualDisplayActive);
        Assert.Empty(await agent.CheckAsync(20));

        pc.TvOn = false;
        Assert.Equal([PcMonitorChange.Covered], await agent.CheckAsync(20));

        var screen = Assert.Single(pc.GetAvailableDisplays());
        Assert.Equal((Virtual, width, height, true), (screen.Name, screen.Width, screen.Height, screen.IsPrimary));
    }

    [Fact]
    public async Task TvTurnedOnAgain_VirtualDisplayLeaves()
    {
        var pc = new FakePc();
        await using var agent = await Agent.CreateAsync(pc);
        await agent.StartStreamAsync();
        pc.TvOn = false;
        await agent.CheckAsync(Enough);

        pc.TvOn = true;
        Assert.Equal([PcMonitorChange.Restored], await agent.CheckAsync(20));
        Assert.Equal(Tv, Assert.Single(pc.GetAvailableDisplays()).Name);
        Assert.Equal((1, 1), (pc.Plugged, pc.Unplugged));
        Assert.False(agent.Lifecycle.IsVirtualDisplayActive);
    }

    [Fact]
    public async Task MonitorMissingForAnInstant_ChangesNothing()
    {
        var pc = new FakePc();
        await using var agent = await Agent.CreateAsync(pc);
        await agent.StartStreamAsync();

        for (int i = 0; i < 5; i++)
        {
            pc.TvOn = false;
            Assert.Empty(await agent.CheckAsync(Enough - 1));
            pc.TvOn = true;
            Assert.Empty(await agent.CheckAsync(1));
        }

        Assert.Equal(0, pc.Plugged);
    }

    [Fact]
    public async Task TvThatKeepsDropping_HasToStayOnLongerBeforeTheSwitchBack()
    {
        var pc = new FakePc();
        await using var agent = await Agent.CreateAsync(pc);
        await agent.StartStreamAsync();

        async Task<int> ChecksToRestoreAsync()
        {
            pc.TvOn = false;
            Assert.Equal([PcMonitorChange.Covered], await agent.CheckAsync(Enough));
            pc.TvOn = true;
            int checks = 1;
            while ((await agent.CheckAsync(1)).Count == 0)
            {
                checks++;
            }

            return checks;
        }

        Assert.Equal(Enough, await ChecksToRestoreAsync());
        Assert.Equal(Enough * 2, await ChecksToRestoreAsync());
        Assert.Equal(Enough * 4, await ChecksToRestoreAsync());

        await agent.CheckAsync(VirtualDisplayLifecycleManager.ChecksOfStableMonitor);
        Assert.Equal(Enough, await ChecksToRestoreAsync());
    }

    [Fact]
    public async Task WithoutDriver_WarnsOnceAndOnlyTriesAgainLater()
    {
        var pc = new FakePc { DriverAvailable = false };
        await using var agent = await Agent.CreateAsync(pc);
        await agent.StartStreamAsync();
        pc.TvOn = false;
        Assert.Equal([PcMonitorChange.NotCovered], await agent.CheckAsync(Enough));

        // Medir a tela lenta custa ~0,4 s: nada disso durante a espera.
        int readings = pc.StallReadings;
        Assert.Empty(await agent.CheckAsync(VirtualDisplayLifecycleManager.ChecksBetweenAttempts));
        Assert.Equal(readings, pc.StallReadings);

        Assert.Empty(await agent.CheckAsync(Enough)); // falhou de novo, sem repetir o aviso
        await agent.CheckAsync(VirtualDisplayLifecycleManager.ChecksBetweenAttempts);
        pc.DriverAvailable = true;
        Assert.Equal([PcMonitorChange.Covered], await agent.CheckAsync(Enough));
    }

    [Theory]
    [InlineData(false, false)] // sem driver
    [InlineData(true, true)]   // driver presente, Windows recusa
    public async Task StreamStartedWithTheTvOffAndNoVirtualDisplay_StillWarns(bool driverAvailable, bool configureFails)
    {
        // A resposta do início só diz "monitor físico"; quem avisa a pessoa é a
        // conferência seguinte (pc_monitor: not_covered), logo após conectar.
        var pc = new FakePc { TvOn = false, DriverAvailable = driverAvailable, ConfigureFails = configureFails };
        await using var agent = await Agent.CreateAsync(pc);
        await agent.StartStreamAsync();
        Assert.False(agent.Lifecycle.IsVirtualDisplayActive);

        Assert.Equal([PcMonitorChange.NotCovered], await agent.CheckAsync(Enough));
        Assert.Equal(SessionState.Connected, agent.Sessions.CurrentState);
    }

    [Fact]
    public async Task WindowsRefusingTheVirtualDisplay_ReturnsTheSlotAndKeepsTheStream()
    {
        var pc = new FakePc { ConfigureFails = true };
        await using var agent = await Agent.CreateAsync(pc);
        await agent.StartStreamAsync();
        pc.TvOn = false;

        Assert.Equal([PcMonitorChange.NotCovered], await agent.CheckAsync(Enough));
        Assert.Equal((1, 1), (pc.Plugged, pc.Unplugged));
        Assert.False(agent.Lifecycle.IsVirtualDisplayActive);
        Assert.Equal(SessionState.Connected, agent.Sessions.CurrentState);
    }

    [Fact]
    public async Task WithVirtualDisplayDisabled_NeverPlugs()
    {
        var pc = new FakePc { TvOn = false };
        await using var agent = await Agent.CreateAsync(pc, enableVirtualDisplay: false);
        Assert.False((await agent.StartStreamAsync()).IsVirtualDisplayActive);
        Assert.Empty(await agent.CheckAsync(20));
        Assert.Equal((0, 0), (pc.Plugged, pc.StallReadings));
    }

    // ---------- transmissão aberta com a TV já desligada ----------

    [Fact]
    public async Task DuplicateWithTheTvOff_StartsOnTheVirtualDisplayAndExplainsWhy()
    {
        var pc = new FakePc { TvOn = false };
        await using var agent = await Agent.CreateAsync(pc);

        var started = await agent.StartStreamAsync();

        Assert.True(started.IsVirtualDisplayActive);
        Assert.Contains("desligado", started.StatusMessage);
        Assert.Equal((Virtual, 1366, 768), (started.VirtualDisplayInfo!.Name, started.VirtualDisplayInfo.Width, started.VirtualDisplayInfo.Height));
        Assert.Equal(Assert.Single(pc.GetAvailableDisplays()).Index, started.TargetDisplayIndex);

        pc.TvOn = true;
        Assert.Equal([PcMonitorChange.Restored], await agent.CheckAsync(20));
    }

    [Fact]
    public async Task NewNegotiationWithTheTvStillOff_KeepsTheSameVirtualDisplay()
    {
        var pc = new FakePc { TvOn = false };
        await using var agent = await Agent.CreateAsync(pc);
        await agent.StartStreamAsync();

        Assert.True((await agent.StartStreamAsync()).IsVirtualDisplayActive);
        Assert.Equal((1, 0), (pc.Plugged, pc.Unplugged));

        pc.TvOn = true;
        Assert.Equal([PcMonitorChange.Restored], await agent.CheckAsync(20));
    }

    [Fact]
    public async Task ExtendWithTheTvOff_UsesTheRequestedSizeAndStaysWhenTheTvReturns()
    {
        var pc = new FakePc { TvOn = false };
        await using var agent = await Agent.CreateAsync(pc);

        await agent.StartStreamAsync(extend: true);
        var screen = Assert.Single(pc.GetAvailableDisplays());
        Assert.Equal((Virtual, 1366, 768), (screen.Name, screen.Width, screen.Height));

        pc.TvOn = true;
        Assert.Empty(await agent.CheckAsync(20));
        Assert.Equal(2, pc.GetAvailableDisplays().Count);
    }

    [Fact]
    public async Task ExtendThenDuplicateWithTheTvOff_KeepsTheScreenUntilTheTvReturns()
    {
        var pc = new FakePc { TvOn = false };
        await using var agent = await Agent.CreateAsync(pc);
        await agent.StartStreamAsync(extend: true);

        Assert.True((await agent.StartStreamAsync()).IsVirtualDisplayActive);
        Assert.Equal((1, 0), (pc.Plugged, pc.Unplugged));

        pc.TvOn = true;
        Assert.Equal([PcMonitorChange.Restored], await agent.CheckAsync(20));
    }

    [Fact]
    public async Task EndOfSession_RemovesTheVirtualDisplayAndStopsChecking()
    {
        var pc = new FakePc { TvOn = false };
        await using var agent = await Agent.CreateAsync(pc);
        await agent.StartStreamAsync();

        await agent.Sessions.RevokeSessionAsync("encerrada no painel");

        Assert.Equal((1, 1), (pc.Plugged, pc.Unplugged));
        Assert.Empty(await agent.CheckAsync(20));
        Assert.Equal(1, pc.Plugged);
    }

    // ---------- o que o Windows informa das saídas ----------

    private static DisplayTarget Target(string name, uint flags, bool active = true, bool available = true) =>
        new(name, active, available, flags, IsVirtual: name == Virtual);

    [Theory]
    [InlineData(true, 0x01u, true)]   // em uso
    [InlineData(true, 0x00u, true)]   // ligado, fora da área de trabalho
    [InlineData(true, 0x11u, false)]  // TV desligada (valor lido no PC em que o lag aconteceu)
    [InlineData(true, 0x05u, false)]
    [InlineData(true, 0x09u, false)]
    [InlineData(false, 0x00u, false)]
    public void OutputForcedByWindows_HasNoMonitor(bool available, uint flags, bool connected) =>
        Assert.Equal(connected, Target(Tv, flags, available: available).IsConnected);

    [Fact]
    public void DesktopWithoutMonitor_OnlyWhenEveryActiveOutputIsEmpty()
    {
        DisplayTarget empty = Target(Tv, 0x11), on = Target(Tv, 0x01), virtualOn = Target(Virtual, 0x01);

        Assert.True(Win32PcMonitorPresence.IsDesktopWithoutMonitor([empty]));
        Assert.False(Win32PcMonitorPresence.IsDesktopWithoutMonitor([empty, virtualOn]));
        Assert.False(Win32PcMonitorPresence.IsDesktopWithoutMonitor([on]));
        Assert.False(Win32PcMonitorPresence.IsDesktopWithoutMonitor([])); // o Windows não respondeu
    }

    [Fact]
    public void RealMonitor_CountsOutsideTheDesktopButTheVirtualOneDoesNot()
    {
        Assert.False(Win32PcMonitorPresence.IsRealMonitorConnected([Target(Tv, 0x11), Target(Virtual, 0x01)]));
        Assert.True(Win32PcMonitorPresence.IsRealMonitorConnected([Target(Virtual, 0x01), Target(Tv, 0x00, active: false)]));
    }

    // ---------- arranjo só com as saídas que têm monitor ----------

    [Fact]
    public void NativeStructs_HaveTheSizeWindowsExpects()
    {
        Assert.Equal(72, Marshal.SizeOf<PathInfo>());
        Assert.Equal(64, Marshal.SizeOf<ModeInfo>());
    }

    private static PathInfo Path(uint adapter, uint flags, uint? modes) => new()
    {
        SourceAdapter = new Luid(adapter, 0),
        SourceModeIndex = modes ?? InvalidModeIndex,
        TargetAdapter = new Luid(adapter, 0),
        TargetModeIndex = modes + 1 ?? InvalidModeIndex,
        TargetAvailable = 1,
        TargetStatusFlags = flags,
        Flags = modes is null ? 0 : PathActive,
    };

    private static ModeInfo Source(int x) => new() { InfoType = ModeTypeSource, Width = 1920, Height = 1080, PositionX = x };
    private static ModeInfo Signal(uint id) => new() { InfoType = 2, Id = id };
    private static string NameOf(PathInfo path) => path.SourceAdapter.Low == 9 ? Virtual : Tv;

    [Fact]
    public void PlanConnectedOnly_DropsTheEmptyOutputAndMovesTheVirtualDisplayToTheOrigin()
    {
        var plan = PlanConnectedOnly(
            [Path(1, 0x11, modes: 0), Path(9, 0x01, modes: 2)],
            [Source(0), Signal(1), Source(1920), Signal(9)],
            NameOf,
            Virtual)!.Value;

        var path = Assert.Single(plan.Paths);
        Assert.Equal((9u, 0u, 1u, true), (path.SourceAdapter.Low, path.SourceModeIndex, path.TargetModeIndex, path.IsActive));
        Assert.Equal((0, 1920u), (plan.Modes[0].PositionX, plan.Modes[0].Width));
        Assert.Equal(9u, plan.Modes[1].Id);
    }

    [Fact]
    public void PlanConnectedOnly_VirtualDisplayOutsideTheDesktop_EntersWithTheModeWindowsChooses()
    {
        var plan = PlanConnectedOnly(
            [Path(1, 0x11, modes: 0), Path(9, 0x00, modes: null)],
            [Source(0), Signal(1)],
            NameOf,
            "DISPLAY9")!.Value;

        var path = Assert.Single(plan.Paths);
        Assert.Equal((InvalidModeIndex, InvalidModeIndex, true), (path.SourceModeIndex, path.TargetModeIndex, path.IsActive));
        Assert.Empty(plan.Modes);
    }

    [Fact]
    public void PlanConnectedOnly_BeforeTheVirtualDisplayIsListed_ReturnsNothing() =>
        Assert.Null(PlanConnectedOnly([Path(1, 0x11, modes: 0)], [Source(0), Signal(1)], NameOf, Virtual));

    [Fact]
    public void PlanConnectedOnly_WithAnotherMonitorOn_KeepsItBesideTheNewPrimary()
    {
        var plan = PlanConnectedOnly(
            [Path(1, 0x01, modes: 0), Path(9, 0x01, modes: 2)],
            [Source(0), Signal(1), Source(1920), Signal(9)],
            NameOf,
            Virtual)!.Value;

        Assert.Equal([9u, 1u], plan.Paths.Select(p => p.SourceAdapter.Low));
        Assert.Equal([0, -1920], plan.Paths.Select(p => plan.Modes[(int)p.SourceModeIndex].PositionX));
    }

    // ---------- imagem e mouse ----------

    [Fact]
    public void Follow_PrefersTheSessionMonitorAndThenThePrimary()
    {
        var tv = new DisplayInfo(0, "DISPLAY1", 1920, 1080, -1920, 0, false);
        var other = new DisplayInfo(1, "DISPLAY2", 1280, 720, 1920, 0, false);
        var primary = new DisplayInfo(2, "DISPLAY9", 1920, 1080, 0, 0, true);

        Assert.Equal("DISPLAY1", DisplaySelection.Follow([tv, other, primary], Tv)!.Name);
        Assert.Equal("DISPLAY9", DisplaySelection.Follow([other, primary], Tv)!.Name);
        Assert.Equal("DISPLAY2", DisplaySelection.Follow([other], Tv)!.Name);
        Assert.Null(DisplaySelection.Follow([], Tv));
    }
}
