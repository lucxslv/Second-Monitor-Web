using SecondMonitor.Agent.Streaming;
using Xunit;

namespace SecondMonitor.Agent.Tests;

public sealed class AdaptiveQualityControllerTests
{
    [Fact]
    public void Controller_InitializesAtBalancedProfile()
    {
        var controller = new AdaptiveQualityController();

        Assert.Equal(QualityProfileLevel.Balanced, controller.CurrentProfile.Level);
        Assert.Equal(7500, controller.CurrentProfile.TargetBitrateKbps);
        Assert.Equal(30, controller.CurrentProfile.TargetFps);
    }

    [Fact]
    public void ProcessMetricsSample_WithHighPacketLoss_StepsDownImmediately()
    {
        var controller = new AdaptiveQualityController();
        QualityEvaluationResult? lastResult = null;
        controller.OnQualityProfileChanged += r => lastResult = r;

        // Amostra inicial
        controller.ProcessMetricsSample(new ClientMetricsSample(
            RttMs: 30, JitterMs: 5, PacketsLost: 0, PacketsReceived: 100,
            FramesDecoded: 100, FramesDropped: 0, RenderedFps: 30, AvgDecodeTimeMs: 2));

        // Amostra com 10% de perda (10 perdidos de 100)
        var result = controller.ProcessMetricsSample(new ClientMetricsSample(
            RttMs: 40, JitterMs: 8, PacketsLost: 10, PacketsReceived: 190,
            FramesDecoded: 180, FramesDropped: 2, RenderedFps: 29, AvgDecodeTimeMs: 3));

        Assert.True(result.ProfileChanged);
        Assert.Equal(QualityProfileLevel.Low, result.CurrentProfile.Level);
        Assert.Equal(5000, result.CurrentProfile.TargetBitrateKbps);
        Assert.Equal(QualityProfileLevel.Low, controller.CurrentProfile.Level);
        Assert.NotNull(lastResult);
    }

    [Fact]
    public void ProcessMetricsSample_WithHighRtt_StepsDownImmediately()
    {
        var controller = new AdaptiveQualityController();

        // Amostra inicial
        controller.ProcessMetricsSample(new ClientMetricsSample(
            RttMs: 30, JitterMs: 5, PacketsLost: 0, PacketsReceived: 100,
            FramesDecoded: 100, FramesDropped: 0, RenderedFps: 30, AvgDecodeTimeMs: 2));

        // RTT muito alto (> 180 ms)
        var result = controller.ProcessMetricsSample(new ClientMetricsSample(
            RttMs: 220, JitterMs: 15, PacketsLost: 0, PacketsReceived: 200,
            FramesDecoded: 200, FramesDropped: 0, RenderedFps: 30, AvgDecodeTimeMs: 2));

        Assert.True(result.ProfileChanged);
        Assert.Equal(QualityProfileLevel.Low, result.CurrentProfile.Level);
    }

    [Fact]
    public void ProcessMetricsSample_AtConstrainedMinimum_ClampsAndDoesNotUnderflow()
    {
        var controller = new AdaptiveQualityController();
        controller.Reset(QualityProfileLevel.Constrained);

        controller.ProcessMetricsSample(new ClientMetricsSample(
            RttMs: 30, JitterMs: 5, PacketsLost: 0, PacketsReceived: 100,
            FramesDecoded: 100, FramesDropped: 0, RenderedFps: 20, AvgDecodeTimeMs: 2));

        var result = controller.ProcessMetricsSample(new ClientMetricsSample(
            RttMs: 300, JitterMs: 90, PacketsLost: 50, PacketsReceived: 150,
            FramesDecoded: 120, FramesDropped: 30, RenderedFps: 10, AvgDecodeTimeMs: 15));

        Assert.False(result.ProfileChanged);
        Assert.Equal(QualityProfileLevel.Constrained, controller.CurrentProfile.Level);
    }

