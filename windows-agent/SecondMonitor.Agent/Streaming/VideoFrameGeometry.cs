namespace SecondMonitor.Agent.Streaming;

/// <summary>
/// Tamanho do quadro que o encoder VP8 realmente envia, a partir do tamanho
/// pedido pelo cliente. A largura é alinhada para baixo a múltiplos de 16 e a
/// altura a número par; o que passa disso é CORTADO na conversão para I420
/// (não reescalado). Ex.: 1366 x 768 sai como 1360 x 768 — os 6 px da direita
/// da tela não chegam ao cliente.
///
/// Quem traduz coordenadas do vídeo de volta para a tela precisa saber disso:
/// o clique na borda direita do vídeo corresponde a 1360/1366 da largura da
/// tela, não à borda dela.
/// </summary>
public static class VideoFrameGeometry
{
    public static int AlignEncodeWidth(int width) => Math.Max(320, (width / 16) * 16);

    public static int AlignEncodeHeight(int height) => Math.Max(240, (height / 2) * 2);

    /// <summary>
    /// Fração da largura capturada que aparece no vídeo (1.0 = tudo).
    /// </summary>
    public static double VisibleFractionX(int captureWidth)
    {
        if (captureWidth <= 0)
        {
            return 1.0;
        }

        return Math.Min(1.0, (double)AlignEncodeWidth(captureWidth) / captureWidth);
    }

    /// <summary>
    /// Fração da altura capturada que aparece no vídeo (1.0 = tudo).
    /// </summary>
    public static double VisibleFractionY(int captureHeight)
    {
        if (captureHeight <= 0)
        {
            return 1.0;
        }

        return Math.Min(1.0, (double)AlignEncodeHeight(captureHeight) / captureHeight);
    }
}
