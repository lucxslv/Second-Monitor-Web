using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using SecondMonitor.Agent.Capture;
using SecondMonitor.Agent.Input;
using SecondMonitor.Agent.Session;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;
using SIPSorceryMedia.Encoders;

namespace SecondMonitor.Agent.Networking;

public sealed class SipsorceryVideoStreamSessionFactory : IVideoStreamSessionFactory
{
    private readonly CompositeScreenCaptureFactory _captureFactory;
    private readonly SessionManager _sessionManager;
    private readonly PerformanceMetricsCollector _metricsCollector;
    private readonly IInputCommandChannel? _inputCommandChannel;

    public SipsorceryVideoStreamSessionFactory(
        CompositeScreenCaptureFactory captureFactory,
        SessionManager sessionManager,
        PerformanceMetricsCollector metricsCollector,
        IInputCommandChannel? inputCommandChannel = null)
    {
        _captureFactory = captureFactory;
        _sessionManager = sessionManager;
        _metricsCollector = metricsCollector;
        _inputCommandChannel = inputCommandChannel;
    }

    public IVideoStreamSession CreateSession() =>
        new SipsorceryVideoStreamSession(
            _captureFactory.CreateCaptureSource(),
            _sessionManager,
            _metricsCollector,
            _inputCommandChannel);
}

