namespace SecondMonitor.Agent.Capture;

/// <summary>
/// Comparação barata entre o último quadro enviado (já reduzido para a
/// resolução da transmissão) e uma foto da tela na resolução nativa. Serve
/// para descobrir que o DXGI parou de entregar quadros sem avisar: se a tela
/// mudou e a captura não, o Chromebook está vendo uma imagem congelada.
/// </summary>
public static class FrameSampling
{
    public const int GridColumns = 32;
    public const int GridRows = 18;

    /// <summary>
    /// Coluna (ou linha) da tela nativa que o redimensionamento
    /// nearest-neighbor do DxgiScreenCapture usa para o pixel de destino —
    /// a mesma conta em ponto fixo 16.16, para os dois lados casarem pixel a pixel.
    /// </summary>
    public static int SourceIndex(int target, int sourceSize, int targetSize)
    {
        if (sourceSize == targetSize || targetSize <= 0)
        {
            return Math.Clamp(target, 0, Math.Max(0, sourceSize - 1));
        }

        long step = ((long)sourceSize << 16) / targetSize;
        int source = (int)((target * step) >> 16);
        return Math.Min(source, sourceSize - 1);
    }

    /// <summary>
    /// Fração (0 a 1) dos pontos de uma grade 32x18 em que os dois quadros
    /// diferem além da tolerância por canal. Ambos em BGRA de 32 bits.
    /// </summary>
    public static double MismatchFraction(
        ReadOnlySpan<byte> target, int targetWidth, int targetHeight, int targetStride,
        ReadOnlySpan<byte> source, int sourceWidth, int sourceHeight, int sourceStride,
        int tolerance = 24)
    {
        if (targetWidth <= 0 || targetHeight <= 0 || sourceWidth <= 0 || sourceHeight <= 0)
        {
            return 0;
        }

        int total = 0;
        int differing = 0;
        for (int row = 0; row < GridRows; row++)
        {
            int ty = (int)((row + 0.5) * targetHeight / GridRows);
            int sy = SourceIndex(ty, sourceHeight, targetHeight);
            for (int col = 0; col < GridColumns; col++)
            {
                int tx = (int)((col + 0.5) * targetWidth / GridColumns);
                int sx = SourceIndex(tx, sourceWidth, targetWidth);

                int t = (ty * targetStride) + (tx * 4);
                int s = (sy * sourceStride) + (sx * 4);
                if (t + 2 >= target.Length || s + 2 >= source.Length)
                {
                    continue;
                }

                total++;
                if (Math.Abs(target[t] - source[s]) > tolerance ||
                    Math.Abs(target[t + 1] - source[s + 1]) > tolerance ||
                    Math.Abs(target[t + 2] - source[s + 2]) > tolerance)
                {
                    differing++;
                }
            }
        }

        return total == 0 ? 0 : (double)differing / total;
    }
}
