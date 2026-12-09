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
        public void ProcessMetricsSample_RequiresThreeConsecutiveCleanWindowsToStepUp()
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
}
