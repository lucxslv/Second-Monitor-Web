namespace SecondMonitor.Agent.Streaming;

/// <summary>
/// Tamanho do quadro que o encoder VP8 envia.
///
/// A largura codificada é sempre múltipla de 16. O VP8 em si aceita 1366,
/// mas decodificadores de hardware (Chromebooks) congelavam o vídeo com
/// larguras assim (croma de 683 colunas, ímpar). Em vez de cortar o excesso
/// (1366 -> 1360, perdendo a borda direita), a largura é COMPLETADA para cima
/// (1366 -> 1376) repetindo a última coluna, e o cliente esconde a sobra.
/// "Conteúdo" é a parte útil (a tela capturada); "codificado" inclui a sobra.
/// </summary>
public static class VideoFrameGeometry
{
    public const int MinWidth = 320;
    public const int MinHeight = 240;

    /// <summary>Maior tamanho aceito do cliente (4K). Acima disso o encoder em CPU não acompanha.</summary>
    public const int MaxWidth = 3840;
    public const int MaxHeight = 2400;

    public static int AlignEncodeWidth(int width) => Math.Max(MinWidth, ((width + 15) / 16) * 16);

    public static int AlignEncodeHeight(int height) => Math.Max(MinHeight, (height / 2) * 2);

    /// <summary>Largura de conteúdo (sessão/captura): só par, por causa do croma 4:2:0.</summary>
    public static int EvenWidth(int width) => Math.Max(MinWidth, (width / 2) * 2);

    /// <summary>
    /// Largura útil (a tela capturada) dentro do quadro codificado: 1366 de
    /// conteúdo em 1376 codificados. Nunca passa do codificado.
    /// </summary>
    public static int ContentWidth(int captureWidth) =>
        Math.Min(AlignEncodeWidth(captureWidth), Math.Max(2, (captureWidth / 2) * 2));

    public static int ContentHeight(int captureHeight) => AlignEncodeHeight(captureHeight);

    /// <summary>
    /// Quanto da largura codificada é sobra: normX vem relativo ao quadro
    /// codificado e vira posição na tela multiplicado por isto (1376/1366).
    /// 1.0 = sem sobra.
    /// </summary>
    public static double EncodedPerContentX(int captureWidth)
    {
        if (captureWidth <= 0)
        {
            return 1.0;
        }

        return (double)AlignEncodeWidth(captureWidth) / ContentWidth(captureWidth);
    }

    public static double EncodedPerContentY(int captureHeight)
    {
        if (captureHeight <= 0)
        {
            return 1.0;
        }

        return (double)AlignEncodeHeight(captureHeight) / ContentHeight(captureHeight);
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
