using SecondMonitor.Agent.Capture;
using SecondMonitor.Agent.Diagnostics;
using Xunit;

namespace SecondMonitor.Agent.Tests;

/// <summary>
/// Detector de DXGI parado: compara o último quadro enviado (reduzido) com
/// uma foto da tela na resolução nativa. Precisa casar pixel a pixel com o
/// redimensionamento do DxgiScreenCapture, senão acusaria "tela mudou" numa
/// tela parada e refaria a captura à toa.
/// </summary>
public sealed class CaptureStallDetectionTests
{
    [Theory]
    [InlineData(1920, 1366)]
    [InlineData(1080, 768)]
    [InlineData(1920, 1280)]
    [InlineData(1366, 1366)]
    public void SourceIndex_MatchesTheDownscaleLoop(int sourceSize, int targetSize)
    {
        // Mesma conta do laço de ReadStagingFrame (acumulador 16.16).
        long step = ((long)sourceSize << 16) / targetSize;
        long acc = 0;
        for (int t = 0; t < targetSize; t++)
        {
            int expected = (int)(acc >> 16);
            if (expected >= sourceSize) expected = sourceSize - 1;
            Assert.Equal(expected, FrameSampling.SourceIndex(t, sourceSize, targetSize));
            acc += step;
        }
    }

    [Fact]
    public void MismatchFraction_IsZeroForTheSameScreenAtAnotherResolution()
    {
        var (screen, sw, sh) = Gradient(1920, 1080);
        var (frame, tw, th) = Downscale(screen, sw, sh, 1366, 768);

        double mismatch = FrameSampling.MismatchFraction(frame, tw, th, tw * 4, screen, sw, sh, sw * 4);

        Assert.Equal(0, mismatch);
    }

    [Fact]
    public void MismatchFraction_SeesAWindowThatChangedOnScreen()
    {
        var (screen, sw, sh) = Gradient(1920, 1080);
        var (frame, tw, th) = Downscale(screen, sw, sh, 1366, 768);

        // Um vídeo de 640x360 tocando no meio da tela: ~11% da área.
        Fill(screen, sw, 640, 360, 640, 360, 255, 0, 255);

        double mismatch = FrameSampling.MismatchFraction(frame, tw, th, tw * 4, screen, sw, sh, sw * 4);

        Assert.True(mismatch >= 0.05, $"mismatch {mismatch}");
    }

    [Fact]
    public void MismatchFraction_IgnoresATinyChangeLikeTheClock()
    {
        var (screen, sw, sh) = Gradient(1920, 1080);
        var (frame, tw, th) = Downscale(screen, sw, sh, 1920, 1080);

        Fill(screen, sw, 1850, 1050, 40, 20, 0, 0, 0);

        double mismatch = FrameSampling.MismatchFraction(frame, tw, th, tw * 4, screen, sw, sh, sw * 4);

        Assert.True(mismatch < 0.03, $"mismatch {mismatch}");
    }

    [Fact]
    public void TimestampedWriter_PrefixesEveryLineOnce()
    {
        var inner = new StringWriter { NewLine = "\n" };
        var writer = new TimestampedTextWriter(inner, () => new DateTime(2026, 12, 11, 10, 13, 28, 456)) { NewLine = "\n" };

        writer.WriteLine("[capture] DXGI ativo");
        writer.Write("[out] parte ");
        writer.Write("final\nduas\nlinhas\n");
        writer.WriteLine();

        Assert.Equal(
            "10:13:28.456 [capture] DXGI ativo\n" +
            "10:13:28.456 [out] parte final\n" +
            "10:13:28.456 duas\n" +
            "10:13:28.456 linhas\n" +
            "10:13:28.456 \n",
            inner.ToString());
    }

    private static (byte[] Pixels, int Width, int Height) Gradient(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = ((y * width) + x) * 4;
                pixels[i] = (byte)(x * 255 / width);
                pixels[i + 1] = (byte)(y * 255 / height);
                pixels[i + 2] = (byte)((x + y) % 256);
                pixels[i + 3] = 255;
            }
        }

        return (pixels, width, height);
    }

    private static (byte[] Pixels, int Width, int Height) Downscale(byte[] source, int sw, int sh, int tw, int th)
    {
        var target = new byte[tw * th * 4];
        for (int y = 0; y < th; y++)
        {
            int sy = FrameSampling.SourceIndex(y, sh, th);
            for (int x = 0; x < tw; x++)
            {
                int sx = FrameSampling.SourceIndex(x, sw, tw);
                Buffer.BlockCopy(source, ((sy * sw) + sx) * 4, target, ((y * tw) + x) * 4, 4);
            }
        }

        return (target, tw, th);
    }

    private static void Fill(byte[] pixels, int stridePixels, int x0, int y0, int w, int h, byte b, byte g, byte r)
    {
        for (int y = y0; y < y0 + h; y++)
        {
            for (int x = x0; x < x0 + w; x++)
            {
                int i = ((y * stridePixels) + x) * 4;
                pixels[i] = b;
                pixels[i + 1] = g;
                pixels[i + 2] = r;
            }
        }
    }
    // ---------- Relógios do vigia (CaptureActivityTracker) ----------

    private const long TicksPerMs = 10_000;
    private static readonly long StaticCheck = 3000 * TicksPerMs;

    [Fact]
    public void CursorOnlyUpdatesDoNotPostponeTheFrozenImageCheck()
    {
        // Revisão do PR: o DXGI segue avisando o cursor depois que a imagem
        // parou. Esses avisos não podem empurrar a checagem para frente.
        var tracker = new CaptureActivityTracker();
        tracker.Reset(0);
        tracker.OnAcquire(100 * TicksPerMs, imageUpdated: true);

        bool due = false;
        long now = 100 * TicksPerMs;
        while (now < 4000 * TicksPerMs && !due)
        {
            now += 16 * TicksPerMs;
            tracker.OnAcquire(now, imageUpdated: false);
            due = tracker.TryBeginStaticCheck(now, StaticCheck);
        }

        Assert.True(due);
        Assert.InRange(now, 3100 * TicksPerMs, 3116 * TicksPerMs);
        Assert.Equal(now, tracker.LastAcquire);
        Assert.Equal(100 * TicksPerMs, tracker.LastImage);
    }

    [Fact]
    public void NewImagesKeepTheCheckAwayAndChecksAreSpacedOut()
    {
        var tracker = new CaptureActivityTracker();
        tracker.Reset(0);
        for (long t = 16; t <= 6000; t += 16)
        {
            tracker.OnAcquire(t * TicksPerMs, imageUpdated: true);
            Assert.False(tracker.TryBeginStaticCheck(t * TicksPerMs, StaticCheck));
        }

        // Imagem parada: uma checagem, e a próxima só 3 s depois.
        Assert.True(tracker.TryBeginStaticCheck(9100 * TicksPerMs, StaticCheck));
        Assert.False(tracker.TryBeginStaticCheck(10_000 * TicksPerMs, StaticCheck));
        Assert.True(tracker.TryBeginStaticCheck(12_100 * TicksPerMs, StaticCheck));
    }
}
