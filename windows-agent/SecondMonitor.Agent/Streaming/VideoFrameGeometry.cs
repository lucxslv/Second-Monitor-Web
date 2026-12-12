namespace SecondMonitor.Agent.Streaming;

/// <summary>
/// Tamanho do quadro que o encoder VP8 realmente envia, a partir do tamanho
/// pedido pelo cliente. A largura é alinhada para baixo a múltiplos de 16 e a
/// altura a número par (o tamanho da 1.0.3, estável no Chromebook: completar a
/// largura para cima, 1366 -> 1376, ou mandar 1366 exato congelaram o vídeo
/// no primeiro quadro lá; não voltar a isso sem testar no aparelho).
///
/// A captura já sai nesse tamanho: a tela INTEIRA é reduzida para ele. Antes a
/// captura saía em 1366 e a conversão para I420 cortava a sobra — os 6 px da
/// direita da tela nunca chegavam ao cliente (meia barra de rolagem, a borda
/// das janelas maximizadas). Agora 1366 x 768 vira 1360 x 768 com tudo, 0,4%
/// mais estreito, e o vídeo inteiro corresponde à tela inteira (o clique na
/// borda direita do vídeo cai na última coluna da tela).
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
