using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace SecondMonitor.Agent.Capture;

/// <summary>
/// Redimensiona um quadro BGRA com filtro bicúbico (Catmull-Rom) alargado na
/// redução: cada pixel de saída pondera todos os de origem que ele cobre.
///
/// Antes a captura pegava um pixel e descartava os vizinhos (nearest-neighbor):
/// de 1920x1080 para 1366x768 sumia 1 coluna e 1 linha a cada 3 ou 4, e letras
/// e bordas saíam serrilhadas e com traços de espessura desigual.
///
/// Roda na CPU de propósito: numa GPU fraca a captura já espera a fila da GPU,
/// e a imagem inteira chega à memória de qualquer forma. Contas inteiras, com o
/// mesmo resultado no AVX2, no caminho escalar e em <see cref="Sample"/>; cada
/// linha de saída é independente, então dá para refazer só as regiões alteradas.
/// </summary>
internal sealed class FrameScaler
{
    private const int WeightBits = 14;
    private const int VerticalShift = 8;                                  // sobra 6 bits de fração
    private const int HorizontalShift = (2 * WeightBits) - VerticalShift;
    private const int ParallelPixels = 200_000;
    private const int RowOverheadPixels = 16;

    private readonly Axis _x;
    private readonly Axis _y;

    public FrameScaler(int sourceWidth, int sourceHeight, int targetWidth, int targetHeight)
    {
        SourceWidth = sourceWidth;
        SourceHeight = sourceHeight;
        TargetWidth = targetWidth;
        TargetHeight = targetHeight;
        _x = new Axis(sourceWidth, targetWidth, 4);
        _y = new Axis(sourceHeight, targetHeight, 2);
    }

    public int SourceWidth { get; }
    public int SourceHeight { get; }
    public int TargetWidth { get; }
    public int TargetHeight { get; }

    /// <summary>Máximo de faixas em paralelo (a rolagem de uma tela inteira precisa caber no quadro).</summary>
    internal static int MaxBands { get; set; } = Math.Clamp(Environment.ProcessorCount / 3, 1, 4);

    public bool Matches(int sourceWidth, int sourceHeight, int targetWidth, int targetHeight) =>
        SourceWidth == sourceWidth && SourceHeight == sourceHeight && TargetWidth == targetWidth && TargetHeight == targetHeight;

    public unsafe void ScaleAll(byte* source, int sourceStride, byte* target, int targetStride) =>
        ScaleTarget(source, sourceStride, target, targetStride, 0, 0, TargetWidth, TargetHeight);

    /// <summary>
    /// Refaz os pixels de saída que dependem dos retângulos de origem dados (ou
    /// todos, quando sai mais barato): a origem precisa ter a imagem inteira atual.
    /// </summary>
    public unsafe void ScaleRegions(byte* source, int sourceStride, byte* target, int targetStride, ReadOnlySpan<Vortice.RawRect> regions)
    {
        // Centenas de regiões pequenas: cada uma refaz também a borda que o
        // filtro alcança e roda numa thread só. Medido em 1366x768: 2000 de 16x16
        // (25% da tela) custavam 22 ms, contra 1,5 ms da tela inteira em faixas.
        long whole = Cost(TargetWidth, TargetHeight);
        long total = 0;
        foreach (var r in regions)
        {
            var (x0, x1) = _x.Affected(r.Left, r.Right);
            var (y0, y1) = _y.Affected(r.Top, r.Bottom);
            total += Cost(x1 - x0, y1 - y0);
            if (total >= whole)
            {
                ScaleAll(source, sourceStride, target, targetStride);
                return;
            }
        }

        foreach (var r in regions)
        {
            var (x0, x1) = _x.Affected(r.Left, r.Right);
            var (y0, y1) = _y.Affected(r.Top, r.Bottom);
            ScaleTarget(source, sourceStride, target, targetStride, x0, y0, x1, y1);
        }
    }

    /// <summary>Tempo relativo de uma área: pixels mais o custo fixo por linha, divididos entre as faixas.</summary>
    private static long Cost(int width, int height) =>
        (long)height * (width + RowOverheadPixels) / Bands(width, height);

    private static int Bands(int width, int height) =>
        (long)width * height < ParallelPixels ? 1 : Math.Clamp(height, 1, MaxBands);

    private unsafe void ScaleTarget(byte* source, int sourceStride, byte* target, int targetStride, int x0, int y0, int x1, int y1)
    {
        int rows = y1 - y0;
        if (rows <= 0 || x1 <= x0)
        {
            return;
        }

        int bands = Bands(x1 - x0, rows);
        if (bands == 1)
        {
            ScaleRows(source, sourceStride, target, targetStride, x0, x1, y0, y1);
            return;
        }

        Parallel.For(0, bands, band => ScaleRows(
            source, sourceStride, target, targetStride, x0, x1,
            y0 + (int)((long)rows * band / bands),
            y0 + (int)((long)rows * (band + 1) / bands)));
    }

