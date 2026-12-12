using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace SecondMonitor.Agent.Streaming;

/// <summary>
/// BGRA de 32 bits para I420 (BT.601, faixa limitada), o formato que o VP8 recebe.
///
/// Fica no caminho crítico de todo quadro: a versão escalar custava ~2-3 ms em
/// 1360x768 e ~5 ms em 1080p, tempo que o quadro esperava antes do encoder.
/// Com AVX2 são 16 pixels de duas linhas por volta (~0,3-0,6 ms). O resultado é
/// bit a bit igual ao da versão escalar (mesmas contas inteiras), então a troca
/// não muda a imagem.
/// </summary>
public static class I420Conversion
{
    /// <summary>
    /// Converte <paramref name="bgra"/> (origem, com <paramref name="srcStride"/>
    /// bytes por linha) para <paramref name="i420"/> no tamanho de destino. Copia
    /// a área comum aos dois tamanhos; a origem precisa ser pelo menos do tamanho
    /// do destino para o quadro sair inteiro.
    /// </summary>
    public static void BgraToI420(
        byte[] bgra,
        byte[] i420,
        int srcWidth,
        int srcHeight,
        int targetWidth,
        int targetHeight,
        int srcStride = 0)
    {
        if (Avx2.IsSupported)
        {
            BgraToI420Avx2(bgra, i420, srcWidth, srcHeight, targetWidth, targetHeight, srcStride);
        }
        else
        {
            BgraToI420Scalar(bgra, i420, srcWidth, srcHeight, targetWidth, targetHeight, srcStride);
        }
    }

    /// <summary>Referência escalar (e caminho de CPUs sem AVX2).</summary>
    public static unsafe void BgraToI420Scalar(
        byte[] bgra,
        byte[] i420,
        int srcWidth,
        int srcHeight,
        int targetWidth,
        int targetHeight,
        int srcStride = 0)
    {
        ValidateBuffers(bgra, i420, srcWidth, srcHeight, targetWidth, targetHeight, ref srcStride,
            out int copyWidth, out int copyHeight);

        int ySize = targetWidth * targetHeight;
        int uvStride = targetWidth >> 1;

        fixed (byte* pBgraBase = bgra)
        fixed (byte* pI420Base = i420)
        {
            byte* pY = pI420Base;
            byte* pU = pI420Base + ySize;
            byte* pV = pI420Base + ySize + (ySize >> 2);

            for (int y = 0; y < copyHeight; y += 2)
            {
                byte* row0 = pBgraBase + ((long)y * srcStride);
                byte* row1 = y + 1 < copyHeight ? row0 + srcStride : row0;
                byte* yRow0 = pY + ((long)y * targetWidth);
                byte* yRow1 = yRow0 + targetWidth;
                byte* uRow = pU + ((long)(y >> 1) * uvStride);
                byte* vRow = pV + ((long)(y >> 1) * uvStride);
                ScalarRowPair(row0, row1, yRow0, yRow1, uRow, vRow, 0, copyWidth);
            }
        }
    }

