using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using SecondMonitor.Agent.Audio;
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
    private RTCDataChannel? _moveDataChannel;
    // Maior seq de comando com posicao ja aplicado (mouse_move ou clique com
    // coordenadas). O cliente numera tudo numa sequencia so.
    private long _lastPositionSeq;
    // Id 1 na oferta; o Chrome responde com o mesmo id (RFC 8285).
    private readonly PlayoutDelayExtension _playoutDelay = new(1);
    private VideoEncoderEndPoint? _videoEncoderEndPoint;
    private CancellationTokenSource? _captureLoopCts;
    private Task? _captureLoopTask;
    private int _disposed;
    private volatile int _currentTargetFps = 30;
    private volatile int _currentTargetBitrateKbps = 3500;
    // Timebase do libvpx (o fps pedido no inicio). Fica fixo na sessao: mudar
    // o timebase exige recriar o encoder (keyframe) e reescrever a config do
    // libvpx no meio do stream ja gerou quadros indecodificaveis (6a1c185).
    // Quando o perfil baixa o fps, o bitrate entregue ao libvpx e compensado
    // (ver EncoderBitrateKbps) — so o RcTargetBitrate muda em voo.
    private volatile int _encoderTimebaseFps = 30;
    private volatile bool _forceKeyFrameRequested;
    private volatile bool _bitrateUpdatePending;
    private volatile int _pendingBitrateKbps;
    private EncodedSampleDelegate? _encodedSampleHandler;
    private RtpIceChannel? _rtpChannel;
    private readonly Vp8EncoderTuner _encoderTuner = new();

    // Som do PC (ver SystemAudioStreamer). Opus estéreo 48 kHz, payload 111
    // (o mesmo número que o Chrome usa para Opus). stereo=1 pede ao navegador
    // que decodifique em estéreo; o cliente também marca isso na resposta.
    private const int OpusPayloadType = 111;
    private const string OpusFormatParameters = "minptime=10;useinbandfec=1;stereo=1;sprop-stereo=1";
    private SystemAudioStreamer? _audioStreamer;
    private volatile bool _audioEnabled = true;
    // Áudio e vídeo saem por threads diferentes e dividem o mesmo transporte
    // (BUNDLE): um envio por vez, para não disputarem o contexto SRTP.
    private readonly object _sendLock = new();

    // Reenvio dos pacotes de video perdidos (NACK). Tudo sob _sendLock.
    private readonly RtpRetransmissionBuffer _retransmissions = new();
    private readonly List<ushort> _nackedSequenceNumbers = new();
    private ProtectRtpPacket? _innerProtectRtp;
    private ProtectRtpPacket? _recordingProtectRtp;
    private long _nackLogTicks;
    private int _nackedCount;
    private int _retransmittedCount;
    // RTT usado ate o cliente mandar a primeira medida.
    private const double DefaultRttMs = 50;
    private const double NackLogIntervalMs = 10000;

    // O Chrome repete o PLI a cada ~200 ms enquanto espera; sem limite cada
    // repeticao viraria outro keyframe de 60-90 KB em sequencia.
    private const double MinKeyFrameIntervalMs = 250;

    // Keyframe de seguranca. Era a cada 2 s desde outubro, quando os PLIs do
    // Chrome nunca chegavam ao encoder (bug do SIPSorcery corrigido em
    // HandleRawTransportPacket): o periodico era o unico jeito de o decoder se
    // recuperar. Com o PLI funcionando ele so precisa cobrir um decoder que
    // perca a sincronia em silencio. A cada 2 s ele custava uma rajada de
    // 60-90 KB (o quadro chegava atrasado no Wi-Fi: um tranco a cada 2 s) e um
    // "pulso" de nitidez na imagem parada.
    private const double PeriodicKeyFrameIntervalMs = 10000;

    // Ritmo guiado por mudanca (ver RunCaptureAndEncodeLoop).
    // Tela sem mudar por QuietFrames quadros: o quadro anterior e recodificado
    // no ritmo cheio ate SettleMs depois da ultima mudanca — o VP8 refina a
    // imagem parada quadro a quadro (o texto fica nitido). Esperar o sossego
    // evita repetir quadro no meio de um video ou jogo abaixo do fps pedido.
    private const int QuietFrames = 3;
    private const int SettleMs = 400;
    // Tela parada: um quadro a cada 100 ms mantem o decoder e o vigia do
    // cliente (pede keyframe/recarrega quando o video para) alimentados.
    private const int KeepAliveMs = 100;
    // Folga para pegar um quadro do DWM que chega um pouco antes da hora.
    private const double PacingSlackMs = 1.5;
    // Teto de fps: uma ficha por intervalo, acumulando no maximo 1,5.
    private const double MaxFrameTokens = 1.5;
    // A espera por mudanca volta a cada 25 ms para atender keyframe pedido.
    private const int MaxWaitSliceMs = 25;

    // Timestamp RTP do quadro = instante em que a imagem foi obtida. O
    // SIPSorcery soma uma duracao fixa a cada quadro (90000/fps); com isso
    // qualquer atraso do loop (encode lento, quadro repetido, tela parada)
    // virava "jitter" falso no Chrome, que aumentava o buffer de reproducao.
    // O setter e interno no SIPSorcery 8.0.23: delegate por reflection, criado
    // uma vez. Sem ele o loop volta ao ritmo fixo (sem pular quadros).
    private static readonly Action<MediaStreamTrack, uint>? RtpTimestampSetter = CreateRtpTimestampSetter();
    private long _encodingFrameTicks;
    private long _rtpStartTicks;
    private uint _rtpBaseTimestamp;
    private uint _lastRtpTimestamp;
    private bool _rtpClockStarted;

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
        _encoderTimebaseFps = _currentTargetFps;
        // Valor provisorio: o SignalingWebSocketHandler aplica o perfil inicial
        // (SetTargetQualityAsync) logo depois, antes do primeiro quadro.
        int baseBitrate = (width >= 1920) ? 9000 : (width >= 1600 ? 7500 : 6000);
        _currentTargetBitrateKbps = fps >= 60 ? (int)(baseBitrate * 1.25) : baseBitrate;

        var videoTrack = new MediaStreamTrack(
            _videoEncoderEndPoint.GetVideoSourceFormats(),
            MediaStreamStatusEnum.SendOnly);
        // playout-delay vai na oferta (a=extmap) e em todo pacote de video: e
        // o que tira o jitter buffer do Chrome do caminho (ver PlayoutDelayExtension).
        videoTrack.HeaderExtensions[_playoutDelay.Id] = _playoutDelay;
        _peerConnection.addTrack(videoTrack);

        var audioTrack = new MediaStreamTrack(
            new AudioFormat(AudioCodecsEnum.OPUS, OpusPayloadType, OpusPacketizer.SampleRate, OpusPacketizer.Channels, OpusFormatParameters),
            MediaStreamStatusEnum.SendOnly);
        _peerConnection.addTrack(audioTrack);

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

        // Movimento absoluto do mouse num canal proprio, confiavel mas SEM
        // ordem. No canal ordenado um pacote perdido segurava todos os
        // seguintes ate a retransmissao (e cliques/teclas esperavam atras do
        // movimento). Aqui o movimento seguinte passa direto; o atrasado que
        // chega depois e descartado pelo seq (ver IsStaleMove).
        _moveDataChannel = await _peerConnection.createDataChannel(
            "input-move",
            new RTCDataChannelInit { ordered = false }).ConfigureAwait(false);

        if (_moveDataChannel is not null)
        {
            _moveDataChannel.onmessage += HandleControlDataChannelMessage;
        }

        _encodedSampleHandler = (durationRtp, sample) =>
        {
            var pc = _peerConnection;
            if (pc is null || pc.connectionState != RTCPeerConnectionState.connected)
            {
                return;
            }

            // Roda dentro do ExternalVideoSourceRawSample, na thread do encode.
            var track = pc.VideoStream?.LocalTrack;
            lock (_sendLock)
            {
                RecordSentVideoPackets(pc.VideoStream);
                if (RtpTimestampSetter is not null && track is not null)
                {
                    RtpTimestampSetter(track, NextRtpTimestamp(track, _encodingFrameTicks));
                    pc.SendVideo(0, sample);
                }
                else
                {
                    int fps = Math.Clamp(_currentTargetFps, 10, 60);
                    pc.SendVideo((uint)(90000 / fps), sample);
                }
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

        // Captura direto no tamanho codificado, com a tela inteira dentro dele
        // (ver VideoFrameGeometry).
        await _captureSource.StartAsync(
            displayIndex,
            VideoFrameGeometry.AlignEncodeWidth(width),
            VideoFrameGeometry.AlignEncodeHeight(height),
            ct).ConfigureAwait(false);

        var offer = _peerConnection.createOffer(null);
        await _peerConnection.setLocalDescription(offer).ConfigureAwait(false);

        StartAudio();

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

        return VideoFeedbackSdp.AddNack(offer.sdp);
    }

    /// <summary>
    /// Pedidos de keyframe (PLI/FIR) e de reenvio (NACK) do navegador, lidos
    /// direto do pacote RTCP.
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
        if (buffer is null)
        {
            return;
        }

        if (ContainsKeyFrameRequest(buffer))
        {
            RequestKeyFrame();
        }

        try
        {
            RetransmitLostPackets(buffer);
        }
        catch (Exception ex)
        {
            // Thread de recepcao do socket: uma falha aqui nao pode derruba-la.
            Console.Error.WriteLine($"[session] falha ao reenviar pacotes: {ex.Message}");
        }
    }

    /// <inheritdoc cref="RtcpFeedback.ContainsKeyFrameRequest"/>
    public static bool ContainsKeyFrameRequest(ReadOnlySpan<byte> packet) =>
        RtcpFeedback.ContainsKeyFrameRequest(packet);

    /// <summary>
    /// Passa a copiar para o historico cada pacote de video que o SIPSorcery
    /// cifra. O contexto SRTP so existe depois do handshake DTLS, por isso a
    /// troca acontece no envio (chamado sob _sendLock).
    /// </summary>
    private void RecordSentVideoPackets(VideoStream? stream)
    {
        var context = stream?.GetSecurityContext();
        if (stream is null || context is null || context.ProtectRtpPacket == _recordingProtectRtp)
        {
            return;
        }

        _innerProtectRtp = context.ProtectRtpPacket;
        _recordingProtectRtp ??= ProtectAndRecord;
        stream.SetSecurityContext(
            _recordingProtectRtp,
            context.UnprotectRtpPacket,
            context.ProtectRtcpPacket,
            context.UnprotectRtcpPacket);
    }

    private int ProtectAndRecord(byte[] payload, int length, out int outLength)
    {
        int result = _innerProtectRtp!(payload, length, out outLength);
        if (result == 0 && outLength >= 12)
        {
            _retransmissions.Record(
                BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(2)),
                payload.AsSpan(0, outLength),
                Stopwatch.GetTimestamp());
        }

        return result;
    }

    /// <summary>
    /// Reenvia os pacotes que o navegador pediu por NACK. Sem isto um unico
    /// pacote perdido no Wi-Fi parava o decoder ate o proximo keyframe (1 a 3 s).
    /// </summary>
    private void RetransmitLostPackets(byte[] buffer)
    {
        var stream = _peerConnection?.VideoStream;
        var channel = _rtpChannel;
        var track = stream?.LocalTrack;
        if (stream is null || channel is null || track is null || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        lock (_sendLock)
        {
            _nackedSequenceNumbers.Clear();
            RtcpFeedback.ReadNacks(buffer, track.Ssrc, _nackedSequenceNumbers);
            if (_nackedSequenceNumbers.Count == 0)
            {
                return;
            }

            double rttMs = _metricsCollector.LatestClientRttMs ?? DefaultRttMs;
            long now = Stopwatch.GetTimestamp();
            foreach (ushort sequenceNumber in _nackedSequenceNumbers)
            {
                var decision = _retransmissions.TryTake(
                    sequenceNumber, now, rttMs, _currentTargetBitrateKbps, out byte[]? packet);
                if (decision == RetransmissionDecision.Send)
                {
                    channel.Send(RTPChannelSocketsEnum.RTP, stream.DestinationEndPoint, packet);
                    _retransmittedCount++;
                }
            }

            _nackedCount += _nackedSequenceNumbers.Count;
            if (_nackLogTicks == 0 || Stopwatch.GetElapsedTime(_nackLogTicks, now).TotalMilliseconds >= NackLogIntervalMs)
            {
                Console.Error.WriteLine($"[session] reenvio de video nesta sessao: {_nackedCount} pacotes pedidos, {_retransmittedCount} reenviados");
                _nackLogTicks = now;
            }
        }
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
        return VideoFeedbackSdp.AddNack(offer.sdp);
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

            if (IsStaleMove(command, ref _lastPositionSeq))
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

    /// <summary>
    /// Movimento mais velho que a ultima posicao aplicada chegou atrasado
    /// (retransmissao no canal sem ordem): aplicar faria o cursor voltar.
    /// Comandos com posicao atualizam a marca; os demais passam direto.
    /// </summary>
    internal static bool IsStaleMove(InputCommandDto command, ref long lastPositionSeq)
    {
        if (command.Seq <= 0 || !command.NormX.HasValue || !command.NormY.HasValue)
        {
            return false;
        }

        bool isMove = string.Equals(command.Action?.Trim(), "mouse_move", StringComparison.OrdinalIgnoreCase);
        while (true)
        {
            long last = Interlocked.Read(ref lastPositionSeq);
            if (command.Seq <= last)
            {
                return isMove;
            }

            if (Interlocked.CompareExchange(ref lastPositionSeq, command.Seq, last) == last)
            {
                return false;
            }
        }
    }

    public void SetAudioEnabled(bool enabled)
    {
        _audioEnabled = enabled;
        _audioStreamer?.SetEnabled(enabled);
    }

    private void StartAudio()
    {
        try
        {
            var streamer = new SystemAudioStreamer(SendAudioPacket, (uint)Random.Shared.Next());
            streamer.SetEnabled(_audioEnabled);
            streamer.Start();
            _audioStreamer = streamer;
        }
        catch (Exception ex)
        {
            // Sem som o vídeo segue igual.
            Console.Error.WriteLine($"[audio] som do PC indisponível: {ex.Message}");
        }
    }

    private void SendAudioPacket(uint rtpTimestamp, ReadOnlySpan<byte> packet)
    {
        var pc = _peerConnection;
        if (pc is null || pc.connectionState != RTCPeerConnectionState.connected || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var track = pc.AudioStream?.LocalTrack;
        if (track is null)
        {
            return;
        }

        byte[] payload = packet.ToArray();
        lock (_sendLock)
        {
            if (RtpTimestampSetter is not null)
            {
                // Timestamp do quadro (avança também nas pausas, ver OpusPacketizer).
                RtpTimestampSetter(track, rtpTimestamp);
                pc.SendAudio(0, payload);
            }
            else
            {
                pc.SendAudio(OpusPacketizer.FrameSamples, payload);
            }
        }
    }

    public void SetLatencyMode(PlayoutLatencyMode mode)
    {
        if (_playoutDelay.Mode == mode)
        {
            return;
        }

        _playoutDelay.Mode = mode;
        (int minMs, int maxMs) = PlayoutDelayExtension.DelayLimits(mode);
        Console.Error.WriteLine($"[session] atraso de exibicao: {PlayoutLatencyModes.ToWireName(mode)} (playout-delay {minMs}-{maxMs} ms)");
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

        if (!VideoFeedbackSdp.AcceptsNack(sdpAnswer))
        {
            Console.Error.WriteLine("[session] o navegador nao aceitou o NACK: pacote perdido so se recupera com keyframe");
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
        // O minimo era 4000 kbps: o perfil Constrained (3500) nunca chegava ao
        // encoder e a "descida" para ele nao aliviava a rede.
        _currentTargetBitrateKbps = Math.Clamp(bitrateKbps, 1000, 30000);
        // O fps do perfil vale como teto do loop (nunca acima do pedido no inicio).
        _currentTargetFps = Math.Clamp(fps, 10, Math.Max(10, _encoderTimebaseFps));
        // NUNCA toca o encoder nativo aqui. Este metodo roda na thread do
        // WebSocket; a config do libvpx nao e thread-safe contra encode
        // concorrente — a chamada direta corrompia memoria nativa e derrubava
        // o processo (AccessViolationException fatal em set_RcTargetBitrate,
        // disparado pelo AdaptiveQualityController quando o RTT do cliente
        // remoto piorava). O loop de encode aplica o valor pendente entre
        // frames, na unica thread que possui o contexto nativo — mesmo padrao
        // ja usado por _forceKeyFrameRequested.
        _pendingBitrateKbps = EncoderBitrateKbps();
        _bitrateUpdatePending = true;
        Console.Error.WriteLine($"[session] qualidade alvo: {_currentTargetBitrateKbps} kbps @ {_currentTargetFps} fps (libvpx: {_pendingBitrateKbps} kbps em timebase 1/{_encoderTimebaseFps})");
        return Task.CompletedTask;
    }

    /// <summary>
    /// Bitrate para o libvpx: o SIPSorcery manda todo quadro com duracao 1 e o
    /// libvpx da a cada quadro bitrate/timebase. Com o loop a menos fps que o
    /// timebase, o alvo e escalado para cada quadro receber bitrate/fps.
    /// </summary>
    private int EncoderBitrateKbps()
    {
        int timebase = Math.Max(1, _encoderTimebaseFps);
        int fps = Math.Clamp(_currentTargetFps, 1, timebase);
        return Math.Clamp((int)Math.Round((double)_currentTargetBitrateKbps * timebase / fps), 1000, 30000);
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

    /// <summary>BGRA -> I420 (AVX2 quando disponivel; ver I420Conversion).</summary>
    public static void FastBgraToI420(
        byte[] bgra,
        byte[] i420,
        int srcWidth,
        int srcHeight,
        int targetWidth,
        int targetHeight,
        int srcStride = 0) =>
        I420Conversion.BgraToI420(bgra, i420, srcWidth, srcHeight, targetWidth, targetHeight, srcStride);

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

    private static Action<MediaStreamTrack, uint>? CreateRtpTimestampSetter()
    {
        try
        {
            var setter = typeof(MediaStreamTrack).GetProperty("Timestamp")?.GetSetMethod(nonPublic: true);
            return setter is null
                ? null
                : (Action<MediaStreamTrack, uint>)Delegate.CreateDelegate(typeof(Action<MediaStreamTrack, uint>), setter);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Timestamp RTP (90 kHz) do quadro obtido em <paramref name="frameTicks"/>,
    /// sempre crescente. Parte do valor aleatorio que o SIPSorcery sorteou.
    /// </summary>
    private uint NextRtpTimestamp(MediaStreamTrack track, long frameTicks)
    {
        if (frameTicks == 0)
        {
            frameTicks = Stopwatch.GetTimestamp();
        }

        if (!_rtpClockStarted)
        {
            _rtpClockStarted = true;
            _rtpStartTicks = frameTicks;
            _rtpBaseTimestamp = track.Timestamp;
            _lastRtpTimestamp = _rtpBaseTimestamp;
            return _rtpBaseTimestamp;
        }

        long elapsedTicks = frameTicks - _rtpStartTicks;
        uint timestamp = unchecked(_rtpBaseTimestamp + (uint)(long)(elapsedTicks * (90000.0 / Stopwatch.Frequency)));
        if (unchecked((int)(timestamp - _lastRtpTimestamp)) <= 0)
        {
            timestamp = unchecked(_lastRtpTimestamp + 1);
        }

        _lastRtpTimestamp = timestamp;
        return timestamp;
    }

    /// <summary>Dorme ate <paramref name="deadlineTicks"/> com o timer de alta resolucao.</summary>
    private static void WaitUntil(long deadlineTicks, IntPtr hHighResTimer, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            long remainingTicks = deadlineTicks - Stopwatch.GetTimestamp();
            double remainingMs = remainingTicks * 1000.0 / Stopwatch.Frequency;
            if (remainingMs <= 0.5)
            {
                break;
            }

            if (hHighResTimer != IntPtr.Zero)
            {
                long dueTime = -(long)(remainingMs * 10000.0);
                SetWaitableTimer(hHighResTimer, ref dueTime, 0, IntPtr.Zero, IntPtr.Zero, false);
                WaitForSingleObject(hHighResTimer, (uint)Math.Min(100, remainingMs + 5));
            }
            else
            {
                int sleepMs = (int)Math.Floor(remainingMs - 1.0);
                if (sleepMs <= 0)
                {
                    break;
                }

                SleepOrThrowIfCancelled(sleepMs, ct);
            }
        }

        while (Stopwatch.GetTimestamp() < deadlineTicks)
        {
            Thread.SpinWait(10);
        }
    }

    /// <summary>
    /// Loop de captura e encode, guiado por mudanca na tela.
    ///
    /// Antes era um relogio fixo: a cada 1/fps pedia um quadro ao DXGI sem
    /// esperar (timeout 0). Dois problemas no caminho de cada quadro:
    ///  - atraso: o quadro novo do DWM esperava o proximo tique, em media meio
    ///    intervalo (8 ms a 60 fps, 16 ms a 30 fps);
    ///  - tranco: o relogio do loop e o do DWM andam quase na mesma frequencia
    ///    sem fase fixa, entao de tempos em tempos dois tiques caiam no mesmo
    ///    quadro do DWM (repetido) e o seguinte era pulado.
    /// Agora o loop ESPERA o proximo quadro do DWM (ou do cursor) e o codifica
    /// na hora em que chega. O teto de fps e um balde de fichas (uma ficha a
    /// cada 1/fps, no maximo 1,5): segue o ritmo do conteudo e, num monitor de
    /// 144 Hz, ainda entrega a media de fps pedida.
    /// Tela parada: o I420 anterior e recodificado, sem copiar nem converter —
    /// no ritmo cheio entre QuietFrames quadros e SettleMs depois da ultima
    /// mudanca (o VP8 refina a nitidez) e depois a cada KeepAliveMs.
    /// </summary>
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

        // A captura ja sai no tamanho codificado (ver InitializeAndCreateOfferAsync).
        int encodeWidth = VideoFrameGeometry.AlignEncodeWidth(width);
        int encodeHeight = VideoFrameGeometry.AlignEncodeHeight(height);
        int i420Size = encodeWidth * encodeHeight * 3 / 2;
        byte[] i420Buffer = new byte[i420Size];
        bool i420Ready = false;

        // O primeiro quadro obrigatoriamente deve ser KeyFrame (I-Frame) para inicializar o decodificador remoto
        _forceKeyFrameRequested = true;

        // Sem o timestamp real o RTP so anda de 1/fps em 1/fps: pular quadros
        // pareceria atraso ao Chrome. Nesse caso reenvia sempre no ritmo cheio.
        bool canSkipFrames = RtpTimestampSetter is not null;
        long settleTicks = Stopwatch.Frequency * SettleMs / 1000;
        long keepAliveTicks = Stopwatch.Frequency * KeepAliveMs / 1000;
        long slackTicks = (long)(Stopwatch.Frequency * PacingSlackMs / 1000.0);

        double frameTokens = MaxFrameTokens;
        long tokensUpdatedTicks = Stopwatch.GetTimestamp();
        long lastFrameTicks = 0;   // instante do ultimo quadro entregue ao encoder
        long lastChangeTicks = 0;  // ultima mudanca de imagem ou cursor
        long lastForcedKeyFrameTimestamp = 0;
        int falhasConsecutivas = 0;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    int currentFps = Math.Clamp(_currentTargetFps, 1, 60);
                    long ticksPerFrame = Stopwatch.Frequency / currentFps;
                    uint frameDurationMs = (uint)Math.Max(1, (int)Math.Round(1000.0 / currentFps));

                    if (!_sessionManager.IsCaptureAllowed ||
                        _peerConnection?.connectionState != RTCPeerConnectionState.connected ||
                        _videoEncoderEndPoint is null)
                    {
                        SleepOrThrowIfCancelled(15, ct);
                        lastFrameTicks = 0;
                        continue;
                    }

                    // 1. Teto de fps: sem ficha, nada de quadro novo ainda.
                    long now = Stopwatch.GetTimestamp();
                    frameTokens = Math.Min(MaxFrameTokens, frameTokens + ((now - tokensUpdatedTicks) / (double)ticksPerFrame));
                    tokensUpdatedTicks = now;
                    double tokenThreshold = 1.0 - ((double)slackTicks / ticksPerFrame);
                    if (frameTokens < tokenThreshold)
                    {
                        WaitUntil(now + (long)((tokenThreshold - frameTokens) * ticksPerFrame), hHighResTimer, ct);
                        continue;
                    }

                    // 2. Prazo para recodificar o quadro anterior se nada mudar.
                    bool keyFrameDue = _forceKeyFrameRequested &&
                        Stopwatch.GetElapsedTime(lastForcedKeyFrameTimestamp).TotalMilliseconds >= MinKeyFrameIntervalMs;
                    long repeatAt;
                    if (!i420Ready)
                    {
                        repeatAt = long.MaxValue;
                    }
                    else if (keyFrameDue || lastFrameTicks == 0)
                    {
                        repeatAt = now; // keyframe pedido (PLI) ou volta da conexao: sai ja
                    }
                    else if (!canSkipFrames)
                    {
                        repeatAt = lastFrameTicks + ticksPerFrame;
                    }
                    else
                    {
                        repeatAt = lastFrameTicks + keepAliveTicks;
                        long refineAt = Math.Max(lastFrameTicks + ticksPerFrame, lastChangeTicks + (QuietFrames * ticksPerFrame));
                        if (refineAt < lastChangeTicks + settleTicks && refineAt < repeatAt)
                        {
                            repeatAt = refineAt;
                        }
                    }

                    // 3. Espera a mudanca (em fatias curtas, para atender um
                    //    keyframe pedido no meio). Sem imagem ainda: quadro inteiro.
                    RawFrame? captured;
                    if (!i420Ready)
                    {
                        var pendingFull = _captureSource.CaptureFrameAsync(ct);
                        captured = pendingFull.IsCompleted ? pendingFull.Result : pendingFull.AsTask().GetAwaiter().GetResult();
                    }
                    else
                    {
                        int waitMs = (int)Math.Clamp((repeatAt - now) * 1000 / Stopwatch.Frequency, 0, MaxWaitSliceMs);
                        var pending = _captureSource.WaitForFrameAsync(waitMs, ct);
                        captured = pending.IsCompleted ? pending.Result : pending.AsTask().GetAwaiter().GetResult();
                    }

                    using var frame = captured;
                    if (frame is null)
                    {
                        // Sem quadro (captura se refazendo): tenta de novo logo.
                        SleepOrThrowIfCancelled(1, ct);
                        continue;
                    }

                    long frameTicks;
                    double captureMs = 0;
                    bool repeated = frame.IsUnchanged;
                    if (repeated)
                    {
                        now = Stopwatch.GetTimestamp();
                        if (!i420Ready || now < repeatAt - slackTicks)
                        {
                            continue; // voltou antes do prazo (aviso do cursor sem mudanca visivel)
                        }

                        frameTicks = now;
                    }
                    else
                    {
                        long convertStart = Stopwatch.GetTimestamp();
                        bool isBgra = (frame.Stride >= frame.Width * 4) || (frame.DataLength >= frame.Width * frame.Height * 4);
                        if (isBgra)
                        {
                            FastBgraToI420(frame.Buffer, i420Buffer, frame.Width, frame.Height, encodeWidth, encodeHeight, frame.Stride);
                        }
                        else
                        {
                            FastBgrToI420(frame.Buffer, i420Buffer, frame.Width, frame.Height, encodeWidth, encodeHeight, frame.Stride);
                        }

                        i420Ready = true;
                        captureMs = frame.CaptureDurationMs + Stopwatch.GetElapsedTime(convertStart).TotalMilliseconds;
                        frameTicks = frame.TimestampTicks != 0 ? frame.TimestampTicks : Stopwatch.GetTimestamp();
                        lastChangeTicks = frameTicks;
                        frameTokens -= 1.0;
                    }

                    // Bitrate pendente é aplicado AQUI, na thread do encode — única
                    // dona do contexto nativo do libvpx (ver SetTargetQualityAsync).
                    if (_bitrateUpdatePending)
                    {
                        _bitrateUpdatePending = false;
                        _encoderTuner.ApplyBitrate(_videoEncoderEndPoint, _pendingBitrateKbps);
                    }

                    // Keyframe periodico de seguranca, contado a partir do ULTIMO
                    // keyframe forcado de qualquer causa (um PLI recente adia este).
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
                        // VPX_EFLAG_FORCE_KF no vpx_codec_encode.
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

                    _encodingFrameTicks = frameTicks;
                    long encodeStart = Stopwatch.GetTimestamp();
                    _videoEncoderEndPoint.ExternalVideoSourceRawSample(
                        frameDurationMs,
                        encodeWidth,
                        encodeHeight,
                        i420Buffer,
                        VideoPixelFormatsEnum.I420);
                    double encodeDurationMs = Stopwatch.GetElapsedTime(encodeStart).TotalMilliseconds;
                    lastFrameTicks = frameTicks;

                    // O SIPSorcery cria o encoder no primeiro quadro com 1 thread e
                    // timebase 1/30: reconfigura aqui, entre quadros, na thread que
                    // possui o contexto nativo (so age uma vez por encoder).
                    _encoderTuner.EnsureConfigured(
                        _videoEncoderEndPoint, encodeWidth, encodeHeight, _encoderTimebaseFps, EncoderBitrateKbps());
                    VpxBufferCollector.CollectIfDue();

                    _metricsCollector.RecordServerFrame(
                        captureMs,
                        encodeDurationMs,
                        encodeWidth,
                        encodeHeight,
                        repeated,
                        _captureSource.ActiveSource);
                    falhasConsecutivas = 0; // quadro encodado com sucesso: contador de falhas zera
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

        _audioStreamer?.Dispose();
        _audioStreamer = null;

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

        if (_moveDataChannel is not null)
        {
            _moveDataChannel.onmessage -= HandleControlDataChannelMessage;
            _moveDataChannel = null;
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

        // O loop de encode, único dono do contexto do libvpx, já terminou. Sem
        // isto cada sessão deixava para trás ~50 MB e as 4 threads do encoder.
        try
        {
            _videoEncoderEndPoint?.Dispose();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[session] falha ao liberar o encoder: {ex.Message}");
        }

        _videoEncoderEndPoint = null;
    }
}
