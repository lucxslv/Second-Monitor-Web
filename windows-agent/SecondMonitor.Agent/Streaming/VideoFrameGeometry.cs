namespace SecondMonitor.Agent.Streaming;

/// <summary>
/// Tamanho do quadro que o encoder VP8 realmente envia, a partir do tamanho
/// pedido pelo cliente. A largura é alinhada para baixo a múltiplos de 16 e a
/// altura a número par; o que passa disso é CORTADO na conversão para I420
/// (não reescalado). Ex.: 1366 x 768 sai como 1360 x 768 — os 6 px da direita
/// da tela não chegam ao cliente.
///
/// É o caminho da 1.0.3, estável no Chromebook. Completar a largura para cima
/// (1366 -> 1376, sobra escondida pelo cliente) e mandar 1366 exato
/// congelaram o vídeo no primeiro quadro no Chromebook; não voltar a isso sem
/// testar lá.
///
/// Quem traduz coordenadas do vídeo de volta para a tela precisa saber disso:
/// o clique na borda direita do vídeo corresponde a 1360/1366 da largura da
/// tela, não à borda dela.
/// </summary>
public static class VideoFrameGeometry
{
    public const int MinWidth = 320;
    public const int MinHeight = 240;

    /// <summary>Maior tamanho aceito do cliente (4K). Acima disso o encoder em CPU não acompanha.</summary>
    public const int MaxWidth = 3840;
    public const int MaxHeight = 2400;

    public static int AlignEncodeWidth(int width) => Math.Max(MinWidth, (width / 16) * 16);

    public static int AlignEncodeHeight(int height) => Math.Max(MinHeight, (height / 2) * 2);

    /// <summary>Largura de conteúdo (sessão/captura): só par, por causa do croma 4:2:0.</summary>
    public static int EvenWidth(int width) => Math.Max(MinWidth, (width / 2) * 2);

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

    /// <summary>
    /// Tamanho do vídeo para mostrar a tela de origem na tela do cliente.
    ///
    /// A captura estica a imagem para o tamanho pedido, então pedir 2256 x 1504
    /// (Chromebook 3:2) de um monitor 16:9 achatava tudo. Aqui o quadro mantém
    /// a proporção da ORIGEM e cabe dentro da tela do cliente; o navegador
    /// completa o resto com faixas (object-fit: contain). Também não amplia
    /// além da origem: banda gasta à toa, sem ganho de nitidez.
    /// </summary>
    public static (int Width, int Height) FitToSource(int requestedWidth, int requestedHeight, int sourceWidth, int sourceHeight)
    {
        int boxW = Math.Clamp(requestedWidth, MinWidth, MaxWidth);
        int boxH = Math.Clamp(requestedHeight, MinHeight, MaxHeight);
        if (sourceWidth <= 0 || sourceHeight <= 0)
        {
            return (EvenWidth(boxW), AlignEncodeHeight(boxH));
        }

        // Proporções praticamente iguais (1366x768 é "16:9" com 0,05% de
        // diferença de 1920x1080): usa a tela do cliente inteira. Esticar 0,05%
        // não se vê; duas faixas pretas de 1 px se veem.
        double aspectRatioDiff = ((double)sourceWidth / sourceHeight) / ((double)boxW / boxH);
        if (Math.Abs(aspectRatioDiff - 1.0) < 0.01)
        {
            return boxW >= sourceWidth && boxH >= sourceHeight
                ? (EvenWidth(sourceWidth), AlignEncodeHeight(sourceHeight))
                : (EvenWidth(boxW), AlignEncodeHeight(boxH));
        }

        double scale = Math.Min(1.0, Math.Min((double)boxW / sourceWidth, (double)boxH / sourceHeight));
        int width = (int)Math.Round(sourceWidth * scale);
        int height = (int)Math.Round(sourceHeight * scale);
        return (EvenWidth(width), AlignEncodeHeight(height));
    }
}
