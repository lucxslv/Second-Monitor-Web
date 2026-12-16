namespace SecondMonitor.Agent.Capture;

public interface IScreenCaptureSource : IAsyncDisposable, IDisposable
{
    bool IsRunning { get; }

    /// <summary>Monitor e método do último quadro ("DISPLAY1 DXGI"), para as métricas.</summary>
    string? ActiveSource => null;

    IReadOnlyList<DisplayInfo> GetAvailableDisplays();
    Task StartAsync(int displayIndex, int targetWidth, int targetHeight, CancellationToken ct);
    ValueTask<RawFrame?> CaptureFrameAsync(CancellationToken ct);

    /// <summary>
    /// Próximo quadro para o encoder, esperando até <paramref name="maxWaitMs"/>
    /// por uma mudança na tela ou no cursor. Devolve <see cref="RawFrame.Unchanged"/>
    /// quando nada mudou (o quadro anterior continua valendo) e null quando não
    /// há captura. Fontes sem aviso de mudança entregam sempre o quadro inteiro.
    /// </summary>
    ValueTask<RawFrame?> WaitForFrameAsync(int maxWaitMs, CancellationToken ct) => CaptureFrameAsync(ct);
    ValueTask StopAsync();
}