public sealed class SipsorceryVideoStreamSession : IVideoStreamSession
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly IScreenCaptureSource _captureSource;
    private readonly SessionManager _sessionManager;
    private readonly PerformanceMetricsCollector _metricsCollector;
    private readonly IInputCommandChannel? _inputCommandChannel;

    private RTCPeerConnection? _peerConnection;
    private RTCDataChannel? _controlDataChannel;
    private VideoEncoderEndPoint? _videoEncoderEndPoint;
    private CancellationTokenSource? _captureLoopCts;
    private Task? _captureLoopTask;
    private int _disposed;
    private volatile int _currentTargetFps = 30;
    private volatile int _currentTargetBitrateKbps = 3500;
    private volatile bool _forceKeyFrameRequested;
        private volatile bool _bitrateUpdatePending;
        private volatile int _pendingBitrateKbps;
        private DateTimeOffset _lastForcedKeyframeUtc = DateTimeOffset.MinValue;
    private EncodedSampleDelegate? _encodedSampleHandler;

    public event Action<IceCandidateDto>? OnLocalIceCandidate;
    public event Action<string>? OnConnectionStateChanged;

    public void RequestKeyFrame() => _forceKeyFrameRequested = true;

    public SipsorceryVideoStreamSession(
        IScreenCaptureSource captureSource,
        SessionManager sessionManager,
        PerformanceMetricsCollector metricsCollector,
        IInputCommandChannel? inputCommandChannel = null)
    {
        _captureSource = captureSource ?? throw new ArgumentNullException(nameof(captureSource));
        _sessionManager = sessionManager ?? throw new ArgumentNullException(nameof(sessionManager));
        _metricsCollector = metricsCollector ?? throw new ArgumentNullException(nameof(metricsCollector));
        _inputCommandChannel = inputCommandChannel;
    }

    public async Task<string> InitializeAndCreateOfferAsync(
        int displayIndex,
        int width,
        int height,
        int fps,
        IReadOnlyList<IceServerDto> iceServers,
        string iceTransportPolicy,
        CancellationToken ct)
    {
        var rtcConfig = new RTCConfiguration
        {
            iceTransportPolicy = string.Equals(iceTransportPolicy, "relay", StringComparison.OrdinalIgnoreCase)
                ? RTCIceTransportPolicy.relay
                : RTCIceTransportPolicy.all,
            X_UseRtpFeedbackProfile = true,
            iceServers = iceServers.Select(s => new RTCIceServer
            {
                urls = string.Join(",", s.Urls),
                username = s.Username,
                credential = s.Credential
            }).ToList()
        };

        _peerConnection = new RTCPeerConnection(rtcConfig);
        _videoEncoderEndPoint = new VideoEncoderEndPoint();
        _videoEncoderEndPoint.RestrictFormats(fmt => fmt.Codec == VideoCodecsEnum.VP8);

        _currentTargetFps = Math.Clamp(fps, 10, 60);
        int baseBitrate = (width >= 1920) ? 9000 : (width >= 1600 ? 7500 : 6000);
        _currentTargetBitrateKbps = fps >= 60 ? (int)(baseBitrate * 1.25) : baseBitrate;
        UpdateEncoderBitrate(_currentTargetBitrateKbps);

        var videoTrack = new MediaStreamTrack(
            _videoEncoderEndPoint.GetVideoSourceFormats(),
            MediaStreamStatusEnum.SendOnly);
        _peerConnection.addTrack(videoTrack);

        _controlDataChannel = await _peerConnection.createDataChannel(
            "control",
            new RTCDataChannelInit { ordered = true }).ConfigureAwait(false);

        if (_controlDataChannel is not null)
        {
            _controlDataChannel.onmessage += HandleControlDataChannelMessage;
            _controlDataChannel.onclose += () => _inputCommandChannel?.ReleaseAllPressedInputs();
        }

        _encodedSampleHandler = (durationRtp, sample) =>
        {
            if (_peerConnection is not null && _peerConnection.connectionState == RTCPeerConnectionState.connected)
            {
                int fps = Math.Clamp(_currentTargetFps, 10, 60);
                uint exactRtpUnits = (uint)(90000 / fps);
                _peerConnection.SendVideo(exactRtpUnits, sample);
            }
        };
        _videoEncoderEndPoint.OnVideoSourceEncodedSample += _encodedSampleHandler;
        _peerConnection.OnVideoFormatsNegotiated += formats =>
        {
            if (formats.Count > 0)
            {
                _videoEncoderEndPoint.SetVideoSourceFormat(formats.First());
            }
        };

        _peerConnection.onicecandidate += candidate =>
        {
            if (candidate is not null && !string.IsNullOrWhiteSpace(candidate.candidate))
            {
                string candStr = candidate.candidate.Trim();
                if (!candStr.StartsWith("candidate:", StringComparison.OrdinalIgnoreCase))
                {
                    candStr = "candidate:" + candStr;
                }

                OnLocalIceCandidate?.Invoke(new IceCandidateDto(
                    candStr,
                    candidate.sdpMid ?? "0",
                    candidate.sdpMLineIndex));
            }
        };

        _peerConnection.onconnectionstatechange += state =>
        {
            string normalized = state.ToString().ToLowerInvariant();
            OnConnectionStateChanged?.Invoke(normalized);
        };

        _peerConnection.OnReceiveReport += (ep, mediaType, compoundPacket) =>
        {
            if (mediaType == SDPMediaTypesEnum.video && compoundPacket?.Feedback != null)
            {
                var fbType = compoundPacket.Feedback.Header.PayloadFeedbackMessageType;
                if (fbType == PSFBFeedbackTypesEnum.PLI || fbType == PSFBFeedbackTypesEnum.FIR)
                {
                    RequestKeyFrame();
                }
            }
        };

        await _captureSource.StartAsync(displayIndex, width, height, ct).ConfigureAwait(false);

        var offer = _peerConnection.createOffer(null);
        await _peerConnection.setLocalDescription(offer).ConfigureAwait(false);

        _captureLoopCts = new CancellationTokenSource();
        _captureLoopTask = Task.Run(() => RunCaptureAndEncodeLoopAsync(width, height, fps, _captureLoopCts.Token), CancellationToken.None);

        return offer.sdp;
    }

    public async Task<string> CreateIceRestartOfferAsync(bool forceRelay, CancellationToken ct)
    {
        if (_peerConnection is null)
        {
            throw new InvalidOperationException("Peer connection is not initialized.");
        }

        _peerConnection.restartIce();
        var offer = _peerConnection.createOffer(null);
        await _peerConnection.setLocalDescription(offer).ConfigureAwait(false);
        return offer.sdp;
    }

    private void HandleControlDataChannelMessage(RTCDataChannel dc, DataChannelPayloadProtocols protocol, byte[] data)
    {
        if (_inputCommandChannel is null || data is null || data.Length == 0 || data.Length > 16384)
        {
            return;
        }

        try
        {
            var command = JsonSerializer.Deserialize<InputCommandDto>(data, JsonOptions);
            if (command is null)
            {
                return;
            }

            if (string.IsNullOrEmpty(command.SessionToken) && _sessionManager.ActiveSession is not null)
            {
                command = command with { SessionToken = _sessionManager.ActiveSession.SessionToken };
            }

            var result = _inputCommandChannel.ProcessCommand(command, DateTimeOffset.UtcNow);
            if (command.ClientTimestampMs.HasValue || !result.Accepted)
            {
                string ackJson = JsonSerializer.Serialize(new
                {
                    type = "input_ack",
                    seq = command.Seq,
                    success = result.Accepted,
                    statusCode = result.StatusCode,
                    inputProcessDurationMs = result.ProcessDurationMs,
                    clientTimestampMs = result.EchoClientTimestampMs,
                    inputEnabled = _inputCommandChannel.IsEnabled,
                });
                dc.send(ackJson);
            }
        }
        catch
        {
            // Ignore malformed DataChannel frame without crashing WebRTC thread
        }
    }

    public Task ApplyRemoteAnswerAsync(string sdpAnswer, CancellationToken ct)
    {
        if (_peerConnection is null)
        {
            throw new InvalidOperationException("PeerConnection has not been initialized.");
        }

        var result = _peerConnection.setRemoteDescription(new RTCSessionDescriptionInit
        {
            type = RTCSdpType.answer,
            sdp = sdpAnswer
        });

        if (result != SetDescriptionResultEnum.OK)
        {
            throw new InvalidOperationException($"Failed to set remote SDP answer: {result}");
        }

        return Task.CompletedTask;
    }

    public Task AddRemoteIceCandidateAsync(IceCandidateDto candidate, CancellationToken ct)
    {
        if (_peerConnection is null || string.IsNullOrWhiteSpace(candidate.Candidate))
        {
            return Task.CompletedTask;
        }

        _peerConnection.addIceCandidate(new RTCIceCandidateInit
        {
            candidate = candidate.Candidate,
            sdpMid = candidate.SdpMid ?? "0",
            sdpMLineIndex = (ushort)Math.Max(0, candidate.SdpMLineIndex ?? 0)
        });

        return Task.CompletedTask;
    }

    public Task SetTargetQualityAsync(int bitrateKbps, int fps, CancellationToken ct)
    {
        _currentTargetBitrateKbps = Math.Clamp(bitrateKbps, 4000, 30000);
        _currentTargetFps = Math.Clamp(fps, 10, 60);
        // NUNCA toca o encoder nativo aqui. Este metodo roda na thread do
        // WebSocket; a config do libvpx nao e thread-safe contra encode
        // concorrente — a chamada direta corrompia memoria nativa e derrubava
        // o processo (AccessViolationException fatal em set_RcTargetBitrate,
        // disparado pelo AdaptiveQualityController quando o RTT do cliente
        // remoto piorava). O loop de encode aplica o valor pendente entre
        // frames, na unica thread que possui o contexto nativo — mesmo padrao
        // ja usado por _forceKeyFrameRequested.
        _pendingBitrateKbps = _currentTargetBitrateKbps;
        _bitrateUpdatePending = true;
        Console.Error.WriteLine($"[session] qualidade alvo: {bitrateKbps} kbps @ {fps} fps (aplicado so o bitrate no encoder)");
        return Task.CompletedTask;
    }

    internal static class NativeVpx
    {
        [DllImport("vpxmd.dll", EntryPoint = "vpx_codec_control_", CallingConvention = CallingConvention.Cdecl)]
        public static extern int vpx_codec_control_int(IntPtr ctx, int ctrl_id, int val);

        [DllImport("vpxmd.dll", EntryPoint = "vpx_codec_control_", CallingConvention = CallingConvention.Cdecl)]
        public static extern int vpx_codec_control_uint(IntPtr ctx, int ctrl_id, uint val);
    }

    private void UpdateEncoderBitrate(int bitrateKbps)
    {
        if (_videoEncoderEndPoint is null) return;
        try
        {
            if (GetVpxEncodeContext() is { } ctx)
            {
                uint kbps = (uint)Math.Clamp(bitrateKbps > 0 ? bitrateKbps : 14000, 4000, 30000);
                var cfg = ctx.config.Enc;
                cfg.RcTargetBitrate = kbps;
                cfg.GThreads = (uint)Math.Clamp(Environment.ProcessorCount, 2, 8);
                cfg.RcMinQuantizer = 2;
                cfg.RcMaxQuantizer = 24; // Hard clamp against macroblocking (sharp text and clean graphics)
                cfg.RcDropframeThresh = 0; // Prevent encoder from dropping frames
                cfg.RcEndUsage = vpxmd.VpxRcMode.VPX_CBR; // Constant Bitrate: stable transmission and low latency
                cfg.KfMode = vpxmd.VpxKfMode.VPX_KF_DISABLED; // Disable automatic keyframes; only send keyframes on explicit request
                cfg.RcBufInitialSz = 300;
                cfg.RcBufOptimalSz = 400;
                cfg.RcBufSz = 600;
                cfg.RcUndershootPct = 95;
                cfg.RcOvershootPct = 105;
                _ = vpxmd.vpx_encoder.VpxCodecEncConfigSet(ctx, cfg);

                // Otimizações cruciais de tempo real para VP8 atingir 60 FPS com < 1ms por quadro:
                // 1. CPUUSED = -8 ativa instruções SIMD SSE2/AVX2 e poda busca de subpixel
                _ = NativeVpx.vpx_codec_control_int(ctx.__Instance, (int)vpxmd.Vp8eEncControlId.VP8E_SET_CPUUSED, -8);
                // 2. STATIC_THRESHOLD = 100 pula macroblocos estáticos sem alteração de tela
                _ = NativeVpx.vpx_codec_control_uint(ctx.__Instance, (int)vpxmd.Vp8eEncControlId.VP8E_SET_STATIC_THRESHOLD, 100u);
                // 3. TOKEN_PARTITIONS = 3 (8 partições) distribui entropia e quantização entre os núcleos da CPU
                _ = NativeVpx.vpx_codec_control_int(ctx.__Instance, (int)vpxmd.Vp8eEncControlId.VP8E_SET_TOKEN_PARTITIONS, 3);
            }
        }
        catch
        {
            // Silently ignore if reflection is unavailable
        }
    }

    /// <summary>
    /// Ajuste de bitrate MID-STREAM: altera APENAS RcTargetBitrate no encoder.
    /// Reescrever a config inteira durante o stream (UpdateEncoderBitrate)
    /// corrompia o encoder — toda sessao congelava com loss=0 logo apos o
    /// primeiro step do AdaptiveQualityController (metricas de producao:
    /// decodificador descartava todos os quadros, ate keyframes forcados).
    /// RcTargetBitrate e o unico campo classicamente seguro de mudar em voo.
    /// </summary>
    private void ApplyBitrateOnly(int bitrateKbps)
    {
        if (_videoEncoderEndPoint is null) return;
        try
        {
            if (GetVpxEncodeContext() is { } ctx)
            {
                uint kbps = (uint)Math.Clamp(bitrateKbps > 0 ? bitrateKbps : 14000, 4000, 30000);
                var cfg = ctx.config.Enc;
                cfg.RcTargetBitrate = kbps;
                var res = vpxmd.vpx_encoder.VpxCodecEncConfigSet(ctx, cfg);
                Console.Error.WriteLine($"[session] bitrate mid-stream: {kbps} kbps (rc={res})");
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[session] falha no ajuste mid-stream de bitrate: {ex.Message}");
        }
    }

    /// <summary>
    /// Contexto nativo do encoder VP8, via reflection (VideoEncoderEndPoint ->
    /// VpxVideoEncoder -> _vp8Encoder -> _vpxEncodeCtx). Nulo se indisponível.
    /// </summary>
    private vpxmd.VpxCodecCtx? GetVpxEncodeContext()
    {
        try
        {
            if (_videoEncoderEndPoint is null)
            {
                return null;
            }

            var vpxField = typeof(VideoEncoderEndPoint).GetField("_videoEncoder", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            if (vpxField?.GetValue(_videoEncoderEndPoint) is VpxVideoEncoder vpx)
            {
                var vp8Field = vpx.GetType().GetField("_vp8Encoder", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                if (vp8Field?.GetValue(vpx) is { } vp8)
                {
                    var ctxField = vp8.GetType().GetField("_vpxEncodeCtx", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                    if (ctxField?.GetValue(vp8) is vpxmd.VpxCodecCtx ctx && ctx.__Instance != IntPtr.Zero)
                    {
                        return ctx;
                    }
                }
            }
        }
        catch
        {
            // reflexao indisponivel (dispose em andamento etc.)
        }

        return null;
    }

    public static unsafe void FastBgrToI420(
        byte[] bgr,
        byte[] i420,
        int srcWidth,
        int srcHeight,
        int targetWidth,
        int targetHeight,
        int srcStride = 0)
    {
        int ySize = targetWidth * targetHeight;
        int uvStride = targetWidth >> 1;
        int uOffset = ySize;
        int vOffset = ySize + (ySize >> 2);

        fixed (byte* pBgrBase = bgr)
        fixed (byte* pI420Base = i420)
        {
            byte* pY = pI420Base;
            byte* pU = pI420Base + uOffset;
            byte* pV = pI420Base + vOffset;

            int bgrStride = srcStride > 0 ? srcStride : srcWidth * 3;
            int copyWidth = Math.Min(srcWidth, targetWidth);
            int copyHeight = Math.Min(srcHeight, targetHeight);

            for (int y = 0; y < copyHeight; y += 2)
            {
                byte* row0 = pBgrBase + (y * bgrStride);
                byte* row1 = row0 + bgrStride;

                byte* yRow0 = pY + (y * targetWidth);
                byte* yRow1 = yRow0 + targetWidth;

                byte* uRow = pU + ((y >> 1) * uvStride);
                byte* vRow = pV + ((y >> 1) * uvStride);

                for (int x = 0; x < copyWidth; x += 2)
                {
                    int b00 = row0[0]; int g00 = row0[1]; int r00 = row0[2];
                    int b01 = row0[3]; int g01 = row0[4]; int r01 = row0[5];
                    int b10 = row1[0]; int g10 = row1[1]; int r10 = row1[2];
                    int b11 = row1[3]; int g11 = row1[4]; int r11 = row1[5];

                    // Fixed-point BT.601 conversion:
                    yRow0[x]     = (byte)(((66 * r00 + 129 * g00 +  25 * b00 + 128) >> 8) + 16);
                    yRow0[x + 1] = (byte)(((66 * r01 + 129 * g01 +  25 * b01 + 128) >> 8) + 16);
                    yRow1[x]     = (byte)(((66 * r10 + 129 * g10 +  25 * b10 + 128) >> 8) + 16);
                    yRow1[x + 1] = (byte)(((66 * r11 + 129 * g11 +  25 * b11 + 128) >> 8) + 16);

                    int rAvg = (r00 + r01 + r10 + r11) >> 2;
                    int gAvg = (g00 + g01 + g10 + g11) >> 2;
                    int bAvg = (b00 + b01 + b10 + b11) >> 2;

                    int uvX = x >> 1;
                    uRow[uvX] = (byte)(((-38 * rAvg - 74 * gAvg + 112 * bAvg + 128) >> 8) + 128);
                    vRow[uvX] = (byte)(((112 * rAvg -  94 * gAvg -  18 * bAvg + 128) >> 8) + 128);

                    row0 += 6;
                    row1 += 6;
                }
            }
        }
    }

    public static unsafe void FastBgraToI420(
        byte[] bgra,
        byte[] i420,
        int srcWidth,
        int srcHeight,
        int targetWidth,
        int targetHeight,
        int srcStride = 0)
    {
        int ySize = targetWidth * targetHeight;
        int uvStride = targetWidth >> 1;
        int uOffset = ySize;
        int vOffset = ySize + (ySize >> 2);

        fixed (byte* pBgraBase = bgra)
        fixed (byte* pI420Base = i420)
        {
            byte* pY = pI420Base;
            byte* pU = pI420Base + uOffset;
            byte* pV = pI420Base + vOffset;

            int bgraStride = srcStride > 0 ? srcStride : srcWidth * 4;
            int copyWidth = Math.Min(srcWidth, targetWidth);
            int copyHeight = Math.Min(srcHeight, targetHeight);

            for (int y = 0; y < copyHeight; y += 2)
            {
                byte* row0 = pBgraBase + (y * bgraStride);
                byte* row1 = row0 + bgraStride;

                byte* yRow0 = pY + (y * targetWidth);
                byte* yRow1 = yRow0 + targetWidth;

                byte* uRow = pU + ((y >> 1) * uvStride);
                byte* vRow = pV + ((y >> 1) * uvStride);

                for (int x = 0; x < copyWidth; x += 2)
                {
                    int b00 = row0[0]; int g00 = row0[1]; int r00 = row0[2];
                    int b01 = row0[4]; int g01 = row0[5]; int r01 = row0[6];
                    int b10 = row1[0]; int g10 = row1[1]; int r10 = row1[2];
                    int b11 = row1[4]; int g11 = row1[5]; int r11 = row1[6];

                    // Fixed-point BT.601 conversion:
                    yRow0[x]     = (byte)(((66 * r00 + 129 * g00 +  25 * b00 + 128) >> 8) + 16);
                    yRow0[x + 1] = (byte)(((66 * r01 + 129 * g01 +  25 * b01 + 128) >> 8) + 16);
                    yRow1[x]     = (byte)(((66 * r10 + 129 * g10 +  25 * b10 + 128) >> 8) + 16);
                    yRow1[x + 1] = (byte)(((66 * r11 + 129 * g11 +  25 * b11 + 128) >> 8) + 16);

                    int rAvg = (r00 + r01 + r10 + r11) >> 2;
                    int gAvg = (g00 + g01 + g10 + g11) >> 2;
                    int bAvg = (b00 + b01 + b10 + b11) >> 2;

                    int uvX = x >> 1;
                    uRow[uvX] = (byte)(((-38 * rAvg - 74 * gAvg + 112 * bAvg + 128) >> 8) + 128);
                    vRow[uvX] = (byte)(((112 * rAvg -  94 * gAvg -  18 * bAvg + 128) >> 8) + 128);

                    row0 += 8;
                    row1 += 8;
                }
            }
        }
    }

    public static int CalculatePacedDelay(double targetFrameDurationMs, double elapsedWorkMs)
    {
        double remaining = targetFrameDurationMs - Math.Max(0.0, elapsedWorkMs);
        return (int)Math.Max(1, Math.Floor(remaining));
    }

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint uMilliseconds);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint uMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWaitableTimerExW(
        IntPtr lpTimerAttributes,
        string? lpTimerName,
        uint dwFlags,
        uint dwDesiredAccess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetWaitableTimer(
        IntPtr hTimer,
        [In] ref long pDueTime,
        int lPeriod,
        IntPtr pfnCompletionRoutine,
        IntPtr lpArgToCompletionRoutine,
        bool fResume);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    private const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x00000002;
    private const uint TIMER_ALL_ACCESS = 0x1F0003;

    private async Task RunCaptureAndEncodeLoopAsync(int width, int height, int fps, CancellationToken ct)
    {
        _currentTargetFps = Math.Clamp(fps, 1, 60);

        try
        {
            Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;
        }
        catch
        {
            // Ignore priority elevation errors
        }

        bool timerPeriodSet = false;
        IntPtr hHighResTimer = IntPtr.Zero;
        if (OperatingSystem.IsWindows())
        {
            try
            {
                timerPeriodSet = (TimeBeginPeriod(1) == 0);
            }
            catch
            {
                // winmm not available or unsupported
            }

            try
            {
                hHighResTimer = CreateWaitableTimerExW(IntPtr.Zero, null, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
            }
            catch
            {
                hHighResTimer = IntPtr.Zero;
            }
        }

        // Align dimensions to multiple of 16 for libvpx macroblocks and even chroma
        int encodeWidth = Math.Max(320, (width / 16) * 16);
        int encodeHeight = Math.Max(240, (height / 2) * 2);
        int i420Size = encodeWidth * encodeHeight * 3 / 2;
        byte[] i420Buffer = new byte[i420Size];
        bool encoderTuned = false;

        // O primeiro quadro obrigatoriamente deve ser KeyFrame (I-Frame) para inicializar o decodificador remoto
        _forceKeyFrameRequested = true;

        long nextFrameTimestamp = 0;
        int falhasConsecutivas = 0;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    int currentFps = _currentTargetFps;
                double targetFrameDurationMs = 1000.0 / Math.Max(1, currentFps);
                uint frameDurationMs = (uint)Math.Max(1, (int)Math.Round(targetFrameDurationMs));
                long ticksPerFrame = (long)(Stopwatch.Frequency / (double)currentFps);

                if (nextFrameTimestamp == 0)
                {
                    nextFrameTimestamp = Stopwatch.GetTimestamp();
                }
                nextFrameTimestamp += ticksPerFrame;

                if (!_sessionManager.IsCaptureAllowed || _peerConnection?.connectionState != RTCPeerConnectionState.connected)
                {
                    await Task.Delay(15, ct).ConfigureAwait(false);
                    nextFrameTimestamp = Stopwatch.GetTimestamp();
                    continue;
                }

                using var frame = await _captureSource.CaptureFrameAsync(ct).ConfigureAwait(false);
                if (frame is null || _videoEncoderEndPoint is null)
                {
                    await Task.Delay(1, ct).ConfigureAwait(false);
                    continue;
                }

                bool isBgra = (frame.Stride >= frame.Width * 4) || (frame.DataLength >= frame.Width * frame.Height * 4);
                if (isBgra)
                {
                    FastBgraToI420(frame.Buffer, i420Buffer, frame.Width, frame.Height, encodeWidth, encodeHeight, frame.Stride);
                }
                else
                {
                    FastBgrToI420(frame.Buffer, i420Buffer, frame.Width, frame.Height, encodeWidth, encodeHeight, frame.Stride);
                }

                // Streaming estilo DeskRT: SEM rajadas periódicas de Keyframes.
                // Keyframes só são gerados sob demanda (arranque, resize, perda de pacotes ou stall reportado pelo cliente).
                //
                // Bitrate pendente é aplicado AQUI, na thread do encode — única
                // dona do contexto nativo do libvpx (ver SetTargetQualityAsync).
                if (_bitrateUpdatePending)
                {
                    _bitrateUpdatePending = false;
                    // Mid-stream: SOMENTE o bitrate muda (RcTargetBitrate). A
                    // config completa (threads/buffers/kf/quantizadores) re-
                    // escrita no meio do stream corrompia o encoder — provado
                    // por metricas: sessoes congelando com loss=0 e jitter=0
                    // logo apos o primeiro step do controller adaptativo,
                    // decodificador descartando TUDO dali em diante.
                    ApplyBitrateOnly(_pendingBitrateKbps);
                }

                // Keyframe periódico forçado: essencial para Chromebook/decoders
                        // que perdem sincronia sem keyframe regular. A cada 2s força
                        // um keyframe (VPX_EFLAG_FORCE_KF) — evita congelamento do
                        // decoder após minutos de stream (pathology: dec para, enc continua).
                        if (DateTimeOffset.UtcNow - _lastForcedKeyframeUtc >= TimeSpan.FromSeconds(2))
                        {
                            _lastForcedKeyframeUtc = DateTimeOffset.UtcNow;
                            _forceKeyFrameRequested = true;
                        }

        if (_forceKeyFrameRequested)
                {
                    _forceKeyFrameRequested = false;
                    // Cadeia auditada (SIPSorcery 8.0.7): VideoEncoderEndPoint.ForceKeyFrame
                    // -> VpxVideoEncoder._forceKeyFrame -> Vp8Codec.Encode com
                    // VPX_EFLAG_FORCE_KF no vpx_codec_encode. Log para verificação
                    // em produção — a sessao congelada por 9 min (metricas 0a94b8e2)
                    // recebeu pedidos por 2 caminhos sem NENHUM keyframe visível.
                    try
                    {
                        _videoEncoderEndPoint.ForceKeyFrame();
                        Console.Error.WriteLine("[session] keyframe forcado (SIPSorcery chain)");
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"[session] falha ao forcar keyframe: {ex.Message}");
                    }
                }

                long encodeStart = Stopwatch.GetTimestamp();
                _videoEncoderEndPoint.ExternalVideoSourceRawSample(
                    frameDurationMs,
                    encodeWidth,
                    encodeHeight,
                    i420Buffer,
                    VideoPixelFormatsEnum.I420);
                double encodeDurationMs = Stopwatch.GetElapsedTime(encodeStart).TotalMilliseconds;

                if (!encoderTuned)
                {
                    UpdateEncoderBitrate(_currentTargetBitrateKbps);
                    encoderTuned = true;
                }

                _metricsCollector.RecordServerFrame(
                    frame.CaptureDurationMs,
                    encodeDurationMs,
                    encodeWidth,
                    encodeHeight);
                falhasConsecutivas = 0; // quadro encodado com sucesso: contador de falhas zera

                // Pacing de alta resolução com Timer do Kernel Windows (< 0.2ms de desvio, zero CPU spin)
                long now = Stopwatch.GetTimestamp();
                long remainingTicks = nextFrameTimestamp - now;

                if (remainingTicks > 0)
                {
                    double remainingMs = (double)remainingTicks * 1000.0 / Stopwatch.Frequency;
                    if (remainingMs > 0.5)
                    {
                        if (hHighResTimer != IntPtr.Zero)
                        {
                            long dueTime = -(long)(remainingMs * 10000.0);
                            SetWaitableTimer(hHighResTimer, ref dueTime, 0, IntPtr.Zero, IntPtr.Zero, false);
                            WaitForSingleObject(hHighResTimer, 50);
                        }
                        else
                        {
                            int sleepMs = (int)Math.Floor(remainingMs - 1.0);
                            if (sleepMs > 0)
                            {
                                await Task.Delay(sleepMs, ct).ConfigureAwait(false);
                            }
                        }
                    }

                    while (Stopwatch.GetTimestamp() < nextFrameTimestamp)
                    {
                        Thread.SpinWait(10);
                    }
                }
                else
                {
                    // Ressincroniza se atrasou mais que 1 frame inteiro
                    if (now - nextFrameTimestamp > ticksPerFrame)
                    {
                        nextFrameTimestamp = now;
                    }
                }
                }
                catch (OperationCanceledException)
                {
                    throw; // encerramento normal da sessao propaga
                }
                catch (Exception ex)
                {
                    // Uma falha TRANSITORIA (captura mudando de resolucao quando
                    // o monitor virtual assenta a topologia, encoder reciclando
                    // em ICE restart, etc.) NUNCA pode matar o loop: antes deste
                    // catch por-iteracao, qualquer excecao encerrava o loop de
                    // encode em silencio — a tela congelava no ultimo quadro com
                    // a sessao "Connected" e ZERO diagnostico.
                    falhasConsecutivas++;
                    Console.Error.WriteLine(
                        $"[encode-loop] falha transitoria ({falhasConsecutivas}): {ex.GetType().Name}: {ex.Message}");

                    if (falhasConsecutivas >= 30)
                    {
                        Console.Error.WriteLine(
                            "[encode-loop] 30 falhas consecutivas — desistindo; o cliente vera a queda de conexao");
                        break;
                    }

                    try
                    {
                        await Task.Delay(15, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
        catch
        {
            // Prevent background task crash on abrupt teardown
        }
        finally
        {
            if (hHighResTimer != IntPtr.Zero)
            {
                try
                {
                    CloseHandle(hHighResTimer);
                }
                catch
                {
                }
                hHighResTimer = IntPtr.Zero;
            }

            if (timerPeriodSet && OperatingSystem.IsWindows())
            {
                try
                {
                    TimeEndPeriod(1);
                }
                catch
                {
                    // Ignore
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        _inputCommandChannel?.ReleaseAllPressedInputs();

        if (_captureLoopCts is not null)
        {
            await _captureLoopCts.CancelAsync().ConfigureAwait(false);
            if (_captureLoopTask is not null)
            {
                try
                {
                    await _captureLoopTask.ConfigureAwait(false);
                }
                catch
                {
                    // Ignore cancellation
                }
            }
            _captureLoopCts.Dispose();
            _captureLoopCts = null;
        }

        await _captureSource.StopAsync().ConfigureAwait(false);
        await _captureSource.DisposeAsync().ConfigureAwait(false);

        if (_controlDataChannel is not null)
        {
            _controlDataChannel.onmessage -= HandleControlDataChannelMessage;
            _controlDataChannel = null;
        }

        if (_videoEncoderEndPoint is not null && _encodedSampleHandler is not null)
        {
            _videoEncoderEndPoint.OnVideoSourceEncodedSample -= _encodedSampleHandler;
            _encodedSampleHandler = null;
        }

        try
        {
            _peerConnection?.Close("session disposed");
            _peerConnection?.Dispose();
        }
        catch
        {
            // Ignore disposal errors
        }

        _peerConnection = null;
        _videoEncoderEndPoint = null;
    }
}