    private unsafe void ScaleRows(byte* source, int sourceStride, byte* target, int targetStride, int x0, int x1, int y0, int y1)
    {
        // Colunas de origem que as colunas x0..x1 usam.
        int from = _x.Start[x0];
        int to = _x.Start[x1 - 1] + _x.Taps;
        // Largura múltipla do vetor (8 pixels): numa região estreita a sobra
        // escalar custava mais que o resto da linha.
        int width = Math.Min(SourceWidth, (to - from + 7) & ~7);
        from = Math.Min(from, SourceWidth - width);
        to = from + width;
        short[] line = ArrayPool<short>.Shared.Rent(SourceWidth * 4);
        fixed (short* pLine = line)
        {
            for (int y = y0; y < y1; y++)
            {
                BlendRows(source + ((long)_y.Start[y] * sourceStride), sourceStride, y, pLine, from, to);
                ResampleLine(pLine, target + ((long)y * targetStride), x0, x1);
            }
        }

        ArrayPool<short>.Shared.Return(line);
    }

    /// <summary>Vertical: pondera as linhas de origem da linha de saída <paramref name="y"/>.</summary>
    private unsafe void BlendRows(byte* rows, int stride, int y, short* line, int from, int to)
    {
        int taps = _y.Taps;
        fixed (short* allWeights = _y.Weights)
        {
            short* weights = allWeights + ((long)y * taps);
            int i = from * 4;
            int end = to * 4;
            if (Avx2.IsSupported && (taps & 1) == 0)
            {
                var zero = Vector256<byte>.Zero;
                var round = Vector256.Create(1 << (VerticalShift - 1));
                for (; i <= end - 32; i += 32)
                {
                    var s0 = round;
                    var s1 = round;
                    var s2 = round;
                    var s3 = round;
                    for (int t = 0; t < taps; t += 2)
                    {
                        var w = Vector256.Create(*(int*)(weights + t)).AsInt16();
                        var a = Avx.LoadVector256(rows + ((long)t * stride) + i);
                        var b = Avx.LoadVector256(rows + ((long)(t + 1) * stride) + i);
                        var lo = Avx2.UnpackLow(a, b);
                        var hi = Avx2.UnpackHigh(a, b);
                        s0 = Avx2.Add(s0, Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(lo, zero).AsInt16(), w));
                        s1 = Avx2.Add(s1, Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(lo, zero).AsInt16(), w));
                        s2 = Avx2.Add(s2, Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(hi, zero).AsInt16(), w));
                        s3 = Avx2.Add(s3, Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(hi, zero).AsInt16(), w));
                    }