    [Fact]
    public void ProcessMetricsSample_RequiresFourConsecutiveCleanWindowsToStepUp()
    {
        // Review Focus #1: Prevenção de Oscilação Rápida (Ping-Pong)
        // Nota: com a estabilização anti-oscilação, a promoção agora requer 4
        // janelas limpas consecutivas (era 3) e thresholds mais rigorosos
        // (RTT < 60ms, Jitter < 50ms).
        var controller = new AdaptiveQualityController();
        controller.Reset(QualityProfileLevel.Balanced);

        // Amostra 0
        controller.ProcessMetricsSample(new ClientMetricsSample(
            RttMs: 30, JitterMs: 5, PacketsLost: 0, PacketsReceived: 100,
            FramesDecoded: 100, FramesDropped: 0, RenderedFps: 30, AvgDecodeTimeMs: 2));

        // Janela limpa 1
        var r1 = controller.ProcessMetricsSample(new ClientMetricsSample(
            RttMs: 32, JitterMs: 4, PacketsLost: 0, PacketsReceived: 200,
            FramesDecoded: 200, FramesDropped: 0, RenderedFps: 30, AvgDecodeTimeMs: 2));
        Assert.False(r1.ProfileChanged);
        Assert.Equal(QualityProfileLevel.Balanced, controller.CurrentProfile.Level);

        // Janela limpa 2
        var r2 = controller.ProcessMetricsSample(new ClientMetricsSample(
            RttMs: 29, JitterMs: 3, PacketsLost: 0, PacketsReceived: 300,
            FramesDecoded: 300, FramesDropped: 0, RenderedFps: 30, AvgDecodeTimeMs: 2));
        Assert.False(r2.ProfileChanged);
        Assert.Equal(QualityProfileLevel.Balanced, controller.CurrentProfile.Level);

        // Janela limpa 3
        var r3 = controller.ProcessMetricsSample(new ClientMetricsSample(
            RttMs: 28, JitterMs: 4, PacketsLost: 0, PacketsReceived: 400,
            FramesDecoded: 400, FramesDropped: 0, RenderedFps: 30, AvgDecodeTimeMs: 2));
        Assert.False(r3.ProfileChanged);
        Assert.Equal(QualityProfileLevel.Balanced, controller.CurrentProfile.Level);

        // Janela limpa 4 -> deve promover para High (P4)
        var r4 = controller.ProcessMetricsSample(new ClientMetricsSample(
            RttMs: 28, JitterMs: 4, PacketsLost: 0, PacketsReceived: 500,
            FramesDecoded: 500, FramesDropped: 0, RenderedFps: 30, AvgDecodeTimeMs: 2));
        Assert.True(r4.ProfileChanged);
        Assert.Equal(QualityProfileLevel.High, r4.CurrentProfile.Level);
    }

    [Fact]
    public void ProcessMetricsSample_JitterSpikeResetsCleanWindowsCounter()
    {
        var controller = new AdaptiveQualityController();
        controller.Reset(QualityProfileLevel.Balanced);

        controller.ProcessMetricsSample(new ClientMetricsSample(
            RttMs: 30, JitterMs: 5, PacketsLost: 0, PacketsReceived: 100,
            FramesDecoded: 100, FramesDropped: 0, RenderedFps: 30, AvgDecodeTimeMs: 2));

        // Janela 1 limpa
        controller.ProcessMetricsSample(new ClientMetricsSample(
            RttMs: 30, JitterMs: 5, PacketsLost: 0, PacketsReceived: 200,
            FramesDecoded: 200, FramesDropped: 0, RenderedFps: 30, AvgDecodeTimeMs: 2));

        // Janela 2 com RTT moderado (110 ms > 80 ms de tolerância de subida) -> zera acumulador sem rebaixar
        var r2 = controller.ProcessMetricsSample(new ClientMetricsSample(
            RttMs: 110, JitterMs: 10, PacketsLost: 0, PacketsReceived: 300,
            FramesDecoded: 300, FramesDropped: 0, RenderedFps: 30, AvgDecodeTimeMs: 2));
        Assert.False(r2.ProfileChanged);

        // Janela 3 limpa
        var r3 = controller.ProcessMetricsSample(new ClientMetricsSample(
            RttMs: 30, JitterMs: 5, PacketsLost: 0, PacketsReceived: 400,
            FramesDecoded: 400, FramesDropped: 0, RenderedFps: 30, AvgDecodeTimeMs: 2));
        // Ainda não deve subir porque o contador foi resetado na janela 2
        Assert.False(r3.ProfileChanged);
        Assert.Equal(QualityProfileLevel.Balanced, controller.CurrentProfile.Level);
    }

