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
    /// Fração (0 a 1) dos pontos de uma grade 32x18 em que os dois quadros
    /// diferem além da tolerância por canal. Ambos em BGRA de 32 bits. Com
    /// tamanhos diferentes, a tela passa no ponto pelo mesmo filtro da captura
    /// (<see cref="FrameScaler"/>): comparar com um pixel só acusaria mudança em
    /// cima de qualquer texto.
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

        var scaler = targetWidth == sourceWidth && targetHeight == sourceHeight
            ? null
            : new FrameScaler(sourceWidth, sourceHeight, targetWidth, targetHeight);
        if (scaler is not null && source.Length < ((long)(sourceHeight - 1) * sourceStride) + (sourceWidth * 4L))
        {
            return 0;
        }

        int total = 0;
        int differing = 0;
        for (int row = 0; row < GridRows; row++)
        {
            int ty = (int)((row + 0.5) * targetHeight / GridRows);
            for (int col = 0; col < GridColumns; col++)
            {
                int tx = (int)((col + 0.5) * targetWidth / GridColumns);
                int t = (ty * targetStride) + (tx * 4);
                if (t + 2 >= target.Length || (scaler is null && (ty * sourceStride) + (tx * 4) + 2 >= source.Length))
                {
                    continue;
                }

                total++;
                bool differs = false;
                for (int c = 0; c < 3 && !differs; c++)
                {
                    byte expected = scaler?.Sample(source, sourceStride, tx, ty, c) ?? source[(ty * sourceStride) + (tx * 4) + c];
                    differs = Math.Abs(target[t + c] - expected) > tolerance;
                }

                if (differs)
                {
                    differing++;
                }
            }
        }

        return total == 0 ? 0 : (double)differing / total;
    }
}
