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

    public event Action<IceCandidateDto>? OnLocalIceCandidate;
    public event Action<string>? OnConnectionStateChanged;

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
        _currentTargetBitrateKbps = fps >= 60 ? 14000 : (width >= 1920 ? 10000 : 7500);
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

        _videoEncoderEndPoint.OnVideoSourceEncodedSample += _peerConnection.SendVideo;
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
        _currentTargetBitrateKbps = Math.Clamp(bitrateKbps, 500, 25000);
        _currentTargetFps = Math.Clamp(fps, 10, 60);
        UpdateEncoderBitrate(_currentTargetBitrateKbps);
        return Task.CompletedTask;
    }

    private void UpdateEncoderBitrate(int bitrateKbps)
    {
        if (_videoEncoderEndPoint is null) return;
        try
        {
            var vpxField = typeof(VideoEncoderEndPoint).GetField("_videoEncoder", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            if (vpxField?.GetValue(_videoEncoderEndPoint) is VpxVideoEncoder vpx)
            {
                uint kbps = (uint)Math.Clamp(bitrateKbps > 0 ? bitrateKbps : 14000, 1000, 30000);
                vpx.TargetKbps = kbps;

                var vp8Field = vpx.GetType().GetField("_vp8Encoder", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                if (vp8Field?.GetValue(vpx) is { } vp8)
                {
                    var ctxField = vp8.GetType().GetField("_vpxEncodeCtx", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                    if (ctxField?.GetValue(vp8) is vpxmd.VpxCodecCtx ctx && ctx.__Instance != IntPtr.Zero)
                    {
                        var cfg = ctx.config.Enc;
                        cfg.RcTargetBitrate = kbps;
                        cfg.GThreads = (uint)Math.Clamp(Environment.ProcessorCount, 2, 8);
                        cfg.RcMinQuantizer = 2;
                        cfg.RcMaxQuantizer = 36;
                        _ = vpxmd.vpx_encoder.VpxCodecEncConfigSet(ctx, cfg);
                    }
                }
            }
        }
        catch
        {
            // Silently ignore if reflection is unavailable
        }
    }

    public static unsafe void FastBgrToI420(
        byte[] bgr,
        byte[] i420,
        int srcWidth,
        int srcHeight,
        int targetWidth,
        int targetHeight)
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

            int bgrStride = srcWidth * 3;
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

    public static int CalculatePacedDelay(double targetFrameDurationMs, double elapsedWorkMs)
    {
        double remaining = targetFrameDurationMs - Math.Max(0.0, elapsedWorkMs);
        return (int)Math.Max(1, Math.Floor(remaining));
    }

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint uMilliseconds);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint uMilliseconds);

    private async Task RunCaptureAndEncodeLoopAsync(int width, int height, int fps, CancellationToken ct)
    {
        _currentTargetFps = Math.Clamp(fps, 1, 60);

        bool timerPeriodSet = false;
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
        }

        // Align dimensions to multiple of 16 for libvpx macroblocks and even chroma
        int encodeWidth = Math.Max(320, (width / 16) * 16);
        int encodeHeight = Math.Max(240, (height / 2) * 2);
        int i420Size = encodeWidth * encodeHeight * 3 / 2;
        byte[] i420Buffer = new byte[i420Size];
        bool encoderTuned = false;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                long loopStartTimestamp = Stopwatch.GetTimestamp();

                int currentFps = _currentTargetFps;
                double targetFrameDurationMs = 1000.0 / Math.Max(1, currentFps);
                uint frameDurationMs = (uint)Math.Max(1, (int)Math.Round(targetFrameDurationMs));

                if (!_sessionManager.IsCaptureAllowed || _peerConnection?.connectionState != RTCPeerConnectionState.connected)
                {
                    await Task.Delay(15, ct).ConfigureAwait(false);
                    continue;
                }

                using var frame = await _captureSource.CaptureFrameAsync(ct).ConfigureAwait(false);
                if (frame is null || _videoEncoderEndPoint is null)
                {
                    double idleElapsed = Stopwatch.GetElapsedTime(loopStartTimestamp).TotalMilliseconds;
                    int idleDelay = CalculatePacedDelay(targetFrameDurationMs, idleElapsed);
                    await Task.Delay(idleDelay, ct).ConfigureAwait(false);
                    continue;
                }

                FastBgrToI420(frame.Buffer, i420Buffer, frame.Width, frame.Height, encodeWidth, encodeHeight);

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

                double totalWorkElapsedMs = Stopwatch.GetElapsedTime(loopStartTimestamp).TotalMilliseconds;
                int delayMs = CalculatePacedDelay(targetFrameDurationMs, totalWorkElapsedMs);
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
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

        if (_videoEncoderEndPoint is not null && _peerConnection is not null)
        {
            _videoEncoderEndPoint.OnVideoSourceEncodedSample -= _peerConnection.SendVideo;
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
