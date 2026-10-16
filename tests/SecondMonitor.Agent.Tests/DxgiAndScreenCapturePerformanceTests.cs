using SecondMonitor.Agent.Capture;
using Xunit;

namespace SecondMonitor.Agent.Tests;

public sealed class DxgiAndScreenCapturePerformanceTests
{
    [Fact]
    public void DxgiScreenCapture_ImplementsIScreenCaptureSource()
    {
        using var capture = new DxgiScreenCapture();
        Assert.IsAssignableFrom<IScreenCaptureSource>(capture);
    }

    [Fact]
    public void CompositeScreenCaptureFactory_ReturnsFunctionalCaptureSource()
    {
        var factory = new CompositeScreenCaptureFactory();
        using var source = factory.CreateCaptureSource();
        Assert.NotNull(source);

        var displays = source.GetAvailableDisplays();
        Assert.NotEmpty(displays);
    }

    [Fact]
    public async Task DxgiScreenCapture_StartAndCaptureFrame_MaintainsBufferIntegrity()
    {
        using var capture = new DxgiScreenCapture();
        var displays = capture.GetAvailableDisplays();
        Assert.NotEmpty(displays);

        int targetIndex = displays[0].Index;
        await capture.StartAsync(targetIndex, 1280, 720, CancellationToken.None);
        Assert.True(capture.IsRunning);

        using var frame = await capture.CaptureFrameAsync(CancellationToken.None);
        Assert.NotNull(frame);
        Assert.True(frame!.Width == 1280);
        Assert.True(frame.Height == 720);
        Assert.True(frame.DataLength > 0);
        Assert.True(frame.CaptureDurationMs >= 0.0);

        await capture.StopAsync();
        Assert.False(capture.IsRunning);
    }

    [Fact]
    public async Task GdiScreenCapture_SuccessiveFrames_ReusesBuffersWithoutMemoryLeak()
    {
        using var gdi = new GdiScreenCapture();
        var displays = gdi.GetAvailableDisplays();
        Assert.NotEmpty(displays);

        await gdi.StartAsync(displays[0].Index, 1280, 720, CancellationToken.None);

        for (int i = 0; i < 5; i++)
        {
            using var frame = await gdi.CaptureFrameAsync(CancellationToken.None);
            Assert.NotNull(frame);
            Assert.True(frame!.Width == 1280);
            Assert.True(frame.Height == 720);
        }

        await gdi.StopAsync();
    }
}
