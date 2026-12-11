using SecondMonitor.Agent.Streaming;
using SIPSorceryMedia.Abstractions;
using SIPSorceryMedia.Encoders;
using Xunit;

namespace SecondMonitor.Agent.Tests;

/// <summary>
/// O que sai do encoder para cada tela de cliente: largura múltipla de 16
/// (decodificadores de hardware de Chromebooks congelavam com 1366) e a tela
/// inteira dentro do quadro.
/// </summary>
public sealed class Vp8EncodeSizeTests
{
    [Theory]
    [InlineData(1366, 768)]
    [InlineData(1858, 1238)]
    [InlineData(1920, 1080)]
    [InlineData(1228, 768)]
    public void KeyframeHeader_HasWidthMultipleOf16ThatHoldsTheWholeScreen(int contentWidth, int contentHeight)
    {
        int width = VideoFrameGeometry.AlignEncodeWidth(contentWidth);
        int height = VideoFrameGeometry.AlignEncodeHeight(contentHeight);

        using var encoder = new VpxVideoEncoder();
        byte[] i420 = new byte[width * height * 3 / 2];
        for (int i = width * height; i < i420.Length; i++) i420[i] = 128;
        byte[]? encoded = null;
        for (int f = 0; f < 3 && encoded is null; f++)
        {
            encoded = encoder.EncodeVideo(width, height, i420, VideoPixelFormatsEnum.I420, VideoCodecsEnum.VP8);
        }

        Assert.NotNull(encoded);
        // Cabeçalho de keyframe VP8: bytes 6..9 = largura/altura (14 bits LE).
        int headerWidth = (encoded![6] | encoded[7] << 8) & 0x3FFF;
        int headerHeight = (encoded[8] | encoded[9] << 8) & 0x3FFF;
        Assert.Equal(0, headerWidth % 16);
        Assert.True(headerWidth >= contentWidth);
        Assert.Equal(VideoFrameGeometry.ContentWidth(contentWidth), contentWidth);
        Assert.Equal(height, headerHeight);
    }
}
