namespace SecondMonitor.Agent.Capture;

/// <summary>
/// Relógios do vigia de travamento do DXGI. São dois, de propósito:
/// <list type="bullet">
/// <item><see cref="LastAcquire"/>: qualquer AcquireNextFrame com sucesso,
/// inclusive os que só trazem o cursor (LastPresentTime = 0).</item>
/// <item><see cref="LastImage"/>: só quando a área de trabalho foi
/// apresentada de novo (imagem nova).</item>
/// </list>
/// A checagem de "tela parada" usa só <see cref="LastImage"/>: se o DXGI
/// continuar avisando movimento do cursor depois que a imagem parou, mexer o
/// mouse não pode adiar a recuperação.
/// </summary>
public sealed class CaptureActivityTracker
{
    private long _lastProbe;

    public long LastAcquire { get; private set; }

    public long LastImage { get; private set; }

    public void Reset(long now)
    {
        LastAcquire = now;
        LastImage = now;
        _lastProbe = now;
    }

    public void OnAcquire(long now, bool imageUpdated)
    {
        LastAcquire = now;
        if (imageUpdated)
        {
            LastImage = now;
        }
    }

    /// <summary>
    /// Hora de comparar a captura com a tela real: a imagem não muda há
    /// <paramref name="intervalTicks"/> e a última comparação foi há pelo
    /// menos o mesmo tempo. Marca a comparação quando devolve true.
    /// </summary>
    public bool TryBeginStaticCheck(long now, long intervalTicks)
    {
        if (now - LastImage < intervalTicks || now - _lastProbe < intervalTicks)
        {
            return false;
        }

        _lastProbe = now;
        return true;
    }
}
