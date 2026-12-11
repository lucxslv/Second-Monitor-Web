using SIPSorceryMedia.Abstractions;
using SIPSorceryMedia.Encoders;
using Xunit;
using Xunit.Abstractions;

namespace SecondMonitor.Agent.Tests;

public sealed class Vp8ExactSizeEncodeTests
{
    private readonly ITestOutputHelper _out;
    public Vp8ExactSizeEncodeTests(ITestOutputHelper output) => _out = output;

    [Theory]
    [InlineData(1366, 768)]
    [InlineData(1536, 864)]
    [InlineData(2256, 1504)]
    [InlineData(1920, 1200)]
    public void Encode_KeepsTheExactClientSizeInTheKeyframeHeader(int width, int height)
    {
        using var encoder = new VpxVideoEncoder();
        byte[] i420 = new byte[width * height * 3 / 2];
        for (int i = 0; i < width * height; i++) i420[i] = (byte)(16 + (i % width) * 200 / width);
        for (int i = width * height; i < i420.Length; i++) i420[i] = 128;
        byte[]? encoded = null;
        for (int f = 0; f < 3 && encoded is null; f++)
            encoded = encoder.EncodeVideo(width, height, i420, VideoPixelFormatsEnum.I420, VideoCodecsEnum.VP8);
        Assert.NotNull(encoded);
        // Cabecalho de keyframe VP8: bytes 3..5 = 9d 01 2a; 6..9 = largura/altura (14 bits LE).
        int w = (encoded![6] | encoded[7] << 8) & 0x3FFF;
        int h = (encoded[8] | encoded[9] << 8) & 0x3FFF;
        _out.WriteLine($"{width}x{height}: {encoded.Length} bytes, header {w}x{h}");
        Assert.Equal(width, w);
        Assert.Equal(height, h);
    }
}