                    // Os unpacks trabalham por metade de registrador: 0-7|16-23 e 8-15|24-31.
                    var p0 = Avx2.PackSignedSaturate(Avx2.ShiftRightArithmetic(s0, VerticalShift), Avx2.ShiftRightArithmetic(s1, VerticalShift));
                    var p1 = Avx2.PackSignedSaturate(Avx2.ShiftRightArithmetic(s2, VerticalShift), Avx2.ShiftRightArithmetic(s3, VerticalShift));
                    Avx.Store(line + i, Avx2.Permute2x128(p0, p1, 0x20));
                    Avx.Store(line + i + 16, Avx2.Permute2x128(p0, p1, 0x31));
                }
            }

            for (; i < end; i++)
            {
                line[i] = Blend(rows + i, stride, weights, taps);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe short Blend(byte* column, int stride, short* weights, int taps)
    {
        int sum = 1 << (VerticalShift - 1);
        for (int t = 0; t < taps; t++)
        {
            sum += column[(long)t * stride] * weights[t];
        }

        return (short)Math.Clamp(sum >> VerticalShift, short.MinValue, short.MaxValue);
    }

    /// <summary>Horizontal: pondera as colunas da linha já misturada.</summary>
    private unsafe void ResampleLine(short* line, byte* target, int x0, int x1)
    {
        int taps = _x.Taps;
        fixed (int* start = _x.Start)
        fixed (short* allWeights = _x.Weights)
        fixed (short* allPaired = _x.PairedWeights)
        {
            if (Avx2.IsSupported && (taps & 3) == 0)
            {
                // Junta o mesmo canal de dois pixels vizinhos (b0 b1 g0 g1 ...).
                var pairChannels = Vector256.Create(
                    (byte)0, 1, 8, 9, 2, 3, 10, 11, 4, 5, 12, 13, 6, 7, 14, 15,
                    0, 1, 8, 9, 2, 3, 10, 11, 4, 5, 12, 13, 6, 7, 14, 15);
                var round = Vector128.Create(1 << (HorizontalShift - 1));
                for (int x = x0; x < x1; x++)
                {
                    short* pixels = line + (start[x] * 4);
                    short* weights = allPaired + ((long)x * taps * 4);
                    var sum = Vector256<int>.Zero;
                    for (int t = 0; t < taps; t += 4)
                    {
                        var p = Avx2.Shuffle(Avx.LoadVector256(pixels + (t * 4)).AsByte(), pairChannels).AsInt16();
                        sum = Avx2.Add(sum, Avx2.MultiplyAddAdjacent(p, Avx.LoadVector256(weights + (t * 4))));
                    }

                    var total = Sse2.Add(Sse2.Add(sum.GetLower(), sum.GetUpper()), round);
                    var words = Sse2.PackSignedSaturate(Sse2.ShiftRightArithmetic(total, HorizontalShift), Vector128<int>.Zero);
                    ((uint*)target)[x] = Sse2.PackUnsignedSaturate(words, words).AsUInt32().ToScalar();
                }

                return;
            }

            for (int x = x0; x < x1; x++)
            {
                for (int c = 0; c < 4; c++)
                {
                    int sum = 1 << (HorizontalShift - 1);
                    for (int t = 0; t < taps; t++)
                    {
                        sum += line[((start[x] + t) * 4) + c] * allWeights[((long)x * taps) + t];
                    }

                    target[(x * 4) + c] = (byte)Math.Clamp(sum >> HorizontalShift, 0, 255);
                }
            }
        }
    }

    /// <summary>
    /// Um canal (0 = azul, 1 = verde, 2 = vermelho) de um pixel de saída,
    /// idêntico ao que <see cref="ScaleAll"/> escreve.
    /// </summary>
    public unsafe byte Sample(ReadOnlySpan<byte> source, int sourceStride, int x, int y, int channel)
    {
        int sum = 1 << (HorizontalShift - 1);
        fixed (byte* pSource = source)
        fixed (short* yWeights = _y.Weights)
        {
            byte* first = pSource + ((long)_y.Start[y] * sourceStride) + (_x.Start[x] * 4) + channel;
            for (int t = 0; t < _x.Taps; t++)
            {
                sum += Blend(first + (t * 4), sourceStride, yWeights + ((long)y * _y.Taps), _y.Taps) * _x.Weights[(x * _x.Taps) + t];
            }
        }

        return (byte)Math.Clamp(sum >> HorizontalShift, 0, 255);
    }

    /// <summary>Pesos de um eixo: para cada posição de saída, a primeira de origem e os pesos das seguintes.</summary>
    private sealed class Axis
    {
        public readonly int Taps;
        public readonly int[] Start;
        public readonly short[] Weights;
        /// <summary>Os mesmos pesos na ordem que o AVX2 lê (pares repetidos por canal).</summary>
        public readonly short[] PairedWeights;

        public Axis(int source, int target, int multiple)
        {
            double ratio = (double)source / target;
            double widen = Math.Max(1.0, ratio);
            int needed = (int)Math.Ceiling(2 * 2.0 * widen) + 1;
            Taps = Math.Min(source, (needed + multiple - 1) / multiple * multiple);
            Start = new int[target];
            Weights = new short[target * Taps];
            PairedWeights = (Taps & 3) == 0 ? new short[target * Taps * 4] : [];

            var weights = new double[Taps];
            for (int i = 0; i < target; i++)
            {
                double center = ((i + 0.5) * ratio) - 0.5;
                int first = (int)Math.Ceiling(center - (2 * widen));
                int start = Math.Clamp(first, 0, source - Taps);
                Array.Clear(weights);
                double total = 0;
                for (int k = first; k < first + needed; k++)
                {
                    // Fora da imagem vale o pixel da borda.
                    double w = CatmullRom((k - center) / widen);
                    weights[Math.Clamp(k - start, 0, Taps - 1)] += w;
                    total += w;
                }

                // Soma exata: uma área lisa não pode mudar de cor.
                int sum = 0;
                int largest = 0;
                for (int t = 0; t < Taps; t++)
                {
                    int w = (int)Math.Round(weights[t] / total * (1 << WeightBits));
                    Weights[(i * Taps) + t] = (short)w;
                    sum += w;
                    largest = weights[t] > weights[largest] ? t : largest;
                }

                Weights[(i * Taps) + largest] += (short)((1 << WeightBits) - sum);
                Start[i] = start;

                for (int t = 0; t < (PairedWeights.Length > 0 ? Taps : 0); t++)
                {
                    int pair = (i * Taps * 4) + (t / 2 * 8) + (t & 1);
                    for (int c = 0; c < 4; c++)
                    {
                        PairedWeights[pair + (c * 2)] = Weights[(i * Taps) + t];
                    }
                }
            }
        }

        /// <summary>Posições de saída que usam alguma posição de origem em [from, to).</summary>
        public (int From, int To) Affected(int from, int to)
        {
            int first = FirstStartingAt(from - Taps + 1);
            return (first, Math.Max(first, FirstStartingAt(to)));
        }

        /// <summary>Primeira posição de saída com Start &gt;= <paramref name="value"/> (Start nunca diminui).</summary>
        private int FirstStartingAt(int value)
        {
            int low = 0;
            int high = Start.Length;
            while (low < high)
            {
                int middle = (low + high) >>> 1;
                if (Start[middle] >= value)
                {
                    high = middle;
                }
                else
                {
                    low = middle + 1;
                }
            }

            return low;
        }

        private static double CatmullRom(double x)
        {
            x = Math.Abs(x);
            return x < 1 ? (((1.5 * x) - 2.5) * x * x) + 1
                : x < 2 ? ((((-0.5 * x) + 2.5) * x - 4) * x) + 2
                : 0;
        }
    }
}
