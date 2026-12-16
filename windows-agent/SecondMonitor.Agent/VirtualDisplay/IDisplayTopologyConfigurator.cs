using SecondMonitor.Agent.Capture;

namespace SecondMonitor.Agent.VirtualDisplay;

public interface IDisplayTopologyConfigurator
{
    Task<DisplayInfo?> ConfigureAndLocateVirtualDisplayAsync(
        IReadOnlyList<DisplayInfo> previousDisplays,
        int width,
        int height,
        int refreshRateHz,
        VirtualDisplayPlacement placement,
        CancellationToken ct);

    Task DetachDisplayAsync(string deviceName, CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>
    /// PC sem monitor: se o Windows deixou a saída vazia na área de trabalho
    /// depois que <paramref name="display"/> entrou, tira ela e faz dele o
    /// principal. Devolve o monitor na posição final.
    /// </summary>
    Task<DisplayInfo> DropEmptyOutputsAsync(DisplayInfo display, CancellationToken ct) => Task.FromResult(display);
}