    [Fact]
    public void Controller_ResetToUltra_Configures1080p60WithHighBitrate()
    {
        var controller = new AdaptiveQualityController();
        controller.Reset(QualityProfileLevel.Ultra);

        Assert.Equal(QualityProfileLevel.Ultra, controller.CurrentProfile.Level);
        Assert.Equal(1920, controller.CurrentProfile.TargetWidth);
        Assert.Equal(1080, controller.CurrentProfile.TargetHeight);
        Assert.Equal(60, controller.CurrentProfile.TargetFps);
        Assert.True(controller.CurrentProfile.TargetBitrateKbps >= 10000);
    }

    /// <summary>Uma amostra por segundo, com os contadores acumulados como o cliente envia.</summary>
    private sealed class SampleFeed
    {
        private long _received;
        private long _lost;

        public ClientMetricsSample Next(long newlyLost = 0)
        {
            _received += 1500;
            _lost += newlyLost;
            return new ClientMetricsSample(
                RttMs: 4, JitterMs: 3, PacketsLost: _lost, PacketsReceived: _received,
                FramesDecoded: _received / 25, FramesDropped: 0, RenderedFps: 60, AvgDecodeTimeMs: 3);
        }
    }

    [Fact]
    public void AfterLossAtALevel_ThatLevelIsHeldBackForTheHoldPeriod()
    {
        var controller = new AdaptiveQualityController();
        controller.Reset(QualityProfileLevel.Ultra);
        var feed = new SampleFeed();
        controller.ProcessMetricsSample(feed.Next());

        Assert.True(controller.ProcessMetricsSample(feed.Next(newlyLost: 150)).ProfileChanged);
        Assert.Equal(QualityProfileLevel.High, controller.CurrentProfile.Level);

        for (int i = 1; i < AdaptiveQualityController.BaseCeilingHoldWindows; i++)
        {
            Assert.False(controller.ProcessMetricsSample(feed.Next()).ProfileChanged);
        }

        Assert.True(controller.ProcessMetricsSample(feed.Next()).ProfileChanged);
        Assert.Equal(QualityProfileLevel.Ultra, controller.CurrentProfile.Level);
    }

    /// <summary>
    /// Padrao medido na sessao de jogo: rajada de ~150 pacotes perdidos a cada
    /// ~20 s (apagao do Wi-Fi do Chromebook). A qualidade precisa assentar abaixo
    /// do maximo em vez de voltar ao Ultra antes de cada apagao.
    /// </summary>
    [Fact]
    public void PeriodicWifiLossBursts_SettleBelowTheMaximumInsteadOfBouncingBack()
    {
        var controller = new AdaptiveQualityController();
        controller.Reset(QualityProfileLevel.Ultra);
        var feed = new SampleFeed();
        controller.ProcessMetricsSample(feed.Next());

        int secondsAtUltraInLastMinute = 0;
        for (int second = 1; second <= 300; second++)
        {
            // Nos logs o apagao so virava perda com bitrate alto: a fila do
            // roteador absorve ~0,7 s de video ate ~8 Mbps.
            bool outage = second % 20 == 0;
            bool queueOverflows = controller.CurrentProfile.TargetBitrateKbps > 8000;
            controller.ProcessMetricsSample(feed.Next(newlyLost: outage && queueOverflows ? 150 : 0));
            if (second > 240 && controller.CurrentProfile.Level == QualityProfileLevel.Ultra)
            {
                secondsAtUltraInLastMinute++;
            }
        }

        Assert.Equal(0, secondsAtUltraInLastMinute);
        Assert.True(controller.CurrentProfile.Level >= QualityProfileLevel.Balanced,
            $"nao deveria despencar alem de 1-2 degraus: {controller.CurrentProfile.Level}");
    }

