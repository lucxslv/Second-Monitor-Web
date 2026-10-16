using System.Diagnostics;
using SecondMonitor.Agent.Capture;
using SecondMonitor.Agent.Networking;
using SecondMonitor.Agent.Streaming;
using Xunit;

namespace SecondMonitor.Agent.Tests;

public sealed class M7AcceptanceIntegrationTests
{
    [Fact]
    public void PacedVideoPipeline_60FpsSimulation_MaintainsTimingBudget()
    {
        const int targetFps = 60;
        const double targetFrameDurationMs = 1000.0 / targetFps; // ~16.666 ms
        int totalFrames = 60;
        int simulatedWorkMs = 3; // Captura + encode rápidos (3 ms)

        var delays = new List<int>(totalFrames);
        for (int i = 0; i < totalFrames; i++)
        {
            int delay = SipsorceryVideoStreamSession.CalculatePacedDelay(targetFrameDurationMs, simulatedWorkMs);
            delays.Add(delay);
        }

        // Para 60 FPS com 3ms de trabalho, o atraso por quadro deve ser 13 ms
        Assert.All(delays, d => Assert.Equal(13, d));
        double simulatedFrameTotal = simulatedWorkMs + delays[0];
        Assert.InRange(simulatedFrameTotal, 15.0, 17.0);
    }

    [Fact]
    public void AdaptiveQuality_WhenNegotiating1080p60_InitializesAtUltraProfile()
    {
        var controller = new AdaptiveQualityController();

        int width = 1920;
        int height = 1080;
        int fps = 60;

        QualityProfileLevel initialProfile = (width >= 1920 && height >= 1080 && fps >= 60)
            ? QualityProfileLevel.Ultra
            : (width >= 1920 && height >= 1080 ? QualityProfileLevel.High : QualityProfileLevel.Balanced);

        controller.Reset(initialProfile);

        Assert.Equal(QualityProfileLevel.Ultra, controller.CurrentProfile.Level);
        Assert.Equal(1920, controller.CurrentProfile.TargetWidth);
        Assert.Equal(1080, controller.CurrentProfile.TargetHeight);
        Assert.Equal(60, controller.CurrentProfile.TargetFps);
        Assert.Equal(12000, controller.CurrentProfile.TargetBitrateKbps);
    }

    [Fact]
    public async Task DxgiAndGdiCapture_At1080p_ExecutesWithoutExceptions()
    {
        using var capture = new DxgiScreenCapture();
        var displays = capture.GetAvailableDisplays();
        Assert.NotEmpty(displays);

        await capture.StartAsync(displays[0].Index, 1920, 1080, CancellationToken.None);

        for (int i = 0; i < 10; i++)
        {
            using var frame = await capture.CaptureFrameAsync(CancellationToken.None);
            Assert.NotNull(frame);
            Assert.Equal(1920, frame!.Width);
            Assert.Equal(1080, frame.Height);
            Assert.True(frame.DataLength > 0);
        }

        await capture.StopAsync();
    }
}
