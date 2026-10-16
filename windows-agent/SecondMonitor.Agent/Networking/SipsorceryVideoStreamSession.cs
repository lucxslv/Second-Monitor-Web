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
        return Task.CompletedTask;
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

                long encodeStart = Stopwatch.GetTimestamp();
                _videoEncoderEndPoint.ExternalVideoSourceRawSample(
                    frameDurationMs,
                    frame.Width,
                    frame.Height,
                    frame.Buffer,
                    VideoPixelFormatsEnum.Bgr);
                double encodeDurationMs = Stopwatch.GetElapsedTime(encodeStart).TotalMilliseconds;

                _metricsCollector.RecordServerFrame(
                    frame.CaptureDurationMs,
                    encodeDurationMs,
                    width,
                    height);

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
