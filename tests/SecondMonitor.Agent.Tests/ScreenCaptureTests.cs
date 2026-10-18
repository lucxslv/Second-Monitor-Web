using System.Threading;
using System.Threading.Tasks;
using SecondMonitor.Agent.Capture;
using Xunit;

namespace SecondMonitor.Agent.Tests;

public class ScreenCaptureTests
{
    [Fact]
    public async Task GetAvailableDisplays_ShouldReturnAtLeastPrimaryMonitor()
    {
        var factory = new CompositeScreenCaptureFactory();
        await using var capture = factory.CreateCaptureSource();

        var displays = capture.GetAvailableDisplays();
        Assert.NotEmpty(displays);
        Assert.Contains(displays, d => d.IsPrimary && d.Width > 0 && d.Height > 0);
    }

    [Fact]
    public async Task CaptureFrameAsync_WhenIdleOrStopped_ShouldReturnNull_AndCaptureWhenStarted()
    {
        var factory = new CompositeScreenCaptureFactory();
        await using var capture = factory.CreateCaptureSource();

        // Idle before StartAsync: must not capture
        var idleFrame = await capture.CaptureFrameAsync(CancellationToken.None);
        Assert.Null(idleFrame);

        await capture.StartAsync(0, 1280, 720, CancellationToken.None);
        using var frame = await capture.CaptureFrameAsync(CancellationToken.None);

        Assert.NotNull(frame);
        Assert.Equal(1280, frame!.Width);
        Assert.Equal(720, frame.Height);
        Assert.True(frame.DataLength >= 1280 * 720 * 3);
        Assert.True(frame.CaptureDurationMs >= 0);

        await capture.StopAsync();

        // Idle after StopAsync: must not capture
        var stoppedFrame = await capture.CaptureFrameAsync(CancellationToken.None);
        Assert.Null(stoppedFrame);
    }

    [Fact]
    public async Task CaptureFrameAsync_SuccessiveFrames_MaintainsIntegrity()
    {
        var factory = new CompositeScreenCaptureFactory();
        await using var capture = factory.CreateCaptureSource();

        await capture.StartAsync(0, 800, 600, CancellationToken.None);

        for (int i = 0; i < 3; i++)
        {
            using var frame = await capture.CaptureFrameAsync(CancellationToken.None);
            Assert.NotNull(frame);
            Assert.Equal(800, frame!.Width);
            Assert.Equal(600, frame.Height);
            Assert.True(frame.DataLength >= 800 * 600 * 3);

            int nonZero = 0;
            for (int b = 0; b < frame.DataLength; b++)
            {
                if (frame.Buffer[b] != 0) nonZero++;
            }
            Assert.True(nonZero > 0, $"Frame {i} was completely black (nonZero == 0 out of {frame.DataLength})!");
        }

        await capture.StopAsync();
    }
}
