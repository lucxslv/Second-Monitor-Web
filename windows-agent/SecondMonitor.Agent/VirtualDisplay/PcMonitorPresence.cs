using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SecondMonitor.Agent.VirtualDisplay;

/// <summary>
/// Se o PC tem mesmo um monitor ligado. Com a TV ou o monitor desligado o
/// Windows segue mostrando a área de trabalho numa saída vazia, e sem o vsync de
/// um monitor o DWM desenha a tela só ~11 vezes por segundo (medido: 93 ms entre
/// composições). O DXGI não recebe nenhuma imagem e o GDI espera cada
/// composição, então nenhum ajuste na captura passa desse ritmo.
/// </summary>
public interface IPcMonitorPresence
{
    /// <summary>Há um monitor de verdade (não virtual) ligado, esteja ou não na área de trabalho.</summary>
    bool IsRealMonitorConnected();

    /// <summary>
    /// O PC está sem monitor E o Windows desenha a tela devagar. A segunda parte
    /// protege o monitor que funciona sem o Windows detectar (VGA antigo,
    /// adaptador sem EDID): nele a composição segue no ritmo normal. Pode
    /// bloquear por algumas composições.
    /// </summary>
    bool IsDesktopStalled();
}

public sealed class Win32PcMonitorPresence : IPcMonitorPresence
{
    /// <summary>Intervalo entre composições a partir do qual a tela conta como lenta (um monitor de 24 Hz dá 42 ms).</summary>
    internal const double SlowCompositionMs = 60;
    private const int CompositionSamples = 3;

    public bool IsRealMonitorConnected() => IsRealMonitorConnected(DisplayPaths.ReadTargets(activeOnly: false));

    public bool IsDesktopStalled() =>
        IsDesktopWithoutMonitor(DisplayPaths.ReadTargets(activeOnly: true)) &&
        !IsRealMonitorConnected() &&
        MeasureCompositionIntervalMs() >= SlowCompositionMs;

    /// <summary>A área de trabalho está só em saídas sem monitor ligado.</summary>
    internal static bool IsDesktopWithoutMonitor(IReadOnlyList<DisplayTarget> targets)
    {
        var active = targets.Where(t => t.IsActive).ToList();
        return active.Count > 0 && active.All(t => !t.IsConnected);
    }

    internal static bool IsRealMonitorConnected(IReadOnlyList<DisplayTarget> targets) =>
        targets.Any(t => t.IsConnected && !t.IsVirtual);

    /// <summary>Tempo entre duas composições do DWM.</summary>
    internal static double MeasureCompositionIntervalMs()
    {
        var samples = new double[CompositionSamples];
        try
        {
            if (DwmFlush() != 0) // começa a contar logo depois de uma composição
            {
                return 0;
            }

            for (int i = 0; i < samples.Length; i++)
            {
                long start = Stopwatch.GetTimestamp();
                if (DwmFlush() != 0)
                {
                    return 0;
                }

                samples[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return 0; // sem como medir: não conta como lenta
        }

        Array.Sort(samples);
        return samples[samples.Length / 2];
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();
}
