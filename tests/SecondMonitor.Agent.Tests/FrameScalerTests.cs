using SecondMonitor.Agent.Capture;
using Xunit;

namespace SecondMonitor.Agent.Tests;

/// <summary>Redução da tela com filtro (antes nearest-neighbor, que serrilhava texto e bordas).</summary>
public sealed class FrameScalerTests
{
    [Theory]
    [InlineData(1920, 1080, 1366, 768)]
    [InlineData(1366, 768, 1360, 768)]
    [InlineData(3840, 2160, 1366, 768)]
    [InlineData(1280, 720, 1920, 1080)]
    [InlineData(1917, 1079, 1366, 768)] // sobra fora dos vetores
    public unsafe void VectorizedOutput_MatchesTheScalarSampleOnEveryChannel(int sw, int sh, int tw, int th)
    {
        int stride = (sw * 4) + 64;
        var source = new byte[stride * sh];
        new Random(11).NextBytes(source);
        var target = Scale(source, stride, sw, sh, tw, th);

        var scaler = new FrameScaler(sw, sh, tw, th);
        for (int y = 0; y < th; y += y is 0 ? 1 : 37)
        {
            for (int x = 0; x < tw; x++)
            {
                for (int c = 0; c < 3; c++)
                {
                    byte expected = scaler.Sample(source, stride, x, y, c);
                    Assert.True(expected == target[(((y * tw) + x) * 4) + c], $"({x},{y}) canal {c}");
                }
            }
        }

        Assert.Equal(target[^4..^1], new[] { 0, 1, 2 }.Select(c => scaler.Sample(source, stride, tw - 1, th - 1, c)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(127)]
    [InlineData(255)]
    public void FlatColor_StaysExactlyTheSame(byte value)
    {
        var source = new byte[1920 * 1080 * 4];
        Array.Fill(source, value);
        Assert.All(Scale(source, 1920 * 4, 1920, 1080, 1366, 768).Distinct(), b => Assert.Equal(value, b));
    }

    [Fact]
    public void OnePixelLines_NeverDisappear()
    {
        // Linhas verticais de 1 px a cada 10: no nearest-neighbor 3 de cada 10 sumiam.
        const int sw = 1920, sh = 64, tw = 1366, th = 46;
        var source = new byte[sw * sh * 4];
        Array.Fill(source, (byte)255);
        for (int y = 0; y < sh; y++)
        {
            for (int x = 5; x < sw; x += 10)
            {
                source.AsSpan(((y * sw) + x) * 4, 4).Clear();
            }
        }

        var target = Scale(source, sw * 4, sw, sh, tw, th);
        for (int x = 5; x < sw; x += 10)
        {
            int center = (int)((x + 0.5) * tw / sw);
            int darkest = Enumerable.Range(Math.Max(0, center - 1), 3).Where(i => i < tw).Min(i => target[((20 * tw) + i) * 4]);
            Assert.True(darkest < 170, $"a linha em x={x} quase sumiu ({darkest})");
        }
    }

    [Theory]
    [InlineData(3)]    // poucas: só as regiões
    [InlineData(80)]   // muitas, ainda em separado
    [InlineData(1500)] // passa a refazer a tela inteira
    public unsafe void ScaleRegions_GivesTheSameFrameAsScalingEverything(int count)
    {
        const int sw = 1920, sh = 1080, tw = 1366, th = 768;
        var random = new Random(count);
        var source = new byte[sw * sh * 4];
        random.NextBytes(source);
        var target = Scale(source, sw * 4, sw, sh, tw, th);

        var regions = new Vortice.RawRect[count];
        for (int i = 0; i < count; i++)
        {
            int x = random.Next(sw - 16);
            int y = random.Next(sh - 16);
            regions[i] = new Vortice.RawRect(x, y, x + random.Next(1, 17), y + random.Next(1, 17));
            for (int row = regions[i].Top; row < regions[i].Bottom; row++)
            {
                random.NextBytes(source.AsSpan(((row * sw) + x) * 4, (regions[i].Right - x) * 4));
            }
        }

        fixed (byte* pSource = source)
        fixed (byte* pTarget = target)
        {
            new FrameScaler(sw, sh, tw, th).ScaleRegions(pSource, sw * 4, pTarget, tw * 4, regions);
        }

        Assert.True(Scale(source, sw * 4, sw, sh, tw, th).AsSpan().SequenceEqual(target));
    }

    internal static unsafe byte[] Scale(byte[] source, int stride, int sw, int sh, int tw, int th)
    {
        var target = new byte[tw * th * 4];
        fixed (byte* pSource = source)
        fixed (byte* pTarget = target)
        {
            new FrameScaler(sw, sh, tw, th).ScaleAll(pSource, stride, pTarget, tw * 4);
        }

        return target;
    }
}
