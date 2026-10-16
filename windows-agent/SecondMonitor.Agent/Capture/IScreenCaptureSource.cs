namespace SecondMonitor.Agent.Capture;

public interface IScreenCaptureSource : IAsyncDisposable, IDisposable
{
    bool IsRunning { get; }
    IReadOnlyList<DisplayInfo> GetAvailableDisplays();
    Task StartAsync(int displayIndex, int targetWidth, int targetHeight, CancellationToken ct);
    ValueTask<RawFrame?> CaptureFrameAsync(CancellationToken ct);
    ValueTask StopAsync();
}
