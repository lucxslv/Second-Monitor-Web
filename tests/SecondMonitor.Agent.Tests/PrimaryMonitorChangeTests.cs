using SecondMonitor.Agent.Capture;
using SecondMonitor.Agent.Streaming;
using SecondMonitor.Agent.VirtualDisplay;
using Xunit;

namespace SecondMonitor.Agent.Tests;

/// <summary>
/// O monitor principal do Windows é escolha do usuário e muda a qualquer hora.
/// Aqui o virtual (DISPLAY3) é o principal e o físico (DISPLAY1) é o segundo,
/// o arranjo em que a transmissão ficava lenta ou ia para a tela errada.
/// </summary>
public sealed class PrimaryMonitorChangeTests
{
    private static readonly DisplayInfo Physical = new(0, "DISPLAY1", 1920, 1080, -1920, 0, false);
    private static readonly DisplayInfo VirtualPrimary = new(1, "DISPLAY3", 1366, 768, 0, 0, true);

    private static bool IsVirtual(string name) => DisplaySelection.SameDevice(name, "DISPLAY3");

    private static DxgiOutputCandidate Output(uint adapter, uint output, string name, int x, int y, int w, int h, bool attached = true) =>
        new(adapter, output, @"\\.\" + name, attached, x, y, w, h);

    // ---------- saída DXGI ----------

    [Fact]
    public void MatchOutput_PrimaryOnAnotherAdapter_IsFoundByDeviceName()
    {
        var match = DisplaySelection.MatchOutput(
            [Output(0, 0, "DISPLAY1", -1920, 0, 1920, 1080), Output(1, 0, "DISPLAY3", 0, 0, 1366, 768)],
            VirtualPrimary);

        Assert.Equal((1u, 0u), (match!.Value.Adapter, match.Value.Output));
    }

    [Fact]
    public void MatchOutput_WithoutMatch_DoesNotAssumeTheFirstOutputIsThePrimary()
    {
        Assert.Null(DisplaySelection.MatchOutput([Output(0, 0, "DISPLAY1", -1920, 0, 1920, 1080)], VirtualPrimary));
    }

    [Fact]
    public void MatchOutput_ByPosition_RequiresTheSameSizeAndAnAttachedOutput()
    {
        Assert.Null(DisplaySelection.MatchOutput([Output(0, 0, "DISPLAY9", 0, 0, 1920, 1080)], VirtualPrimary));
        Assert.Null(DisplaySelection.MatchOutput([Output(0, 0, "DISPLAY3", 0, 0, 1366, 768, attached: false)], VirtualPrimary));
        Assert.NotNull(DisplaySelection.MatchOutput([Output(0, 0, "DISPLAY9", 0, 0, 1366, 768)], VirtualPrimary));
    }

    // ---------- monitor capturado ----------

    [Fact]
    public void Choose_WhenIndexIsGone_PrefersTheVirtualDisplayEvenIfPrimary()
    {
        Assert.Equal("DISPLAY3", DisplaySelection.Choose([Physical, VirtualPrimary], 7, IsVirtual).Name);
        Assert.Equal("DISPLAY1", DisplaySelection.Choose([Physical, VirtualPrimary], 0, IsVirtual).Name);
    }

    // ---------- monitor virtual na topologia ----------

    [Fact]
    public void FindAttachedVirtualDisplay_WhenVirtualIsPrimary_ReturnsItAndNotThePhysicalOne()
    {
        var found = Win32DisplayTopologyConfigurator.FindAttachedVirtualDisplay([Physical], [Physical, VirtualPrimary], IsVirtual);
        Assert.Equal("DISPLAY3", found!.Name);
    }

    [Fact]
    public void FindAttachedVirtualDisplay_WithTwoPhysicalMonitors_ReturnsNull()
    {
        var second = new DisplayInfo(1, "DISPLAY2", 1920, 1080, 1920, 0, false);
        Assert.Null(Win32DisplayTopologyConfigurator.FindAttachedVirtualDisplay([Physical, second], [Physical, second], IsVirtual));
    }

    [Fact]
    public void PlanPosition_KeepsAPrimaryVirtualDisplayAtTheOrigin()
    {
        var position = Win32DisplayTopologyConfigurator.PlanPosition(
            [Physical, VirtualPrimary], @"\\.\DISPLAY3", 1366, 768, VirtualDisplayPlacement.Right);
        Assert.Equal((0, 0), position);
    }

    [Fact]
    public void PlanPosition_PlacesASecondaryVirtualDisplayNextToThePrimary()
    {
        var primary = Physical with { BoundsX = 0, IsPrimary = true };
        var virtualDisplay = VirtualPrimary with { BoundsX = 1920, IsPrimary = false };
        Assert.Equal((0, 1080), Win32DisplayTopologyConfigurator.PlanPosition(
            [primary, virtualDisplay], "DISPLAY3", 1366, 768, VirtualDisplayPlacement.Below));
    }

    [Theory]
    [InlineData(30, 60)]  // não baixa o monitor para 30 Hz
    [InlineData(60, 60)]
    [InlineData(24, 144)] // 144 = 6 x 24
    [InlineData(45, 60)]  // sem múltiplo: a menor a partir de 60
    public void ChooseRefreshRate_WithParsecRates(int fps, int expected) =>
        Assert.Equal(expected, Win32DisplayTopologyConfigurator.ChooseRefreshRate(fps, [24, 30, 60, 144, 240]));

    [Fact]
    public void ChooseRefreshRate_WithoutModesOrAboveTheMaximum()
    {
        Assert.Equal(60, Win32DisplayTopologyConfigurator.ChooseRefreshRate(30, []));
        Assert.Equal(50, Win32DisplayTopologyConfigurator.ChooseRefreshRate(60, [24, 50]));
    }

    // ---------- volta do GDI ao DXGI ----------

    [Fact]
    public void RetryBackoff_GrowsUntilDxgiStaysHealthy()
    {
        var backoff = new DxgiRetryBackoff();
        Assert.Equal([500, 1000, 2000, 4000], Enumerable.Range(0, 4).Select(_ => backoff.Next()));

        backoff.OnImage(200); // entregou uma imagem, mas pode cair de novo
        Assert.Equal(8000, backoff.Next());
        Assert.Equal([16000, 30000, 30000], Enumerable.Range(0, 3).Select(_ => backoff.Next()));

        backoff.OnImage(DxgiRetryBackoff.StableMs);
        Assert.Equal(DxgiRetryBackoff.InitialMs, backoff.Next());
    }

    // ---------- carga ----------

    private sealed class Load
    {
        private long _decoded;
        public AdaptiveQualityController Controller { get; } = new();

        public Load() => Controller.Reset(QualityProfileLevel.High, 60);

        public void Windows(int count, double serverMs, double busy)
        {
            for (int i = 0; i < count; i++)
            {
                _decoded += 50;
                Controller.ProcessMetricsSample(new ClientMetricsSample(
                    RttMs: 5, JitterMs: 3, PacketsLost: 0, PacketsReceived: _decoded * 10,
                    FramesDecoded: _decoded, FramesDropped: 0, RenderedFps: 50, AvgDecodeTimeMs: 2,
                    ServerFrameTimeMs: serverMs, ServerBusyRatio: busy));
            }
        }
    }

    [Fact]
    public void SlowButIdleCapture_DoesNotLowerTheFpsCap()
    {
        var load = new Load();
        load.Windows(30, serverMs: 22, busy: 0.2);
        Assert.Equal(60, load.Controller.EffectiveFps);

        load.Windows(AdaptiveQualityController.ServerOverloadWindowsToLowerFps, serverMs: 22, busy: 0.95);
        Assert.Equal(45, load.Controller.EffectiveFps);
    }

    [Fact]
    public void SustainedPcLoad_GoesStraightToTheStepThatFitsAndBack()
    {
        var load = new Load();
        load.Windows(AdaptiveQualityController.ServerOverloadWindowsToLowerFps, serverMs: 46, busy: 0.95);
        Assert.Equal(60, load.Controller.EffectiveFps); // a primeira amostra só serve de base

        load.Windows(1, serverMs: 46, busy: 0.95);
        Assert.Equal(20, load.Controller.EffectiveFps);

        // Fim da carga: volta em 5 janelas, não nas 15 do decoder.
        int wait = AdaptiveQualityController.RelaxedWindowsToRaiseFps / AdaptiveQualityController.ServerRaiseSpeedup;
        load.Windows(wait - 1, serverMs: 6, busy: 0.3);
        Assert.Equal(20, load.Controller.EffectiveFps);
        load.Windows(1, serverMs: 6, busy: 0.3);
        Assert.Equal(60, load.Controller.EffectiveFps);
    }

    [Theory]
    [InlineData(28)] // 36 fps: o teto de 30 tiraria 6
    [InlineData(40)] // 25 fps: o teto de 20 tiraria 5
    public void PcLoadBetweenSteps_LeavesTheCapAlone(double serverMs)
    {
        var load = new Load();
        load.Windows(60, serverMs, busy: 0.95);
        Assert.Equal(60, load.Controller.EffectiveFps);
    }

    [Fact]
    public void PcSlightlyOverTheFrameTime_KeepsThe60FpsCap()
    {
        // 18 ms por quadro = 55 fps entregues: mais que os 45 do degrau de baixo.
        var load = new Load();
        load.Windows(120, serverMs: 18, busy: 0.98);
        Assert.Equal(60, load.Controller.EffectiveFps);
    }

    [Fact]
    public void CaptureSlowerThanEveryStep_LeavesTheCapAlone()
    {
        // Monitor desligado: ~90 ms por quadro. Nenhum teto muda isso, e um
        // teto baixo seguraria o fps depois de o monitor voltar.
        var load = new Load();
        load.Windows(60, serverMs: 93, busy: 0.95);
        Assert.Equal(60, load.Controller.EffectiveFps);
    }

    [Fact]
    public void ShortSlowPhaseMeasuredWhenTheTvCameBack_DoesNotLowerTheCap()
    {
        // Captura + codificação e ocupação, segundo a segundo (GPU fraca).
        (double Ms, double Busy)[] measured =
        [
            (101.6, 0.41), (74.3, 0.92), (98.5, 1.0), (18.0, 0.73), (16.6, 0.63), (36.1, 0.76), (182.3, 0.93),
            (172.9, 0.71), (32.0, 0.77), (11.8, 0.34), (15.9, 0.48), (10.3, 0.30), (20.9, 0.63), (9.8, 0.30),
        ];
        var load = new Load();
        load.Windows(5, serverMs: 7, busy: 0.4);
        foreach (var (ms, busy) in measured)
        {
            load.Windows(1, ms, busy);
            Assert.Equal(60, load.Controller.EffectiveFps);
        }
    }

    [Fact]
    public void IsolatedPcSpikes_DoNotHoldTheCapDown()
    {
        var load = new Load();
        load.Windows(AdaptiveQualityController.ServerOverloadWindowsToLowerFps + 1, serverMs: 22, busy: 0.95);
        Assert.Equal(45, load.Controller.EffectiveFps);

        // Um pico a cada 5 s entre janelas de 6 ms. Zerando a contagem no pico,
        // nunca haveria 15 folgadas seguidas.
        for (int i = 0; i < 5; i++)
        {
            load.Windows(4, serverMs: 6, busy: 0.3);
            load.Windows(1, serverMs: 22, busy: 0.7);
        }

        Assert.Equal(60, load.Controller.EffectiveFps);
    }

    [Fact]
    public void HalfTheWindowsTooSlowForTheUpperStep_KeepTheCap()
    {
        var load = new Load();
        load.Windows(AdaptiveQualityController.ServerOverloadWindowsToLowerFps + 1, serverMs: 22, busy: 0.95);
        for (int i = 0; i < 60; i++)
        {
            load.Windows(1, serverMs: 6, busy: 0.3);
            load.Windows(1, serverMs: 22, busy: 0.8);
        }

        Assert.Equal(45, load.Controller.EffectiveFps);
    }

    [Fact]
    public void RestoreFps_AfterAnotherMonitorTakesOver_DoesNotWaitForTheRelaxedWindows()
    {
        var load = new Load();
        load.Windows(12, serverMs: 46, busy: 0.95);
        Assert.True(load.Controller.EffectiveFps < 60);

        var profile = load.Controller.CurrentProfile;
        load.Controller.RestoreFps();
        Assert.Equal((60, profile), (load.Controller.EffectiveFps, load.Controller.CurrentProfile));

        load.Windows(5, serverMs: 4, busy: 0.2);
        Assert.Equal(60, load.Controller.EffectiveFps);
    }
}