    [Fact]
    public void ALossBurstSpanningTwoWindows_DropsOnlyOneLevel()
    {
        var controller = new AdaptiveQualityController();
        controller.Reset(QualityProfileLevel.Ultra);
        var feed = new SampleFeed();
        controller.ProcessMetricsSample(feed.Next());

        Assert.True(controller.ProcessMetricsSample(feed.Next(newlyLost: 150)).ProfileChanged);
        Assert.False(controller.ProcessMetricsSample(feed.Next(newlyLost: 120)).ProfileChanged);
        Assert.Equal(QualityProfileLevel.High, controller.CurrentProfile.Level);

        // Perda que continua depois da janela de espera e outro problema: desce de novo.
        for (int i = 2; i < AdaptiveQualityController.WindowsBetweenStepDowns; i++)
        {
            controller.ProcessMetricsSample(feed.Next());
        }
        Assert.True(controller.ProcessMetricsSample(feed.Next(newlyLost: 150)).ProfileChanged);
        Assert.Equal(QualityProfileLevel.Balanced, controller.CurrentProfile.Level);
    }

    [Fact]
    public void ALevelThatLosesPacketsRightAfterAPromotion_IsDroppedImmediately()
    {
        var controller = new AdaptiveQualityController();
        controller.Reset(QualityProfileLevel.Balanced);
        var feed = new SampleFeed();
        controller.ProcessMetricsSample(feed.Next());
        for (int i = 0; i < AdaptiveQualityController.CleanWindowsToStepUp; i++)
        {
            controller.ProcessMetricsSample(feed.Next());
        }
        Assert.Equal(QualityProfileLevel.High, controller.CurrentProfile.Level);

        Assert.True(controller.ProcessMetricsSample(feed.Next(newlyLost: 150)).ProfileChanged);
        Assert.Equal(QualityProfileLevel.Balanced, controller.CurrentProfile.Level);
    }

    [Fact]
    public void ConsecutivePromotions_AreSpacedByTheMinimumInterval()
    {
        var controller = new AdaptiveQualityController();
        controller.Reset(QualityProfileLevel.Low);
        var feed = new SampleFeed();
        controller.ProcessMetricsSample(feed.Next());

        var changesAt = new List<int>();
        for (int window = 1; window <= 40; window++)
        {
            if (controller.ProcessMetricsSample(feed.Next()).ProfileChanged) changesAt.Add(window);
        }

        Assert.Equal(new[] { 4, 14, 24 }, changesAt);
        Assert.Equal(QualityProfileLevel.Ultra, controller.CurrentProfile.Level);
    }

    [Fact]
    public void Reset_ForgetsTheBackoff()
    {
        var controller = new AdaptiveQualityController();
        controller.Reset(QualityProfileLevel.High);
        var feed = new SampleFeed();
        controller.ProcessMetricsSample(feed.Next());
        controller.ProcessMetricsSample(feed.Next(newlyLost: 150));
        controller.ProcessMetricsSample(feed.Next(newlyLost: 150));

        controller.Reset(QualityProfileLevel.Balanced);
        controller.ProcessMetricsSample(feed.Next());
        for (int i = 1; i < AdaptiveQualityController.CleanWindowsToStepUp; i++)
        {
            controller.ProcessMetricsSample(feed.Next());
        }

        Assert.True(controller.ProcessMetricsSample(feed.Next()).ProfileChanged);
    }
}
