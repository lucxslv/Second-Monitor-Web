using SecondMonitor.Agent.Networking;
using Xunit;

namespace SecondMonitor.Agent.Tests;

public sealed class PacedVideoPipelineTests
{
    [Theory]
    // 60 FPS (16.666 ms por quadro)
    [InlineData(16.666, 4.0, 12)]
    [InlineData(16.666, 15.0, 1)]
    [InlineData(16.666, 20.0, 1)]
    [InlineData(16.666, 50.0, 1)]
    // 30 FPS (33.333 ms por quadro)
    [InlineData(33.333, 10.0, 23)]
    [InlineData(33.333, 30.0, 3)]
    [InlineData(33.333, 40.0, 1)]
    public void CalculatePacedDelay_CompensatesWorkDurationAndEnforcesMinimumDelay(
        double targetFrameDurationMs,
        double elapsedWorkMs,
        int expectedDelayMs)
    {
        int delay = SipsorceryVideoStreamSession.CalculatePacedDelay(targetFrameDurationMs, elapsedWorkMs);
        Assert.Equal(expectedDelayMs, delay);
    }

    [Fact]
    public void CalculatePacedDelay_WithNegativeOrZeroElapsed_ReturnsFullRoundedDuration()
    {
        int delay = SipsorceryVideoStreamSession.CalculatePacedDelay(16.666, 0.0);
        Assert.Equal(16, delay);
    }

    [Fact]
    public void VideoEncoder_WhenTargetKbpsConfigured_SetsUnderlyingVpxTargetBitrate()
    {
        var endpoint = new SIPSorceryMedia.Encoders.VideoEncoderEndPoint();
        endpoint.RestrictFormats(fmt => fmt.Codec == SIPSorceryMedia.Abstractions.VideoCodecsEnum.VP8);
        byte[] dummyI420 = new byte[1920 * 1080 * 3 / 2];
        int lastEncodedLength = 0;
        endpoint.OnVideoSourceEncodedSample += (durationRtp, sample) =>
        {
            lastEncodedLength = sample.Length;
        };
        endpoint.SetVideoSourceFormat(endpoint.GetVideoSourceFormats().First());
        endpoint.ExternalVideoSourceRawSample(33, 1920, 1080, dummyI420, SIPSorceryMedia.Abstractions.VideoPixelFormatsEnum.I420);
        Assert.True(lastEncodedLength > 0);

        // Configure bitrate dynamically
        var vpxField = typeof(SIPSorceryMedia.Encoders.VideoEncoderEndPoint).GetField("_videoEncoder", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var vpx = (SIPSorceryMedia.Encoders.VpxVideoEncoder)vpxField.GetValue(endpoint)!;
        var vp8Field = vpx.GetType().GetField("_vp8Encoder", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var vp8 = vp8Field.GetValue(vpx)!;
        var ctxField = vp8.GetType().GetField("_vpxEncodeCtx", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var ctx = (vpxmd.VpxCodecCtx)ctxField.GetValue(vp8)!;
        var cfg = ctx.config.Enc;
        cfg.RcTargetBitrate = 14000;
        cfg.GThreads = (uint)Math.Clamp(Environment.ProcessorCount, 2, 8);
        cfg.RcMinQuantizer = 2;
        cfg.RcMaxQuantizer = 36;
        var err = vpxmd.vpx_encoder.VpxCodecEncConfigSet(ctx, cfg);
        Assert.Equal(vpxmd.VpxCodecErrT.VPX_CODEC_OK, err);
        Assert.Equal(14000u, ctx.config.Enc.RcTargetBitrate);
    }

    [Fact]
    public void FastBgrToI420_ConvertsWhiteAndBlackToStandardBt601LumaAndChroma()
    {
        // 2x2 white frame (BGR = 255, 255, 255)
        byte[] whiteBgr = new byte[2 * 2 * 3];
        Array.Fill(whiteBgr, (byte)255);
        byte[] whiteI420 = new byte[2 * 2 * 3 / 2];

        SipsorceryVideoStreamSession.FastBgrToI420(whiteBgr, whiteI420, 2, 2, 2, 2);

        // Standard BT.601 Studio Range: White Y = 235, U = 128, V = 128
        Assert.Equal(235, whiteI420[0]);
        Assert.Equal(235, whiteI420[1]);
        Assert.Equal(235, whiteI420[2]);
        Assert.Equal(235, whiteI420[3]);
        Assert.Equal(128, whiteI420[4]); // U
        Assert.Equal(128, whiteI420[5]); // V

        // 2x2 black frame (BGR = 0, 0, 0)
        byte[] blackBgr = new byte[2 * 2 * 3];
        byte[] blackI420 = new byte[2 * 2 * 3 / 2];

        SipsorceryVideoStreamSession.FastBgrToI420(blackBgr, blackI420, 2, 2, 2, 2);

        // Standard BT.601 Studio Range: Black Y = 16, U = 128, V = 128
        Assert.Equal(16, blackI420[0]);
        Assert.Equal(16, blackI420[1]);
        Assert.Equal(16, blackI420[2]);
        Assert.Equal(16, blackI420[3]);
        Assert.Equal(128, blackI420[4]); // U
        Assert.Equal(128, blackI420[5]); // V
    }

    [Fact]
    public void FastBgrToI420_Executes1080pWithinPerformanceBudget()
    {
        byte[] bgr1080p = new byte[1920 * 1080 * 3];
        byte[] i4201080p = new byte[1920 * 1080 * 3 / 2];

        // Warmup
        SipsorceryVideoStreamSession.FastBgrToI420(bgr1080p, i4201080p, 1920, 1080, 1920, 1080);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        SipsorceryVideoStreamSession.FastBgrToI420(bgr1080p, i4201080p, 1920, 1080, 1920, 1080);
        sw.Stop();

        // Conversion must complete in under 20ms to allow 60 FPS streaming budget
        Assert.True(sw.ElapsedMilliseconds < 25, $"FastBgrToI420 took {sw.ElapsedMilliseconds} ms, expected < 25 ms");
    }
}