    private static unsafe void BgraToI420Avx2(
        byte[] bgra,
        byte[] i420,
        int srcWidth,
        int srcHeight,
        int targetWidth,
        int targetHeight,
        int srcStride)
    {
        ValidateBuffers(bgra, i420, srcWidth, srcHeight, targetWidth, targetHeight, ref srcStride,
            out int copyWidth, out int copyHeight);

        int ySize = targetWidth * targetHeight;
        int uvStride = targetWidth >> 1;
        int vectorWidth = copyWidth & ~15;

        var mask = Vector256.Create(0xFFu);
        var yR = Vector256.Create(66);
        var yG = Vector256.Create(129);
        var yB = Vector256.Create(25);
        var uR = Vector256.Create(-38);
        var uG = Vector256.Create(-74);
        var uB = Vector256.Create(112);
        var vR = Vector256.Create(112);
        var vG = Vector256.Create(-94);
        var vB = Vector256.Create(-18);
        var c128 = Vector256.Create(128);
        var c16 = Vector256.Create(16);
        // Depois dos packs, os grupos de 4 bytes saem intercalados por metade
        // de registrador; esta ordem os põe em sequência.
        var dwordOrder = Vector256.Create(0, 4, 1, 5, 2, 6, 3, 7);

        fixed (byte* pBgraBase = bgra)
        fixed (byte* pI420Base = i420)
        {
            byte* pY = pI420Base;
            byte* pU = pI420Base + ySize;
            byte* pV = pI420Base + ySize + (ySize >> 2);

            for (int y = 0; y < copyHeight; y += 2)
            {
                byte* row0 = pBgraBase + ((long)y * srcStride);
                byte* row1 = y + 1 < copyHeight ? row0 + srcStride : row0;
                byte* yRow0 = pY + ((long)y * targetWidth);
                byte* yRow1 = yRow0 + targetWidth;
                byte* uRow = pU + ((long)(y >> 1) * uvStride);
                byte* vRow = pV + ((long)(y >> 1) * uvStride);

                for (int x = 0; x < vectorWidth; x += 16)
                {
                    var a0 = Avx.LoadVector256((uint*)(row0 + (x * 4)));
                    var a1 = Avx.LoadVector256((uint*)(row0 + (x * 4) + 32));
                    var b0 = Avx.LoadVector256((uint*)(row1 + (x * 4)));
                    var b1 = Avx.LoadVector256((uint*)(row1 + (x * 4) + 32));

                    Split(a0, mask, out var ra0, out var ga0, out var ba0);
                    Split(a1, mask, out var ra1, out var ga1, out var ba1);
                    Split(b0, mask, out var rb0, out var gb0, out var bb0);
                    Split(b1, mask, out var rb1, out var gb1, out var bb1);

                    // Luma das duas linhas, 16 pixels cada.
                    var ya0 = Luma(ra0, ga0, ba0, yR, yG, yB, c128, c16);
                    var ya1 = Luma(ra1, ga1, ba1, yR, yG, yB, c128, c16);
                    var yb0 = Luma(rb0, gb0, bb0, yR, yG, yB, c128, c16);
                    var yb1 = Luma(rb1, gb1, bb1, yR, yG, yB, c128, c16);
                    var words0 = Avx2.PackUnsignedSaturate(ya0, ya1);
                    var words1 = Avx2.PackUnsignedSaturate(yb0, yb1);
                    var lumaBytes = Avx2.PermuteVar8x32(
                        Avx2.PackUnsignedSaturate(words0.AsInt16(), words1.AsInt16()).AsInt32(),
                        dwordOrder);
                    Sse2.Store(yRow0 + x, lumaBytes.GetLower().AsByte());
                    Sse2.Store(yRow1 + x, lumaBytes.GetUpper().AsByte());

                    // Croma: soma de cada bloco 2x2 (vertical, depois pares
                    // vizinhos). O HorizontalAdd embaralha as metades; o
                    // Permute4x64 0xD8 devolve a ordem natural.
                    var rSum = PairSums(Avx2.Add(ra0, rb0), Avx2.Add(ra1, rb1));
                    var gSum = PairSums(Avx2.Add(ga0, gb0), Avx2.Add(ga1, gb1));
                    var bSum = PairSums(Avx2.Add(ba0, bb0), Avx2.Add(ba1, bb1));
                    var rAvg = Avx2.ShiftRightArithmetic(rSum, 2);
                    var gAvg = Avx2.ShiftRightArithmetic(gSum, 2);
                    var bAvg = Avx2.ShiftRightArithmetic(bSum, 2);

                    var u = Chroma(rAvg, gAvg, bAvg, uR, uG, uB, c128);
                    var v = Chroma(rAvg, gAvg, bAvg, vR, vG, vB, c128);
                    var uvWords = Avx2.PackUnsignedSaturate(u, v);
                    var uvBytes = Avx2.PermuteVar8x32(
                        Avx2.PackUnsignedSaturate(uvWords.AsInt16(), uvWords.AsInt16()).AsInt32(),
                        dwordOrder).AsUInt64();
                    int cx = x >> 1;
                    *(ulong*)(uRow + cx) = uvBytes.ToScalar();
                    *(ulong*)(vRow + cx) = uvBytes.GetElement(1);
                }

                if (vectorWidth < copyWidth)
                {
                    ScalarRowPair(row0, row1, yRow0, yRow1, uRow, vRow, vectorWidth, copyWidth);
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Split(
        Vector256<uint> pixels,
        Vector256<uint> mask,
        out Vector256<int> r,
        out Vector256<int> g,
        out Vector256<int> b)
    {
        b = Avx2.And(pixels, mask).AsInt32();
        g = Avx2.And(Avx2.ShiftRightLogical(pixels, 8), mask).AsInt32();
        r = Avx2.And(Avx2.ShiftRightLogical(pixels, 16), mask).AsInt32();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Luma(
        Vector256<int> r,
        Vector256<int> g,
        Vector256<int> b,
        Vector256<int> kr,
        Vector256<int> kg,
        Vector256<int> kb,
        Vector256<int> c128,
        Vector256<int> c16)
    {
        var sum = Avx2.Add(
            Avx2.Add(Avx2.MultiplyLow(r, kr), Avx2.MultiplyLow(g, kg)),
            Avx2.Add(Avx2.MultiplyLow(b, kb), c128));
        return Avx2.Add(Avx2.ShiftRightArithmetic(sum, 8), c16);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Chroma(
        Vector256<int> r,
        Vector256<int> g,
        Vector256<int> b,
        Vector256<int> kr,
        Vector256<int> kg,
        Vector256<int> kb,
        Vector256<int> c128)
    {
        var sum = Avx2.Add(
            Avx2.Add(Avx2.MultiplyLow(r, kr), Avx2.MultiplyLow(g, kg)),
            Avx2.Add(Avx2.MultiplyLow(b, kb), c128));
        return Avx2.Add(Avx2.ShiftRightArithmetic(sum, 8), c128);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> PairSums(Vector256<int> first8, Vector256<int> next8) =>
        Avx2.Permute4x64(Avx2.HorizontalAdd(first8, next8).AsInt64(), 0xD8).AsInt32();

    private static unsafe void ScalarRowPair(
        byte* row0,
        byte* row1,
        byte* yRow0,
        byte* yRow1,
        byte* uRow,
        byte* vRow,
        int fromX,
        int toX)
    {
        byte* p0 = row0 + (fromX * 4);
        byte* p1 = row1 + (fromX * 4);
        for (int x = fromX; x < toX; x += 2)
        {
            int b00 = p0[0]; int g00 = p0[1]; int r00 = p0[2];
            int b01 = p0[4]; int g01 = p0[5]; int r01 = p0[6];
            int b10 = p1[0]; int g10 = p1[1]; int r10 = p1[2];
            int b11 = p1[4]; int g11 = p1[5]; int r11 = p1[6];

            yRow0[x] = (byte)(((66 * r00 + 129 * g00 + 25 * b00 + 128) >> 8) + 16);
            yRow0[x + 1] = (byte)(((66 * r01 + 129 * g01 + 25 * b01 + 128) >> 8) + 16);
            yRow1[x] = (byte)(((66 * r10 + 129 * g10 + 25 * b10 + 128) >> 8) + 16);
            yRow1[x + 1] = (byte)(((66 * r11 + 129 * g11 + 25 * b11 + 128) >> 8) + 16);

            int rAvg = (r00 + r01 + r10 + r11) >> 2;
            int gAvg = (g00 + g01 + g10 + g11) >> 2;
            int bAvg = (b00 + b01 + b10 + b11) >> 2;

            int uvX = x >> 1;
            uRow[uvX] = (byte)(((-38 * rAvg - 74 * gAvg + 112 * bAvg + 128) >> 8) + 128);
            vRow[uvX] = (byte)(((112 * rAvg - 94 * gAvg - 18 * bAvg + 128) >> 8) + 128);

            p0 += 8;
            p1 += 8;
        }
    }

    private static void ValidateBuffers(
        byte[] bgra,
        byte[] i420,
        int srcWidth,
        int srcHeight,
        int targetWidth,
        int targetHeight,
        ref int srcStride,
        out int copyWidth,
        out int copyHeight)
    {
        ArgumentNullException.ThrowIfNull(bgra);
        ArgumentNullException.ThrowIfNull(i420);
        if (targetWidth <= 0 || targetHeight <= 0 || (targetWidth & 1) != 0 || (targetHeight & 1) != 0)
        {
            throw new ArgumentException($"Tamanho I420 inválido: {targetWidth}x{targetHeight} (precisa ser par).");
        }

        if (srcStride <= 0)
        {
            srcStride = srcWidth * 4;
        }

        // Largura par: o croma lê sempre 2 pixels por vez.
        copyWidth = Math.Min(srcWidth, targetWidth) & ~1;
        copyHeight = Math.Min(srcHeight, targetHeight);

        long needed = copyHeight <= 0 ? 0 : ((long)(copyHeight - 1) * srcStride) + ((long)copyWidth * 4);
        if (bgra.Length < needed)
        {
            throw new ArgumentException($"Quadro BGRA menor que o esperado: {bgra.Length} < {needed} bytes.");
        }

        if (i420.Length < (long)targetWidth * targetHeight * 3 / 2)
        {
            throw new ArgumentException("Buffer I420 menor que o quadro de destino.");
        }
    }
}
