using SecondMonitor.Agent.Networking;
using SIPSorceryMedia.Abstractions;
using SIPSorceryMedia.Encoders;
using Xunit;

namespace SecondMonitor.Agent.Tests;

/// <summary>
/// Roda o libvpx de verdade: o que importa aqui e o comportamento do encoder
/// nativo depois da reconfiguracao, nao a chamada em si.
/// </summary>
public sealed class Vp8EncoderTunerTests
{
    private const int Width = 640;
    private const int Height = 360;

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(6, 3)]
    [InlineData(12, 4)]
    [InlineData(32, 4)]
    public void RecommendedThreadCount_UsesHalfTheCoresCappedAtFour(int processors, int expected)
    {
        Assert.Equal(expected, Vp8EncoderTuner.RecommendedThreadCount(processors));
    }

    [Fact]
    public void EnsureConfigured_ReconfiguresOnceAndTheNextFrameIsAKeyFrame()
    {
        var encoder = new VpxVideoEncoder();
        var tuner = new Vp8EncoderTuner(threadCount: 2);
        var frames = MovingFrames(4);

        Assert.False(tuner.EnsureConfigured(encoder, Width, Height, 60, 4000)); // encoder ainda nao existe
        Assert.NotEmpty(Encode(encoder, frames[0]));

        Assert.True(tuner.EnsureConfigured(encoder, Width, Height, 60, 4000));
        Assert.False(tuner.EnsureConfigured(encoder, Width, Height, 60, 4000)); // idempotente

        byte[] afterReinit = Encode(encoder, frames[1]);
        Assert.True(IsVp8KeyFrame(afterReinit), "o primeiro quadro do encoder novo precisa ser keyframe");
        Assert.False(IsVp8KeyFrame(Encode(encoder, frames[2])));

        var ctx = Vp8EncoderTuner.GetContext(encoder);
        Assert.NotNull(ctx);
        Assert.Equal(2u, ctx!.config.Enc.GThreads);
        Assert.Equal(60, ctx.config.Enc.GTimebase.Den);
    }

    /// <summary>
    /// Regressao do timebase: com a configuracao padrao do SIPSorcery (1/30) o
    /// libvpx dava a cada quadro o orcamento de 30 FPS e o bitrate real a 60 FPS
    /// saia o dobro do alvo.
    /// </summary>
    [Fact]
    public void RateControl_HitsTheTargetBitrateAtSixtyFps()
    {
        const int fps = 60;
        const int targetKbps = 3000;
        var encoder = new VpxVideoEncoder();
        var tuner = new Vp8EncoderTuner(threadCount: 2);
        var frames = MovingFrames(fps);

        Encode(encoder, frames[0]);
        tuner.EnsureConfigured(encoder, Width, Height, fps, targetKbps);

        // 1 s de aquecimento do controle de taxa, depois 2 s medidos.
        for (int i = 0; i < fps; i++)
        {
            Encode(encoder, frames[i % frames.Length]);
        }

        long bytes = 0;
        for (int i = 0; i < 2 * fps; i++)
        {
            bytes += Encode(encoder, frames[i % frames.Length]).Length;
        }

        double actualKbps = bytes * 8.0 / 1000.0 / 2.0;
        Assert.InRange(actualKbps, targetKbps * 0.6, targetKbps * 1.4);
    }

    private static byte[] Encode(VpxVideoEncoder encoder, byte[] i420) =>
        encoder.EncodeVideo(Width, Height, i420, VideoPixelFormatsEnum.I420, VideoCodecsEnum.VP8) ?? Array.Empty<byte>();

    /// <summary>Bit 0 do primeiro byte do quadro VP8: 0 = keyframe (RFC 6386).</summary>
    private static bool IsVp8KeyFrame(byte[] frame) => frame.Length > 0 && (frame[0] & 0x01) == 0;

    /// <summary>
    /// Textura com detalhe que anda alguns pixels por quadro, como uma camera de
    /// jogo: conteudo parado nao exercita o controle de taxa.
    /// </summary>
    private static byte[][] MovingFrames(int count)
    {
        const int textureSize = 1024;
        var random = new Random(7);
        var texture = new byte[textureSize * textureSize];
        for (int y = 0; y < textureSize; y++)
        {
            for (int x = 0; x < textureSize; x++)
            {
                int checker = (((x / 16) ^ (y / 16)) & 1) * 80;
                texture[y * textureSize + x] = (byte)(checker + random.Next(0, 90) + 40);
            }
        }

        var frames = new byte[count][];
        for (int n = 0; n < count; n++)
        {
            var frame = new byte[Width * Height * 3 / 2];
            int offsetX = n * 7, offsetY = n * 3;
            for (int y = 0; y < Height; y++)
            {
                for (int x = 0; x < Width; x++)
                {
                    frame[y * Width + x] = texture[((y + offsetY) % textureSize) * textureSize + (x + offsetX) % textureSize];
                }
            }

            Array.Fill(frame, (byte)128, Width * Height, Width * Height / 2);
            frames[n] = frame;
        }

        return frames;
    }
}
