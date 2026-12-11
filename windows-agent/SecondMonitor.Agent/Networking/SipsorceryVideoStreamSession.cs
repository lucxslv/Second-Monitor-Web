using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using SecondMonitor.Agent.Capture;
using SecondMonitor.Agent.Input;
using SecondMonitor.Agent.Session;
using SecondMonitor.Agent.Streaming;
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
    private EncodedSampleDelegate? _encodedSampleHandler;
    private RtpIceChannel? _rtpChannel;
    private readonly Vp8EncoderTuner _encoderTuner = new();

    // O Chrome repete o PLI a cada ~200 ms enquanto espera; sem limite cada
    // repeticao viraria outro keyframe de 60-90 KB em sequencia.
    private const double MinKeyFrameIntervalMs = 250;
    private const double PeriodicKeyFrameIntervalMs = 2000;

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

        var videoTrack = new MediaStreamTrack(
            _videoEncoderEndPoint.GetVideoSourceFormats(),
            MediaStreamStatusEnum.SendOnly);
        _peerConnection.addTrack(videoTrack);

        // Sem isto os PLIs do Chrome nunca chegam ao encoder (ver HandleRawTransportPacket).
        _rtpChannel = _peerConnection.GetRtpChannel();
        if (_rtpChannel is not null)
        {
            _rtpChannel.OnRTPDataReceived += HandleRawTransportPacket;
        }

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

        await _captureSource.StartAsync(displayIndex, width, height, ct).ConfigureAwait(false);

        var offer = _peerConnection.createOffer(null);
        await _peerConnection.setLocalDescription(offer).ConfigureAwait(false);

        _captureLoopCts = new CancellationTokenSource();
        // Thread dedicada: com Task.Run o loop saltava para threads comuns do pool
        // no primeiro Task.Delay (ainda antes da conexao) e a prioridade elevada
        // ficava numa thread que nem rodava mais o encode.
        var loopCt = _captureLoopCts.Token;
        _captureLoopTask = Task.Factory.StartNew(
            () => RunCaptureAndEncodeLoop(width, height, fps, loopCt),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        return offer.sdp;
    }

    /// <summary>
    /// Pedidos de keyframe (PLI/FIR) do navegador, lidos direto do pacote RTCP.
    ///
    /// Causa raiz da tela congelada "para sempre": o caminho antigo
    /// (RTCPeerConnection.OnReceiveReport) NUNCA entregava um PLI, por dois
    /// defeitos do SIPSorcery 8.0.23 que se somam:
    ///  1. Nosso video e sendonly, entao o Chrome manda os RTCP com SSRC 1, que
    ///     nao pertence a nenhum track; o RTPSession casa o pacote composto so pelo
    ///     SSRC do RR e, sem casamento, descarta tudo em silencio.
    ///  2. Mesmo casando, RTCPCompoundPacket guarda UM unico campo Feedback; o
    ///     Chrome poe o REMB (PSFB/AFB) depois do PLI no mesmo pacote e o REMB
    ///     sobrescreve o PLI.
    /// Resultado: qualquer quadro perdido/descartado deixava o decoder do Chrome
    /// pedindo keyframe ~5x/s (pliCount subindo) sem o agente jamais saber —
    /// pacotes chegando, zero perda, nada decodificado (metricas de producao).
    ///
    /// Este handler fica inscrito no MESMO evento do canal que o RTCPeerConnection
    /// usa, depois dele; o SIPSorcery descriptografa o SRTCP no proprio buffer
    /// (validado: RR + REMB legiveis aqui), entao basta percorrer os subpacotes.
    /// Se um dia o buffer chegar cifrado, o primeiro subpacote (RR, cabecalho em
    /// claro pela RFC 3711) ainda passa e o resto simplesmente nao casa — o
    /// detector de decoder travado do cliente continua como rede de seguranca.
    /// </summary>
    private void HandleRawTransportPacket(int localPort, IPEndPoint remoteEndPoint, byte[] buffer)
    {
        if (buffer is not null && ContainsKeyFrameRequest(buffer))
        {
            RequestKeyFrame();
        }
    }

    /// <summary>
    /// True se o pacote RTCP (composto) contem PLI (PSFB FMT 1) ou FIR (PSFB FMT 4).
    /// Para no primeiro cabecalho invalido — o trailer SRTCP (indice + tag de
    /// autenticacao) que segue o ultimo subpacote nao e confundido com RTCP.
    /// </summary>
    public static bool ContainsKeyFrameRequest(ReadOnlySpan<byte> packet)
    {
        const byte PayloadSpecificFeedback = 206;
        const int FmtPli = 1;
        const int FmtFir = 4;

        int offset = 0;
        while (offset + 4 <= packet.Length)
        {
            byte first = packet[offset];
            byte packetType = packet[offset + 1];

            // Versao 2 e PT na faixa RTCP (RFC 5761 §4); RTP, STUN e DTLS que
            // dividem o socket (BUNDLE + rtcp-mux) param aqui no primeiro byte.
            if ((first >> 6) != 2 || packetType < 192 || packetType > 223)
            {
                break;
            }

            int length = (BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(offset + 2, 2)) + 1) * 4;
            if (offset + length > packet.Length)
            {
                break;
            }

            int fmt = first & 0x1F;
            if (packetType == PayloadSpecificFeedback && (fmt == FmtPli || fmt == FmtFir))
            {
                return true;
            }

            offset += length;
        }

        return false;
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

    /// <summary>
    /// Repete a última coluna útil (<paramref name="contentWidth"/>) até a
    /// largura codificada em Y, U e V.
    /// </summary>
    public static void PadRightEdge(byte[] i420, int contentWidth, int targetWidth, int targetHeight)
    {
        if (contentWidth <= 0 || contentWidth >= targetWidth)
        {
            return;
        }

        int ySize = targetWidth * targetHeight;
        for (int y = 0; y < targetHeight; y++)
        {
            int row = y * targetWidth;
            i420.AsSpan(row + contentWidth, targetWidth - contentWidth).Fill(i420[row + contentWidth - 1]);
        }

        int uvWidth = targetWidth >> 1;
        int uvContent = contentWidth >> 1;
        int uvHeight = targetHeight >> 1;
        int uOffset = ySize;
        int vOffset = ySize + (ySize >> 2);
        for (int y = 0; y < uvHeight; y++)
        {
            int uRow = uOffset + y * uvWidth;
            int vRow = vOffset + y * uvWidth;
            i420.AsSpan(uRow + uvContent, uvWidth - uvContent).Fill(i420[uRow + uvContent - 1]);
            i420.AsSpan(vRow + uvContent, uvWidth - uvContent).Fill(i420[vRow + uvContent - 1]);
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

    /// <summary>
    /// Espera sincrona que acorda no cancelamento: mantem o loop na sua thread
    /// dedicada (um await de Task.Delay o levaria para o pool).
    /// </summary>
    private static void SleepOrThrowIfCancelled(int milliseconds, CancellationToken ct)
    {
        ct.WaitHandle.WaitOne(milliseconds);
        ct.ThrowIfCancellationRequested();
    }

    private void RunCaptureAndEncodeLoop(int width, int height, int fps, CancellationToken ct)
    {
        _currentTargetFps = Math.Clamp(fps, 1, 60);

        try
        {
            Thread.CurrentThread.Name ??= "SecondMonitor capture+encode";
            // Highest dentro do processo (que roda em AboveNormal, ver Program):
            // o jogo no mesmo PC nao pode roubar o tempo de captura e encode.
            Thread.CurrentThread.Priority = ThreadPriority.Highest;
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

        // Largura codificada multipla de 16 (decodificadores de hardware dos
        // Chromebooks congelavam com 1366); a sobra e preenchida por
        // PadRightEdge e escondida pelo cliente. Ver VideoFrameGeometry.
        int encodeWidth = VideoFrameGeometry.AlignEncodeWidth(width);
        int encodeHeight = VideoFrameGeometry.AlignEncodeHeight(height);
        int i420Size = encodeWidth * encodeHeight * 3 / 2;
        byte[] i420Buffer = new byte[i420Size];

        // O primeiro quadro obrigatoriamente deve ser KeyFrame (I-Frame) para inicializar o decodificador remoto
        _forceKeyFrameRequested = true;

        long nextFrameTimestamp = 0;
        long lastForcedKeyFrameTimestamp = 0;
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
                    SleepOrThrowIfCancelled(15, ct);
                    nextFrameTimestamp = Stopwatch.GetTimestamp();
                    continue;
                }

                var pendingFrame = _captureSource.CaptureFrameAsync(ct);
                using var frame = pendingFrame.IsCompleted
                    ? pendingFrame.Result
                    : pendingFrame.AsTask().GetAwaiter().GetResult();
                if (frame is null || _videoEncoderEndPoint is null)
                {
                    SleepOrThrowIfCancelled(1, ct);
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

                // Sobra à direita (1366 de tela em 1376 codificados): repete a
                // última coluna. Fica fora da tela do cliente; sem isto o croma
                // zerado (verde) vazava na borda pelo filtro do VP8.
                PadRightEdge(i420Buffer, Math.Min(frame.Width, encodeWidth) & ~1, encodeWidth, encodeHeight);

                // Keyframes: sob demanda (arranque, PLI/FIR do Chrome, stall reportado
                // pelo cliente) e um periodico de seguranca a cada 2 s, com tamanho
                // limitado pelo Vp8EncoderTuner para nao virar rajada na rede.
                //
                // Bitrate pendente é aplicado AQUI, na thread do encode — única
                // dona do contexto nativo do libvpx (ver SetTargetQualityAsync).
                if (_bitrateUpdatePending)
                {
                    _bitrateUpdatePending = false;
                    _encoderTuner.ApplyBitrate(_videoEncoderEndPoint, _pendingBitrateKbps);
                }

                // Keyframe periodico de seguranca: decoders do Chromebook perdiam
                // a sincronia depois de minutos sem keyframe e nao pediam outro
                // (decoder para, encoder continua). Conta a partir do ULTIMO
                // keyframe forcado, de qualquer causa: um PLI recente adia este.
                bool periodicKeyFrame = false;
                if (!_forceKeyFrameRequested &&
                    Stopwatch.GetElapsedTime(lastForcedKeyFrameTimestamp).TotalMilliseconds >= PeriodicKeyFrameIntervalMs)
                {
                    _forceKeyFrameRequested = true;
                    periodicKeyFrame = true;
                }

                // Pedido dentro da janela minima fica pendente (nao e perdido): sai
                // no primeiro quadro apos a janela, coalescendo a rajada de PLIs.
                if (_forceKeyFrameRequested &&
                    Stopwatch.GetElapsedTime(lastForcedKeyFrameTimestamp).TotalMilliseconds >= MinKeyFrameIntervalMs)
                {
                    _forceKeyFrameRequested = false;
                    lastForcedKeyFrameTimestamp = Stopwatch.GetTimestamp();
                    // Cadeia auditada (SIPSorcery 8.0.7): VideoEncoderEndPoint.ForceKeyFrame
                    // -> VpxVideoEncoder._forceKeyFrame -> Vp8Codec.Encode com
                    // VPX_EFLAG_FORCE_KF no vpx_codec_encode. Log para verificação
                    // em produção — a sessao congelada por 9 min (metricas 0a94b8e2)
                    // recebeu pedidos por 2 caminhos sem NENHUM keyframe visível.
                    try
                    {
                        _videoEncoderEndPoint.ForceKeyFrame();
                        if (!periodicKeyFrame)
                        {
                            Console.Error.WriteLine("[session] keyframe forcado (SIPSorcery chain)");
                        }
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

                // O SIPSorcery cria o encoder no primeiro quadro com 1 thread e
                // timebase 1/30: reconfigura aqui, entre quadros, na thread que
                // possui o contexto nativo (so age uma vez por encoder).
                _encoderTuner.EnsureConfigured(
                    _videoEncoderEndPoint, encodeWidth, encodeHeight, currentFps, _currentTargetBitrateKbps);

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
                                SleepOrThrowIfCancelled(sleepMs, ct);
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
                        SleepOrThrowIfCancelled(15, ct);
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

        if (_rtpChannel is not null)
        {
            _rtpChannel.OnRTPDataReceived -= HandleRawTransportPacket;
            _rtpChannel = null;
        }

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
