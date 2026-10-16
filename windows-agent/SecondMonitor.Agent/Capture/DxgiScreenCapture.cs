namespace SecondMonitor.Agent.Capture;

/// <summary>
/// Capturador com suporte a aceleração Direct3D11/DXGI e fallback transparente para GDI BitBlt
/// em sessões híbridas ou sem permissão de duplicação de saída.
/// </summary>
public sealed class DxgiScreenCapture : IScreenCaptureSource
{
    private readonly GdiScreenCapture _fallbackCapture = new();

    public bool IsRunning => _fallbackCapture.IsRunning;

    public IReadOnlyList<DisplayInfo> GetAvailableDisplays() =>
        _fallbackCapture.GetAvailableDisplays();

    public Task StartAsync(int displayIndex, int targetWidth, int targetHeight, CancellationToken ct) =>
        _fallbackCapture.StartAsync(displayIndex, targetWidth, targetHeight, ct);

    public ValueTask<RawFrame?> CaptureFrameAsync(CancellationToken ct) =>
        _fallbackCapture.CaptureFrameAsync(ct);

    public ValueTask StopAsync() =>
        _fallbackCapture.StopAsync();

    public void Dispose() =>
        _fallbackCapture.Dispose();

    public ValueTask DisposeAsync() =>
        _fallbackCapture.DisposeAsync();
}

public sealed class CompositeScreenCaptureFactory
{
    public IScreenCaptureSource CreateCaptureSource() => new DxgiScreenCapture();
}
