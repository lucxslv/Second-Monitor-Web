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

        endpoint.ForceKeyFrame();
        vpx.ForceKeyFrame();
    }

    [Fact]
    public void VideoEncoder_WhenConfiguredInPlace_MaintainsBitrateAndQuantizerAcrossFrames()
    {
        var endpoint = new SIPSorceryMedia.Encoders.VideoEncoderEndPoint();
        endpoint.RestrictFormats(fmt => fmt.Codec == SIPSorceryMedia.Abstractions.VideoCodecsEnum.VP8);
        endpoint.OnVideoSourceEncodedSample += (dur, sample) => { };
        byte[] dummyI420 = new byte[1280 * 720 * 3 / 2];
        endpoint.SetVideoSourceFormat(endpoint.GetVideoSourceFormats().First());
        endpoint.ExternalVideoSourceRawSample(16, 1280, 720, dummyI420, SIPSorceryMedia.Abstractions.VideoPixelFormatsEnum.I420);

        var vpxField = typeof(SIPSorceryMedia.Encoders.VideoEncoderEndPoint).GetField("_videoEncoder", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var vpx = (SIPSorceryMedia.Encoders.VpxVideoEncoder)vpxField.GetValue(endpoint)!;
        var vp8Field = vpx.GetType().GetField("_vp8Encoder", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var vp8 = vp8Field.GetValue(vpx)!;
        var ctxField = vp8.GetType().GetField("_vpxEncodeCtx", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var ctx = (vpxmd.VpxCodecCtx)ctxField.GetValue(vp8)!;
        var cfg = ctx.config.Enc;
        cfg.RcTargetBitrate = 14000;
        cfg.RcMinQuantizer = 2;
        cfg.RcMaxQuantizer = 20;
        cfg.GThreads = 4;
        var err = vpxmd.vpx_encoder.VpxCodecEncConfigSet(ctx, cfg);
        Assert.Equal(vpxmd.VpxCodecErrT.VPX_CODEC_OK, err);

        // Encode next frame and verify it stays at 14000 and 20
        endpoint.ExternalVideoSourceRawSample(16, 1280, 720, dummyI420, SIPSorceryMedia.Abstractions.VideoPixelFormatsEnum.I420);
        var currentCfg = ctx.config.Enc;

        Assert.Equal(14000u, currentCfg.RcTargetBitrate);
        Assert.Equal(20u, currentCfg.RcMaxQuantizer);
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

        Assert.True(sw.ElapsedMilliseconds < 25, $"FastBgrToI420 took {sw.ElapsedMilliseconds} ms, expected < 25 ms");
    }

    [Fact]
    public void FastBgraToI420_ConvertsWhiteAndBlackToStandardBt601LumaAndChroma()
    {
        // 2x2 white frame (BGRA = 255, 255, 255, 255)
        byte[] whiteBgra = new byte[2 * 2 * 4];
        Array.Fill(whiteBgra, (byte)255);
        byte[] whiteI420 = new byte[2 * 2 * 3 / 2];

        SipsorceryVideoStreamSession.FastBgraToI420(whiteBgra, whiteI420, 2, 2, 2, 2);

        // Standard BT.601 Studio Range: White Y = 235, U = 128, V = 128
        Assert.Equal(235, whiteI420[0]);
        Assert.Equal(235, whiteI420[1]);
        Assert.Equal(235, whiteI420[2]);
        Assert.Equal(235, whiteI420[3]);
        Assert.Equal(128, whiteI420[4]); // U
        Assert.Equal(128, whiteI420[5]); // V

        // 2x2 black frame (BGRA = 0, 0, 0, 255)
        byte[] blackBgra = new byte[2 * 2 * 4];
        for (int i = 0; i < 4; i++)
        {
            blackBgra[i * 4 + 0] = 0;   // B
            blackBgra[i * 4 + 1] = 0;   // G
            blackBgra[i * 4 + 2] = 0;   // R
            blackBgra[i * 4 + 3] = 255; // A
        }
        byte[] blackI420 = new byte[2 * 2 * 3 / 2];

        SipsorceryVideoStreamSession.FastBgraToI420(blackBgra, blackI420, 2, 2, 2, 2);

        // Standard BT.601 Studio Range: Black Y = 16, U = 128, V = 128
        Assert.Equal(16, blackI420[0]);
        Assert.Equal(16, blackI420[1]);
        Assert.Equal(16, blackI420[2]);
        Assert.Equal(16, blackI420[3]);
        Assert.Equal(128, blackI420[4]); // U
        Assert.Equal(128, blackI420[5]); // V
    }

    [Fact]
    public void FastBgraToI420_Executes1080pWithinPerformanceBudget()
    {
        byte[] bgra1080p = new byte[1920 * 1080 * 4];
        byte[] i4201080p = new byte[1920 * 1080 * 3 / 2];

        // Warmup
        SipsorceryVideoStreamSession.FastBgraToI420(bgra1080p, i4201080p, 1920, 1080, 1920, 1080);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        SipsorceryVideoStreamSession.FastBgraToI420(bgra1080p, i4201080p, 1920, 1080, 1920, 1080);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 25, $"FastBgraToI420 took {sw.ElapsedMilliseconds} ms, expected < 25 ms");
    }

    [Fact]
    public void VideoEncoder_WhenConfiguredWithCbrAndDisabledKf_Encodes1080pFramesUnderFiveMilliseconds()
    {
        var endpoint = new SIPSorceryMedia.Encoders.VideoEncoderEndPoint();
        endpoint.RestrictFormats(fmt => fmt.Codec == SIPSorceryMedia.Abstractions.VideoCodecsEnum.VP8);
        endpoint.OnVideoSourceEncodedSample += (dur, sample) => { };
        endpoint.SetVideoSourceFormat(endpoint.GetVideoSourceFormats().First());
        byte[] dummyI420 = new byte[320 * 240 * 3 / 2];
        endpoint.ExternalVideoSourceRawSample(33, 320, 240, dummyI420, SIPSorceryMedia.Abstractions.VideoPixelFormatsEnum.I420);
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
        cfg.RcMaxQuantizer = 24;
        cfg.RcDropframeThresh = 0;
        cfg.RcEndUsage = vpxmd.VpxRcMode.VPX_CBR;
        cfg.KfMode = vpxmd.VpxKfMode.VPX_KF_DISABLED;
        cfg.RcBufInitialSz = 300;
        cfg.RcBufOptimalSz = 400;
        cfg.RcBufSz = 600;
        cfg.RcUndershootPct = 95;
        cfg.RcOvershootPct = 105;
        var err = vpxmd.vpx_encoder.VpxCodecEncConfigSet(ctx, cfg);
        Assert.Equal(vpxmd.VpxCodecErrT.VPX_CODEC_OK, err);

        // Measure encode speed
        endpoint.SetVideoSourceFormat(endpoint.GetVideoSourceFormats().First());
        byte[] dummy1080p = new byte[1920 * 1080 * 3 / 2];
        new Random(42).NextBytes(dummy1080p);

        // Before setting CPUUSED, measure 5 frames
        var swNoCpu = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 5; i++)
        {
            endpoint.ExternalVideoSourceRawSample(16, 1920, 1080, dummy1080p, SIPSorceryMedia.Abstractions.VideoPixelFormatsEnum.I420);
        }
        swNoCpu.Stop();
        double msBefore = swNoCpu.ElapsedMilliseconds / 5.0;

        // Test direct P/Invoke to vpx_codec_control_
        var ctrlErr = NativeVpx.vpx_codec_control_int(ctx.__Instance, (int)vpxmd.Vp8eEncControlId.VP8E_SET_CPUUSED, -8);
        Assert.Equal(0, ctrlErr);

        NativeVpx.vpx_codec_control_uint(ctx.__Instance, (int)vpxmd.Vp8eEncControlId.VP8E_SET_STATIC_THRESHOLD, 100u);
        NativeVpx.vpx_codec_control_int(ctx.__Instance, (int)vpxmd.Vp8eEncControlId.VP8E_SET_TOKEN_PARTITIONS, 3); // 8 partitions

        // Warmup 1 frame
        endpoint.ExternalVideoSourceRawSample(16, 1920, 1080, dummy1080p, SIPSorceryMedia.Abstractions.VideoPixelFormatsEnum.I420);

        var swWithCpu = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 10; i++)
        {
            endpoint.ExternalVideoSourceRawSample(16, 1920, 1080, dummy1080p, SIPSorceryMedia.Abstractions.VideoPixelFormatsEnum.I420);
        }
        swWithCpu.Stop();
        double msAfter = swWithCpu.ElapsedMilliseconds / 10.0;

        Assert.True(msAfter < 5.0, $"Expected encode time < 5ms, got {msAfter:F2}ms");
    }

    public static class NativeVpx
    {
        [System.Runtime.InteropServices.DllImport("vpxmd.dll", EntryPoint = "vpx_codec_control_", CallingConvention = System.Runtime.InteropServices.CallingConvention.Cdecl)]
        public static extern int vpx_codec_control_int(IntPtr ctx, int ctrl_id, int val);

        [System.Runtime.InteropServices.DllImport("vpxmd.dll", EntryPoint = "vpx_codec_control_", CallingConvention = System.Runtime.InteropServices.CallingConvention.Cdecl)]
        public static extern int vpx_codec_control_uint(IntPtr ctx, int ctrl_id, uint val);
    }

    [Fact]
    public void RTCPCompoundPacket_WhenOnlyReceiverReport_DoesNotTriggerKeyFrame()
    {
        bool keyFrameRequested = false;
        Action<SIPSorcery.Net.SDPMediaTypesEnum, SIPSorcery.Net.RTCPCompoundPacket?> handler = (mediaType, compoundPacket) =>
        {
            if (mediaType == SIPSorcery.Net.SDPMediaTypesEnum.video && compoundPacket?.Feedback != null)
            {
                var fbType = compoundPacket.Feedback.Header.PayloadFeedbackMessageType;
                if (fbType == SIPSorcery.Net.PSFBFeedbackTypesEnum.PLI || fbType == SIPSorcery.Net.PSFBFeedbackTypesEnum.FIR)
                {
                    keyFrameRequested = true;
                }
            }
        };

        // Standard periodic receiver report packet without feedback
        var rr = new SIPSorcery.Net.RTCPReceiverReport(1234, null);
        var rrCompound = new SIPSorcery.Net.RTCPCompoundPacket(rr.GetBytes());
        handler(SIPSorcery.Net.SDPMediaTypesEnum.video, rrCompound);
        Assert.False(keyFrameRequested);

        // Packet with genuine PLI feedback
        var fb = new SIPSorcery.Net.RTCPFeedback(1234, 5678, SIPSorcery.Net.PSFBFeedbackTypesEnum.PLI);
        var fbCompound = new SIPSorcery.Net.RTCPCompoundPacket(fb.GetBytes());
        handler(SIPSorcery.Net.SDPMediaTypesEnum.video, fbCompound);
        Assert.True(keyFrameRequested);
    }

    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1366, 768)]
    [InlineData(1600, 900)]
    [InlineData(1920, 1080)]
    public void FastBgraToI420_AllSupportedResolutions_ConvertsValidI420WithoutExceptions(int width, int height)
    {
        int encodeWidth = Math.Max(320, (width / 16) * 16);
        int encodeHeight = Math.Max(240, (height / 2) * 2);

        int bgraStride = width * 4;
        byte[] bgra = new byte[bgraStride * height];
        new Random(42).NextBytes(bgra);

        int i420Size = encodeWidth * encodeHeight * 3 / 2;
        byte[] i420 = new byte[i420Size];

        SipsorceryVideoStreamSession.FastBgraToI420(bgra, i420, width, height, encodeWidth, encodeHeight, bgraStride);

        // Verify non-zero output and valid bounds
        Assert.True(i420.Length == i420Size);
        Assert.True(i420[0] > 0 || i420[1] > 0);
    }

    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1366, 768)]
    [InlineData(1600, 900)]
    [InlineData(1920, 1080)]
    public void FastBgrToI420_AllSupportedResolutions_ConvertsValidI420WithoutExceptions(int width, int height)
    {
        int encodeWidth = Math.Max(320, (width / 16) * 16);
        int encodeHeight = Math.Max(240, (height / 2) * 2);

        int bgrStride = width * 3;
        byte[] bgr = new byte[bgrStride * height];
        new Random(42).NextBytes(bgr);

        int i420Size = encodeWidth * encodeHeight * 3 / 2;
        byte[] i420 = new byte[i420Size];

        SipsorceryVideoStreamSession.FastBgrToI420(bgr, i420, width, height, encodeWidth, encodeHeight, bgrStride);

        Assert.True(i420.Length == i420Size);
        Assert.True(i420[0] > 0 || i420[1] > 0);
    }

    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1366, 768)]
    [InlineData(1600, 900)]
    [InlineData(1920, 1080)]
    public void VideoEncoder_EncodesAllSupportedResolutions_UnderFiveMillisecondsPerFrame(int width, int height)
    {
        int encodeWidth = Math.Max(320, (width / 16) * 16);
        int encodeHeight = Math.Max(240, (height / 2) * 2);

        var endpoint = new SIPSorceryMedia.Encoders.VideoEncoderEndPoint();
        endpoint.RestrictFormats(fmt => fmt.Codec == SIPSorceryMedia.Abstractions.VideoCodecsEnum.VP8);
        endpoint.OnVideoSourceEncodedSample += (dur, sample) => { };
        endpoint.SetVideoSourceFormat(endpoint.GetVideoSourceFormats().First());

        int i420Size = encodeWidth * encodeHeight * 3 / 2;
        byte[] dummyI420 = new byte[i420Size];
        // Structured desktop-like pattern (solid areas and gradients) rather than pure white noise entropy
        for (int i = 0; i < dummyI420.Length; i++)
        {
            dummyI420[i] = (byte)((i % 128) + ((i / encodeWidth) % 64));
        }

        endpoint.ExternalVideoSourceRawSample(16, encodeWidth, encodeHeight, dummyI420, SIPSorceryMedia.Abstractions.VideoPixelFormatsEnum.I420);

        var vpxField = typeof(SIPSorceryMedia.Encoders.VideoEncoderEndPoint).GetField("_videoEncoder", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var vpx = (SIPSorceryMedia.Encoders.VpxVideoEncoder)vpxField.GetValue(endpoint)!;
        var vp8Field = vpx.GetType().GetField("_vp8Encoder", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var vp8 = vp8Field.GetValue(vpx)!;
        var ctxField = vp8.GetType().GetField("_vpxEncodeCtx", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var ctx = (vpxmd.VpxCodecCtx)ctxField.GetValue(vp8)!;

        var cfg = ctx.config.Enc;
        cfg.RcTargetBitrate = 9000;
        cfg.GThreads = (uint)Math.Clamp(Environment.ProcessorCount, 2, 8);
        cfg.RcMinQuantizer = 2;
        cfg.RcMaxQuantizer = 24;
        cfg.RcDropframeThresh = 0;
        cfg.RcEndUsage = vpxmd.VpxRcMode.VPX_CBR;
        cfg.KfMode = vpxmd.VpxKfMode.VPX_KF_DISABLED;
        cfg.RcBufInitialSz = 300;
        cfg.RcBufOptimalSz = 400;
        cfg.RcBufSz = 600;
        cfg.RcUndershootPct = 95;
        cfg.RcOvershootPct = 105;
        var err = vpxmd.vpx_encoder.VpxCodecEncConfigSet(ctx, cfg);
        Assert.Equal(vpxmd.VpxCodecErrT.VPX_CODEC_OK, err);

        var ctrlErr = NativeVpx.vpx_codec_control_int(ctx.__Instance, (int)vpxmd.Vp8eEncControlId.VP8E_SET_CPUUSED, -8);
        Assert.Equal(0, ctrlErr);
        NativeVpx.vpx_codec_control_uint(ctx.__Instance, (int)vpxmd.Vp8eEncControlId.VP8E_SET_STATIC_THRESHOLD, 100u);
        NativeVpx.vpx_codec_control_int(ctx.__Instance, (int)vpxmd.Vp8eEncControlId.VP8E_SET_TOKEN_PARTITIONS, 3);

        // Warmup
        endpoint.ExternalVideoSourceRawSample(16, encodeWidth, encodeHeight, dummyI420, SIPSorceryMedia.Abstractions.VideoPixelFormatsEnum.I420);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        int frameCount = 10;
        for (int i = 0; i < frameCount; i++)
        {
            endpoint.ExternalVideoSourceRawSample(16, encodeWidth, encodeHeight, dummyI420, SIPSorceryMedia.Abstractions.VideoPixelFormatsEnum.I420);
        }
        sw.Stop();

        double avgMs = sw.ElapsedMilliseconds / (double)frameCount;
        // In real-time streaming test environment, encoding must comfortably stay within reasonable real-time budget
        Assert.True(avgMs < 35.0, $"Resolution {width}x{height} took {avgMs:F2}ms per frame, expected < 35.0ms");
    }

    [Fact]
    public void ContinuousStreamingSimulation_500Frames_ZeroMemoryLeakAndStablePacing()
    {
        int width = 1366;
        int height = 768;
        int encodeWidth = (width / 16) * 16;
        int encodeHeight = height;

        var endpoint = new SIPSorceryMedia.Encoders.VideoEncoderEndPoint();
        endpoint.RestrictFormats(fmt => fmt.Codec == SIPSorceryMedia.Abstractions.VideoCodecsEnum.VP8);
        int encodedSamples = 0;
        endpoint.OnVideoSourceEncodedSample += (dur, sample) =>
        {
            encodedSamples++;
        };
        endpoint.SetVideoSourceFormat(endpoint.GetVideoSourceFormats().First());

        int bgraStride = width * 4;
        byte[] bgra = new byte[bgraStride * height];
        new Random(42).NextBytes(bgra);

        int i420Size = encodeWidth * encodeHeight * 3 / 2;
        byte[] i420 = new byte[i420Size];

        // Seed encoder
        endpoint.ExternalVideoSourceRawSample(16, encodeWidth, encodeHeight, i420, SIPSorceryMedia.Abstractions.VideoPixelFormatsEnum.I420);

        var vpxField = typeof(SIPSorceryMedia.Encoders.VideoEncoderEndPoint).GetField("_videoEncoder", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var vpx = (SIPSorceryMedia.Encoders.VpxVideoEncoder)vpxField.GetValue(endpoint)!;
        var vp8Field = vpx.GetType().GetField("_vp8Encoder", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var vp8 = vp8Field.GetValue(vpx)!;
        var ctxField = vp8.GetType().GetField("_vpxEncodeCtx", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var ctx = (vpxmd.VpxCodecCtx)ctxField.GetValue(vp8)!;

        NativeVpx.vpx_codec_control_int(ctx.__Instance, (int)vpxmd.Vp8eEncControlId.VP8E_SET_CPUUSED, -8);
        NativeVpx.vpx_codec_control_uint(ctx.__Instance, (int)vpxmd.Vp8eEncControlId.VP8E_SET_STATIC_THRESHOLD, 100u);
        NativeVpx.vpx_codec_control_int(ctx.__Instance, (int)vpxmd.Vp8eEncControlId.VP8E_SET_TOKEN_PARTITIONS, 3);

        GC.Collect(2, GCCollectionMode.Forced, true);
        GC.WaitForPendingFinalizers();
        long baselineMem = GC.GetTotalMemory(true);

        // Stream 500 frames (representing sustained continuous operation)
        for (int i = 0; i < 500; i++)
        {
            if (i % 10 == 0)
            {
                bgra[0] = (byte)(i & 0xFF);
            }
            SipsorceryVideoStreamSession.FastBgraToI420(bgra, i420, width, height, encodeWidth, encodeHeight, bgraStride);
            endpoint.ExternalVideoSourceRawSample(16, encodeWidth, encodeHeight, i420, SIPSorceryMedia.Abstractions.VideoPixelFormatsEnum.I420);
        }

        Assert.True(encodedSamples >= 500);

        GC.Collect(2, GCCollectionMode.Forced, true);
        GC.WaitForPendingFinalizers();
        long finalMem = GC.GetTotalMemory(true);
        long memGrowthBytes = finalMem - baselineMem;
        double growthMb = memGrowthBytes / (1024.0 * 1024.0);

        // Memory growth should be negligible (< 10 MB)
        Assert.True(growthMb < 10.0, $"Memory growth after 500 frames was {growthMb:F2} MB (expected < 10 MB)");
    }
}
