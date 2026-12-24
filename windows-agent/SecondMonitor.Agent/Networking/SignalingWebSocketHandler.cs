using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SecondMonitor.Agent.Capture;
using SecondMonitor.Agent.Configuration;
using SecondMonitor.Agent.Input;
using SecondMonitor.Agent.Session;
using SecondMonitor.Agent.Streaming;
using SecondMonitor.Agent.VirtualDisplay;

namespace SecondMonitor.Agent.Networking;

public sealed record SignalingResponseEnvelope
{
    [JsonPropertyName("type")]
    public required string Type { get; init; }

    [JsonPropertyName("success")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Success { get; init; }

    [JsonPropertyName("sessionId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SessionId { get; init; }

    [JsonPropertyName("sessionToken")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SessionToken { get; init; }

    [JsonPropertyName("expiresAtUtc")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ExpiresAtUtc { get; init; }

    [JsonPropertyName("displays")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<DisplayDto>? Displays { get; init; }

    [JsonPropertyName("iceServers")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<IceServerDto>? IceServers { get; init; }

    [JsonPropertyName("iceTransportPolicy")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? IceTransportPolicy { get; init; }

    [JsonPropertyName("sdp")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Sdp { get; init; }

    [JsonPropertyName("state")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? State { get; init; }

    [JsonPropertyName("queued")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Queued { get; init; }

    [JsonPropertyName("drainedIceCandidatesCount")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? DrainedIceCandidatesCount { get; init; }

    [JsonPropertyName("metrics")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StageMetricsSnapshot? Metrics { get; init; }

    [JsonPropertyName("seq")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? Seq { get; init; }

    [JsonPropertyName("statusCode")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StatusCode { get; init; }

    [JsonPropertyName("inputProcessDurationMs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? InputProcessDurationMs { get; init; }

    [JsonPropertyName("clientTimestampMs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ClientTimestampMs { get; init; }

    [JsonPropertyName("inputEnabled")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? InputEnabled { get; init; }

    [JsonPropertyName("virtualDisplaySupported")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? VirtualDisplaySupported { get; init; }

    [JsonPropertyName("virtualDisplayDriverName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? VirtualDisplayDriverName { get; init; }

    [JsonPropertyName("virtualDisplayActive")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? VirtualDisplayActive { get; init; }

    [JsonPropertyName("activeDisplayIndex")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ActiveDisplayIndex { get; init; }

    [JsonPropertyName("virtualDisplayStatusMessage")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? VirtualDisplayStatusMessage { get; init; }

    [JsonPropertyName("errorCode")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ErrorCode { get; init; }

    [JsonPropertyName("message")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Message { get; init; }

    [JsonPropertyName("retryAfterSeconds")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? RetryAfterSeconds { get; init; }

    [JsonPropertyName("iceRestart")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? IceRestart { get; init; }

    [JsonPropertyName("forceRelay")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ForceRelay { get; init; }

    [JsonPropertyName("profile")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Profile { get; init; }

    [JsonPropertyName("profileName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProfileName { get; init; }

    [JsonPropertyName("targetBitrateKbps")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? TargetBitrateKbps { get; init; }

    [JsonPropertyName("targetFps")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? TargetFps { get; init; }

    [JsonPropertyName("reason")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; init; }

    [JsonPropertyName("latencyMode")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LatencyMode { get; init; }

    [JsonPropertyName("audioEnabled")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? AudioEnabled { get; init; }

    [JsonPropertyName("pairedToken")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PairedToken { get; init; }

    [JsonIgnore]
    public bool ShouldCloseConnection { get; init; }
}

public sealed class SignalingWebSocketHandler : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly AgentOptions _options;
    private readonly SessionManager _sessionManager;
    private readonly IceServerConfigurationService _iceConfigService;
    private readonly CompositeScreenCaptureFactory _captureFactory;
    private readonly PerformanceMetricsCollector _metricsCollector;
    private readonly IVideoStreamSessionFactory _streamSessionFactory;
    private readonly IInputCommandChannel? _inputCommandChannel;
    private readonly IVirtualDisplayController? _virtualDisplayController;
    private readonly ITurnCredentialsProvider? _turnCredentialsProvider;
    private readonly SecondMonitor.Agent.Streaming.IAdaptiveQualityController? _adaptiveQualityController;
    private readonly IIceRestartCoordinator? _iceRestartCoordinator;
    private readonly IPairedDeviceStore? _pairedDeviceStore;
    private readonly PendingIceCandidateQueue _iceQueue = new(maxCapacity: 64);
    private readonly SemaphoreSlim _sessionSwitchLock = new(1, 1);
    private readonly SemaphoreSlim _socketSendLock = new(1, 1);
    private int _disposed;

    private IVideoStreamSession? _activeStreamSession;
    private WebSocket? _activeSocket;
    private long _lastClientPacketsLost;
    private long _lastClientFramesDropped;
    private long _lastClientPresentationRecoveries;
    private long _lastClientFramesDecoded;
    private DateTimeOffset _lastStallKeyFrameTime = DateTimeOffset.MinValue;
    private int _requestedFps = 60;
    // Atraso de exibicao pedido pelo cliente (start_session / set_latency_mode).
    private PlayoutLatencyMode _latencyMode = PlayoutLatencyMode.Low;
    // Som do PC no cliente (start_session / set_audio). Ligado por padrão.
    private bool _audioEnabled = true;

    public SignalingWebSocketHandler(
        AgentOptions options,
        SessionManager sessionManager,
        IceServerConfigurationService iceConfigService,
        CompositeScreenCaptureFactory captureFactory,
        PerformanceMetricsCollector metricsCollector,
        IVideoStreamSessionFactory streamSessionFactory,
        IInputCommandChannel? inputCommandChannel = null,
        IVirtualDisplayController? virtualDisplayController = null,
        ITurnCredentialsProvider? turnCredentialsProvider = null,
        SecondMonitor.Agent.Streaming.IAdaptiveQualityController? adaptiveQualityController = null,
        IIceRestartCoordinator? iceRestartCoordinator = null,
        IPairedDeviceStore? pairedDeviceStore = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _sessionManager = sessionManager ?? throw new ArgumentNullException(nameof(sessionManager));
        _iceConfigService = iceConfigService ?? throw new ArgumentNullException(nameof(iceConfigService));
        _captureFactory = captureFactory ?? throw new ArgumentNullException(nameof(captureFactory));
        _metricsCollector = metricsCollector ?? throw new ArgumentNullException(nameof(metricsCollector));
        _streamSessionFactory = streamSessionFactory ?? throw new ArgumentNullException(nameof(streamSessionFactory));
        _inputCommandChannel = inputCommandChannel;
        _virtualDisplayController = virtualDisplayController;
        _turnCredentialsProvider = turnCredentialsProvider;
        _adaptiveQualityController = adaptiveQualityController;
        _iceRestartCoordinator = iceRestartCoordinator;
        _pairedDeviceStore = pairedDeviceStore;

        if (_iceRestartCoordinator is not null)
        {
            _iceRestartCoordinator.OnIceRestartOfferRequired += HandleIceRestartOfferRequiredAsync;
        }
    }

    private async Task HandleIceRestartOfferRequiredAsync(bool forceRelay, CancellationToken ct)
    {
        await _sessionSwitchLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_activeStreamSession is null || _sessionManager.ActiveSession is null)
            {
                return;
            }

            _iceQueue.Reset();
            string sdp = await _activeStreamSession.CreateIceRestartOfferAsync(forceRelay, ct).ConfigureAwait(false);

            var offerEnvelope = new SignalingResponseEnvelope
            {
                Type = "webrtc_offer",
                SessionToken = _sessionManager.ActiveSession.SessionToken,
                Sdp = sdp,
                IceRestart = true,
                ForceRelay = forceRelay,
                ActiveDisplayIndex = _sessionManager.ActiveSession.DisplayIndex,
                VirtualDisplayActive = _virtualDisplayController?.IsVirtualDisplayActive ?? false,
                InputEnabled = _inputCommandChannel?.IsEnabled ?? true
            };

            await SendAsyncJsonToActiveSocket(offerEnvelope).ConfigureAwait(false);
        }
        finally
        {
            _sessionSwitchLock.Release();
        }
    }

    public bool IsActiveSessionSocket(WebSocket socket) =>
        ReferenceEquals(_activeSocket, socket);

    public void NotifySocketClosed(WebSocket socket)
    {
        if (Interlocked.CompareExchange(ref _activeSocket, null, socket) == socket)
        {
            _inputCommandChannel?.ReleaseAllPressedInputs();
        }
    }

    public bool IsOriginAllowed(string? originHeader, string hostHeader)
    {
        if (string.IsNullOrWhiteSpace(originHeader))
        {
            return true;
        }

        if (!Uri.TryCreate(originHeader, UriKind.Absolute, out var originUri))
        {
            return false;
        }

        string originAuthority = originUri.Authority;
        if (string.Equals(originAuthority, hostHeader, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(originUri.Host, hostHeader.Split(':')[0], StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (_options.AllowedOrigins.Any(allowed =>
                string.Equals(allowed.TrimEnd('/'), originHeader.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    public Task<SignalingResponseEnvelope> ProcessMessageAsync(
        string clientIp,
        string rawJson,
        CancellationToken ct) =>
        ProcessMessageForSocketAsync(null, clientIp, rawJson, ct);

    public async Task<SignalingResponseEnvelope> ProcessMessageForSocketAsync(
        WebSocket? senderSocket,
        string clientIp,
        string rawJson,
        CancellationToken ct)
    {
        if (string.IsNullOrEmpty(rawJson))
        {
            return ErrorResponse("INVALID_PAYLOAD", "Message payload cannot be empty.", shouldClose: true);
        }

        int byteCount = Encoding.UTF8.GetByteCount(rawJson);
        if (byteCount > _options.MaxWebSocketPayloadBytes)
        {
            return ErrorResponse("PAYLOAD_TOO_LARGE", $"Payload exceeds maximum allowed {_options.MaxWebSocketPayloadBytes} bytes.", shouldClose: true);
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(rawJson);
        }
        catch (JsonException)
        {
            return ErrorResponse("INVALID_JSON", "Malformed JSON message.", shouldClose: true);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("type", out var typeProp) ||
                typeProp.ValueKind != JsonValueKind.String)
            {
                return ErrorResponse("MISSING_TYPE", "Message must be a JSON object with a string 'type' field.", shouldClose: true);
            }

            string messageType = typeProp.GetString() ?? string.Empty;
            DateTimeOffset nowUtc = DateTimeOffset.UtcNow;

            if (string.Equals(messageType, "auth_request", StringComparison.Ordinal) ||
                string.Equals(messageType, "auth", StringComparison.Ordinal))
            {
                return await HandleAuthRequestAsync(senderSocket, clientIp, root, nowUtc).ConfigureAwait(false);
            }

            string? sessionToken = root.TryGetProperty("sessionToken", out var tokenProp) && tokenProp.ValueKind == JsonValueKind.String
                ? tokenProp.GetString()
                : null;

            if (string.Equals(messageType, "resume_session", StringComparison.Ordinal))
            {
                return await HandleResumeSessionAsync(senderSocket, sessionToken, nowUtc, ct).ConfigureAwait(false);
            }

            switch (_sessionManager.GetTokenStatus(sessionToken, nowUtc))
            {
                case SessionTokenStatus.Active:
                    break;
                case SessionTokenStatus.Suspended when messageType == "session_end":
                    return await HandleSessionEndAsync(sessionToken!).ConfigureAwait(false);
                case SessionTokenStatus.Suspended:
                    return SessionSuspendedResponse();
                case SessionTokenStatus.Replaced:
                    return SessionReplacedResponse();
                default:
                    return ErrorResponse("UNAUTHORIZED", "Valid sessionToken is required for this command.", shouldClose: true);
            }

            if (senderSocket is not null)
            {
                Interlocked.Exchange(ref _activeSocket, senderSocket);
            }

            return messageType switch
            {
                "start_session" => await StartSessionOrExplainAsync(sessionToken!, root, nowUtc, ct).ConfigureAwait(false),
                "webrtc_answer" => await HandleWebRtcAnswerAsync(root, ct).ConfigureAwait(false),
                "ice_candidate" => await HandleRemoteIceCandidateAsync(root, ct).ConfigureAwait(false),
                "client_metrics" => await HandleClientMetricsAsync(root, ct).ConfigureAwait(false),
                "input_command" => HandleInputCommand(sessionToken!, rawJson, nowUtc),
                "input_toggle" => HandleInputToggle(root),
                "request_keyframe" => HandleRequestKeyFrame(),
                "set_latency_mode" => HandleSetLatencyMode(root),
                "set_audio" => HandleSetAudio(root),
                "session_end" => await HandleSessionEndAsync(sessionToken!).ConfigureAwait(false),
                _ => ErrorResponse("UNKNOWN_COMMAND", $"Unsupported message type '{messageType}'.", shouldClose: false)
            };
        }
    }

    private SignalingResponseEnvelope HandleInputCommand(string sessionToken, string rawJson, DateTimeOffset nowUtc)
    {
        if (_inputCommandChannel is null)
        {
            return ErrorResponse("INPUT_UNAVAILABLE", "Input command channel is not configured.", shouldClose: false);
        }

        var dto = JsonSerializer.Deserialize<InputCommandDto>(rawJson, JsonOptions);
        if (dto is null)
        {
            return ErrorResponse("INVALID_INPUT_COMMAND", "Failed to parse input_command.", shouldClose: false);
        }

        var cmd = dto with { SessionToken = sessionToken };
        var result = _inputCommandChannel.ProcessCommand(cmd, nowUtc);

        return new SignalingResponseEnvelope
        {
            Type = "input_ack",
            Success = result.Accepted,
            Seq = cmd.Seq,
            StatusCode = result.StatusCode,
            InputProcessDurationMs = result.ProcessDurationMs,
            ClientTimestampMs = result.EchoClientTimestampMs,
            InputEnabled = _inputCommandChannel.IsEnabled
        };
    }

    private SignalingResponseEnvelope HandleInputToggle(JsonElement root)
    {
        if (_inputCommandChannel is null)
        {
            return ErrorResponse("INPUT_UNAVAILABLE", "Input command channel is not configured.", shouldClose: false);
        }

        bool nextEnabled = root.TryGetProperty("enabled", out var enabledProp) &&
                           (enabledProp.ValueKind == JsonValueKind.True || enabledProp.ValueKind == JsonValueKind.False)
            ? enabledProp.GetBoolean()
            : !_inputCommandChannel.IsEnabled;

        _inputCommandChannel.SetEnabled(nextEnabled);

        return new SignalingResponseEnvelope
        {
            Type = "input_mode_changed",
            Success = true,
            InputEnabled = _inputCommandChannel.IsEnabled
        };
    }

    private async Task<SignalingResponseEnvelope> HandleAuthRequestAsync(
        WebSocket? senderSocket,
        string clientIp,
        JsonElement root,
        DateTimeOffset nowUtc)
    {
        string? pin = root.TryGetProperty("pin", out var pinProp) && pinProp.ValueKind == JsonValueKind.String
            ? pinProp.GetString()
            : null;
        string? pairedToken = root.TryGetProperty("pairedToken", out var ptProp) && ptProp.ValueKind == JsonValueKind.String
            ? ptProp.GetString()
            : null;
        bool rememberDevice = root.TryGetProperty("rememberDevice", out var remProp) &&
            (remProp.ValueKind == JsonValueKind.True || remProp.ValueKind == JsonValueKind.False) &&
            remProp.GetBoolean();
        string clientName = root.TryGetProperty("clientName", out var nameProp) && nameProp.ValueKind == JsonValueKind.String
            ? (nameProp.GetString() ?? "Chromebook-Web")
            : "Chromebook-Web";

        AuthResult authResult;
        string? newPairedToken = null;
        bool authenticatedViaPin = false;

        if (!string.IsNullOrWhiteSpace(pairedToken))
        {
            bool isPairedValid = _pairedDeviceStore is not null &&
                                 await _pairedDeviceStore.ValidateDeviceTokenAsync(pairedToken).ConfigureAwait(false);
            if (isPairedValid)
            {
                authResult = await _sessionManager.AuthenticateWithPrevalidatedTokenAsync(clientIp, clientName, nowUtc).ConfigureAwait(false);
            }
            else
            {
                // CRIT-02: Retorna erro explícito de UNAUTHORIZED ao invés de INVALID_PIN
                return new SignalingResponseEnvelope
                {
                    Type = "auth_response",
                    Success = false,
                    ErrorCode = "UNAUTHORIZED",
                    Message = "Chave de pareamento do dispositivo é inválida, foi revogada ou expirou.",
                    RetryAfterSeconds = 0,
                    ShouldCloseConnection = false
                };
            }
        }
        else
        {
            authenticatedViaPin = true;
            authResult = await _sessionManager.AuthenticateAsync(clientIp, pin, clientName, nowUtc).ConfigureAwait(false);
        }

        if (!authResult.Success || authResult.SessionId is null || authResult.SessionToken is null)
        {
            return new SignalingResponseEnvelope
            {
                Type = "auth_response",
                Success = false,
                ErrorCode = authResult.ErrorCode ?? "AUTH_FAILED",
                Message = authResult.ErrorMessage ?? "Authentication failed.",
                RetryAfterSeconds = Math.Round(authResult.RetryAfter.TotalSeconds, 1),
                ShouldCloseConnection = authResult.ErrorCode == "RATE_LIMITED"
            };
        }

        // IMP-01: Apenas gera e cadastra novo pairedToken ao autenticar via PIN com rememberDevice
        if (authenticatedViaPin && rememberDevice && _pairedDeviceStore is not null)
        {
            newPairedToken = await _pairedDeviceStore.RegisterDeviceAsync(clientName).ConfigureAwait(false);
        }

        if (senderSocket is not null)
        {
            Interlocked.Exchange(ref _activeSocket, senderSocket);
        }

        _iceQueue.Reset();
        return await DescribeSessionAsync(new SignalingResponseEnvelope
        {
            Type = "auth_response",
            Success = true,
            SessionId = authResult.SessionId,
            SessionToken = authResult.SessionToken,
            PairedToken = newPairedToken,
            ExpiresAtUtc = authResult.ExpiresAtUtc
        }, nowUtc).ConfigureAwait(false);
    }

    /// <summary>
    /// O cliente voltou depois de uma queda (do vídeo ou só do WebSocket) e
    /// quer continuar com o mesmo token, sem PIN. O "state" da resposta diz se a
    /// transmissão ainda está no ar ou se ele precisa mandar start_session.
    /// </summary>
    private async Task<SignalingResponseEnvelope> HandleResumeSessionAsync(
        WebSocket? senderSocket, string? sessionToken, DateTimeOffset nowUtc, CancellationToken ct)
    {
        var status = await _sessionManager.TryResumeAsync(sessionToken, nowUtc).ConfigureAwait(false);
        if (status == SessionTokenStatus.Replaced)
        {
            return SessionReplacedResponse();
        }

        if (status != SessionTokenStatus.Active || _sessionManager.ActiveSession is not { } session)
        {
            // Não fecha a conexão: por ela mesma o cliente se autentica de novo.
            return ErrorResponse("UNAUTHORIZED", "The session no longer exists. Authenticate again.", shouldClose: false);
        }

        if (senderSocket is not null)
        {
            Interlocked.Exchange(ref _activeSocket, senderSocket);
        }

        return await DescribeSessionAsync(new SignalingResponseEnvelope
        {
            Type = "session_resumed",
            Success = true,
            SessionId = session.SessionId,
            SessionToken = session.SessionToken,
            ExpiresAtUtc = session.ExpiresAtUtc,
            State = _sessionManager.CurrentState.ToString()
        }, nowUtc).ConfigureAwait(false);
    }

    /// <summary>
    /// A sessão pode cair no meio do start_session (iniciar leva segundos). O
    /// cliente recebe o motivo; antes a exceção fechava a conexão dele.
    /// </summary>
    private async Task<SignalingResponseEnvelope> StartSessionOrExplainAsync(
        string sessionToken, JsonElement root, DateTimeOffset nowUtc, CancellationToken ct)
    {
        try
        {
            return await HandleStartSessionAsync(sessionToken, root, nowUtc, ct).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException)
        {
            return _sessionManager.GetTokenStatus(sessionToken, nowUtc) == SessionTokenStatus.Replaced
                ? SessionReplacedResponse()
                : SessionSuspendedResponse();
        }
    }

    private static SignalingResponseEnvelope SessionSuspendedResponse() =>
        ErrorResponse("SESSION_SUSPENDED", "The stream was lost. Send resume_session, then start_session.", shouldClose: false);

    private static SignalingResponseEnvelope SessionReplacedResponse() =>
        ErrorResponse("SESSION_REPLACED", "Another authorized client took over this session.", shouldClose: true);

    /// <summary>Completa a resposta com o que o cliente precisa para iniciar a transmissão.</summary>
    private async Task<SignalingResponseEnvelope> DescribeSessionAsync(SignalingResponseEnvelope envelope, DateTimeOffset nowUtc)
    {
        await using var tempCapture = _captureFactory.CreateCaptureSource();
        var displays = tempCapture.GetAvailableDisplays()
            .Select(d => new DisplayDto(d.Index, d.Name, d.Width, d.Height, d.IsPrimary))
            .ToArray();

        var iceServers = _turnCredentialsProvider is not null
            ? _turnCredentialsProvider.GetIceServersForSession(envelope.SessionToken!)
                .Select(s => new IceServerDto(s.Urls, s.Username, s.Credential))
                .ToArray()
            : _iceConfigService.BuildClientIceServers(envelope.SessionId!, nowUtc);
        var vddStatus = _virtualDisplayController?.GetDriverStatus();

        return envelope with
        {
            Displays = displays,
            IceServers = iceServers,
            IceTransportPolicy = _options.IceTransportPolicy,
            InputEnabled = _inputCommandChannel?.IsEnabled ?? true,
            VirtualDisplaySupported = vddStatus?.IsAvailable ?? false,
            VirtualDisplayDriverName = vddStatus?.DriverName
        };
    }

    private async Task<(int Width, int Height)> ResolveStreamSizeAsync(int displayIndex, int requestedWidth, int requestedHeight)
    {
        int sourceWidth = 0;
        int sourceHeight = 0;
        try
        {
            await using var source = _captureFactory.CreateCaptureSource();
            var display = source.GetAvailableDisplays().FirstOrDefault(d => d.Index == displayIndex);
            if (display is not null)
            {
                sourceWidth = display.Width;
                sourceHeight = display.Height;
            }
        }
        catch
        {
            // Sem a geometria da tela: usa o tamanho pedido, como antes.
        }

        return VideoFrameGeometry.FitToSource(requestedWidth, requestedHeight, sourceWidth, sourceHeight);
    }

    private async Task<SignalingResponseEnvelope> HandleStartSessionAsync(
        string sessionToken,
        JsonElement root,
        DateTimeOffset nowUtc,
        CancellationToken ct)
    {
        int fallbackDisplayIndex = root.TryGetProperty("displayIndex", out var dProp) && dProp.TryGetInt32(out int dVal) ? dVal : 0;
        int width = root.TryGetProperty("width", out var wProp) && wProp.TryGetInt32(out int wVal) ? wVal : _options.DefaultWidth;
        int height = root.TryGetProperty("height", out var hProp) && hProp.TryGetInt32(out int hVal) ? hVal : _options.DefaultHeight;
        int fps = root.TryGetProperty("fps", out var fProp) && fProp.TryGetInt32(out int fVal) ? fVal : _options.DefaultFps;
        _requestedFps = fps;
        if (root.TryGetProperty("latencyMode", out var latencyProp) &&
            latencyProp.ValueKind == JsonValueKind.String &&
            PlayoutLatencyModes.TryParse(latencyProp.GetString(), out var requestedLatency))
        {
            _latencyMode = requestedLatency;
        }
        if (root.TryGetProperty("audioEnabled", out var audioProp) &&
            (audioProp.ValueKind == JsonValueKind.True || audioProp.ValueKind == JsonValueKind.False))
        {
            _audioEnabled = audioProp.GetBoolean();
        }

        bool useVirtualDisplay = root.TryGetProperty("useVirtualDisplay", out var vddProp) &&
                                 (vddProp.ValueKind == JsonValueKind.True || vddProp.ValueKind == JsonValueKind.False)
            ? vddProp.GetBoolean()
            : false;

        string placementRaw = root.TryGetProperty("virtualDisplayPlacement", out var placeProp) && placeProp.ValueKind == JsonValueKind.String
            ? placeProp.GetString() ?? _options.DefaultVirtualDisplayPlacement
            : _options.DefaultVirtualDisplayPlacement;

        VirtualDisplayPlacement placement = (placementRaw?.Trim().ToLowerInvariant()) switch
        {
            "left" => VirtualDisplayPlacement.Left,
            "above" or "top" => VirtualDisplayPlacement.Above,
            "below" or "bottom" => VirtualDisplayPlacement.Below,
            _ => VirtualDisplayPlacement.Right,
        };

        await _sessionSwitchLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            int targetDisplayIndex = fallbackDisplayIndex;
            bool virtualDisplayActive = false;
            string? virtualDisplayStatusMessage = null;
            string? virtualDisplayDriverName = null;

            if (_virtualDisplayController is not null)
            {
                var vddResult = await _virtualDisplayController.AcquireForSessionAsync(
                    new VirtualDisplaySessionRequest(
                        UseVirtualDisplay: useVirtualDisplay,
                        FallbackDisplayIndex: fallbackDisplayIndex,
                        Width: width,
                        Height: height,
                        RefreshRateHz: fps,
                        Placement: placement),
                    ct).ConfigureAwait(false);

                targetDisplayIndex = vddResult.TargetDisplayIndex;
                virtualDisplayActive = vddResult.IsVirtualDisplayActive;
                virtualDisplayStatusMessage = vddResult.StatusMessage;
                virtualDisplayDriverName = vddResult.DriverName;
            }

            // O cliente manda o tamanho real da tela dele; o vídeo sai na
            // proporção da tela capturada, cabendo nela (sem esticar).
            (width, height) = await ResolveStreamSizeAsync(targetDisplayIndex, width, height).ConfigureAwait(false);

            try
            {
                var lease = await _sessionManager.BeginNegotiationAsync(sessionToken, targetDisplayIndex, width, height, fps, nowUtc).ConfigureAwait(false);

                QualityProfileLevel initialProfile;
                if (fps >= 60)
                {
                    if (width >= 1920)
                    {
                        initialProfile = QualityProfileLevel.High;
                        if (_adaptiveQualityController is not null)
                        {
                            _adaptiveQualityController.MinAllowedProfile = QualityProfileLevel.Balanced;
                            _adaptiveQualityController.MaxAllowedProfile = QualityProfileLevel.Ultra;
                        }
                    }
                    else
                    {
                        initialProfile = _requestedFps >= 60 ? QualityProfileLevel.High : QualityProfileLevel.Balanced;
                        if (_adaptiveQualityController is not null)
                        {
                            _adaptiveQualityController.MinAllowedProfile = QualityProfileLevel.Balanced;
                            _adaptiveQualityController.MaxAllowedProfile = QualityProfileLevel.High;
                        }
                    }
                }
                else if (width >= 1920)
                {
                    initialProfile = QualityProfileLevel.High;
                    if (_adaptiveQualityController is not null)
                    {
                        _adaptiveQualityController.MinAllowedProfile = QualityProfileLevel.Balanced;
                        _adaptiveQualityController.MaxAllowedProfile = QualityProfileLevel.High;
                    }
                }
                else
                {
                    initialProfile = QualityProfileLevel.Balanced;
                    if (_adaptiveQualityController is not null)
                    {
                        _adaptiveQualityController.MinAllowedProfile = QualityProfileLevel.Low;
                        _adaptiveQualityController.MaxAllowedProfile = QualityProfileLevel.Balanced;
                    }
                }

                _adaptiveQualityController?.Reset(initialProfile, fps);
                _iceRestartCoordinator?.CancelActiveRecovery();
                await TeardownStreamSessionInternalAsync().ConfigureAwait(false);
                _iceQueue.Reset();

                _lastClientPacketsLost = 0;
                _lastClientFramesDropped = 0;
                _lastClientPresentationRecoveries = 0;
                var streamSession = _streamSessionFactory.CreateSession();
                streamSession.SetLatencyMode(_latencyMode);
                streamSession.SetAudioEnabled(_audioEnabled);
                long generationId = lease.GenerationId;

                streamSession.OnLocalIceCandidate += candidate =>
                {
                    _ = SendAsyncJsonToActiveSocket(new
                    {
                        type = "ice_candidate",
                        sessionId = lease.SessionId,
                        candidate = candidate.Candidate,
                        sdpMid = candidate.SdpMid,
                        sdpMLineIndex = candidate.SdpMLineIndex
                    });
                };

                streamSession.OnConnectionStateChanged += state =>
                {
                    _ = HandlePeerConnectionStateTransitionAsync(generationId, state);
                };

                var iceServers = _turnCredentialsProvider != null
                    ? _turnCredentialsProvider.GetIceServersForSession(lease.SessionId)
                        .Select(s => new IceServerDto(s.Urls, s.Username, s.Credential))
                        .ToList()
                    : _iceConfigService.BuildClientIceServers(lease.SessionId, nowUtc);
                string offerSdp;
                try
                {
                    offerSdp = await streamSession.InitializeAndCreateOfferAsync(
                        lease.DisplayIndex,
                        lease.Width,
                        lease.Height,
                        lease.Fps,
                        iceServers,
                        _options.IceTransportPolicy,
                        ct).ConfigureAwait(false);
                }
                catch
                {
                    await streamSession.DisposeAsync().ConfigureAwait(false);
                    throw;
                }

                _activeStreamSession = streamSession;
                _sessionManager.RegisterTeardownCallback(() => TeardownStreamSessionAsync(streamSession));
                if (_sessionManager.GenerationId != generationId)
                {
                    // Revogada ou trocada enquanto o stream era criado: a limpeza
                    // dela já passou e não conhecia este stream.
                    await TeardownStreamSessionInternalAsync().ConfigureAwait(false);
                    throw new UnauthorizedAccessException("The session ended while the stream was being created.");
                }

                // Perfil inicial no encoder ANTES do primeiro quadro: antes o
                // stream comecava com um bitrate fixo por largura (9000 kbps
                // em 1080p) e so convergia para o perfil na primeira mudanca.
                if (_adaptiveQualityController is not null)
                {
                    await streamSession.SetTargetQualityAsync(
                        _adaptiveQualityController.CurrentProfile.TargetBitrateKbps,
                        _adaptiveQualityController.EffectiveFps,
                        ct).ConfigureAwait(false);
                }

                return new SignalingResponseEnvelope
                {
                    Type = "webrtc_offer",
                    LatencyMode = PlayoutLatencyModes.ToWireName(_latencyMode),
                    SessionId = lease.SessionId,
                    Sdp = offerSdp,
                    State = _sessionManager.CurrentState.ToString(),
                    InputEnabled = _inputCommandChannel?.IsEnabled ?? true,
                    VirtualDisplayActive = virtualDisplayActive,
                    ActiveDisplayIndex = lease.DisplayIndex,
                    VirtualDisplayDriverName = virtualDisplayDriverName,
                    VirtualDisplayStatusMessage = virtualDisplayStatusMessage
                };
            }
            catch
            {
                if (virtualDisplayActive && _virtualDisplayController is not null)
                {
                    await _virtualDisplayController.ReleaseActiveVirtualDisplayAsync(CancellationToken.None).ConfigureAwait(false);
                }

                throw;
            }
        }
        finally
        {
            _sessionSwitchLock.Release();
        }
    }

    /// <summary>
    /// Confere o monitor do PC durante a sessão (ver
    /// <see cref="IVirtualDisplayController.CheckPcMonitorAsync"/>). Quando outro
    /// monitor assume, o fps volta já ao pedido (o teto tinha baixado pela
    /// lentidão do anterior) e o cliente avisa a pessoa.
    /// </summary>
    public async Task CheckPcMonitorAsync(CancellationToken ct)
    {
        if (_virtualDisplayController is null)
        {
            return;
        }

        PcMonitorChange change = await _virtualDisplayController.CheckPcMonitorAsync(ct).ConfigureAwait(false);
        if (change == PcMonitorChange.None)
        {
            return;
        }

        if (change != PcMonitorChange.NotCovered &&
            _adaptiveQualityController is not null && _activeStreamSession is { } streamSession)
        {
            _adaptiveQualityController.RestoreFps();
            await streamSession.SetTargetQualityAsync(
                _adaptiveQualityController.CurrentProfile.TargetBitrateKbps,
                _adaptiveQualityController.EffectiveFps,
                ct).ConfigureAwait(false);
        }

        await SendAsyncJsonToActiveSocket(new
        {
            type = "pc_monitor",
            state = change switch
            {
                PcMonitorChange.Covered => "covered",
                PcMonitorChange.Restored => "restored",
                _ => "not_covered",
            }
        }).ConfigureAwait(false);
    }

    private async Task<SignalingResponseEnvelope> HandleWebRtcAnswerAsync(
        JsonElement root,
        CancellationToken ct)
    {
        if (!root.TryGetProperty("sdp", out var sdpProp) || sdpProp.ValueKind != JsonValueKind.String)
        {
            return ErrorResponse("MISSING_SDP", "Field 'sdp' is required for webrtc_answer.", shouldClose: false);
        }

        string sdpAnswer = sdpProp.GetString() ?? string.Empty;

        await _sessionSwitchLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_activeStreamSession is null)
            {
                return ErrorResponse("NO_ACTIVE_OFFER", "No active WebRTC offer to answer.", shouldClose: false);
            }

            await _activeStreamSession.ApplyRemoteAnswerAsync(sdpAnswer, ct).ConfigureAwait(false);
            var drained = _iceQueue.MarkRemoteDescriptionSetAndDrain();
            foreach (var candidate in drained)
            {
                await _activeStreamSession.AddRemoteIceCandidateAsync(candidate, ct).ConfigureAwait(false);
            }

            return new SignalingResponseEnvelope
            {
                Type = "answer_ack",
                DrainedIceCandidatesCount = drained.Count,
                State = _sessionManager.CurrentState.ToString()
            };
        }
        finally
        {
            _sessionSwitchLock.Release();
        }
    }

    private async Task<SignalingResponseEnvelope> HandleRemoteIceCandidateAsync(
        JsonElement root,
        CancellationToken ct)
    {
        string candidateStr = root.TryGetProperty("candidate", out var cProp) && cProp.ValueKind == JsonValueKind.String
            ? cProp.GetString() ?? string.Empty
            : string.Empty;
        string? sdpMid = root.TryGetProperty("sdpMid", out var mProp) && mProp.ValueKind == JsonValueKind.String
            ? mProp.GetString()
            : "0";
        int? sdpMLineIndex = root.TryGetProperty("sdpMLineIndex", out var idxProp) && idxProp.TryGetInt32(out int idxVal)
            ? idxVal
            : 0;

        var dto = new IceCandidateDto(candidateStr, sdpMid, sdpMLineIndex);

        if (_iceQueue.EnqueueOrReady(dto, out var immediateCandidate) && immediateCandidate is not null)
        {
            if (_activeStreamSession is not null)
            {
                await _activeStreamSession.AddRemoteIceCandidateAsync(immediateCandidate, ct).ConfigureAwait(false);
            }

            return new SignalingResponseEnvelope
            {
                Type = "ice_ack",
                Queued = false
            };
        }

        return new SignalingResponseEnvelope
        {
            Type = "ice_ack",
            Queued = true
        };
    }

    private async Task<SignalingResponseEnvelope> HandleClientMetricsAsync(
        JsonElement root,
        CancellationToken ct)
    {
        var payload = new ClientMetricsPayload(
            RttMs: root.TryGetProperty("rttMs", out var rtt) && rtt.TryGetDouble(out double rttVal) ? rttVal : null,
            JitterMs: root.TryGetProperty("jitterMs", out var jit) && jit.TryGetDouble(out double jitVal) ? jitVal : null,
            PacketsLost: root.TryGetProperty("packetsLost", out var pl) && pl.TryGetInt64(out long plVal) ? plVal : null,
            PacketsReceived: root.TryGetProperty("packetsReceived", out var pr) && pr.TryGetInt64(out long prVal) ? prVal : null,
            BitrateKbps: root.TryGetProperty("bitrateKbps", out var br) && br.TryGetDouble(out double brVal) ? brVal : null,
            FramesDecoded: root.TryGetProperty("framesDecoded", out var fd) && fd.TryGetInt64(out long fdVal) ? fdVal : null,
            AvgDecodeTimeMs: root.TryGetProperty("avgDecodeTimeMs", out var ad) && ad.TryGetDouble(out double adVal) ? adVal : null,
            RenderedFps: root.TryGetProperty("renderedFps", out var rfps) && rfps.TryGetDouble(out double rfpsVal) ? rfpsVal : null,
            FramesDropped: root.TryGetProperty("framesDropped", out var fdrop) && fdrop.TryGetInt64(out long fdropVal) ? fdropVal : null,
            PresentedFps: root.TryGetProperty("presentedFps", out var pfps) && pfps.ValueKind == JsonValueKind.Number && pfps.TryGetDouble(out double pfpsVal) ? pfpsVal : null,
            PresentationRecoveries: root.TryGetProperty("presentationRecoveries", out var prec) && prec.ValueKind == JsonValueKind.Number && prec.TryGetInt64(out long precVal) ? precVal : null,
            JitterBufferMs: root.TryGetProperty("jitterBufferMs", out var jbuf) && jbuf.ValueKind == JsonValueKind.Number && jbuf.TryGetDouble(out double jbufVal) ? jbufVal : null,
            LatencyMode: root.TryGetProperty("latencyMode", out var lmode) && lmode.ValueKind == JsonValueKind.String && PlayoutLatencyModes.TryParse(lmode.GetString(), out var lmodeVal) ? PlayoutLatencyModes.ToWireName(lmodeVal) : null);

        _metricsCollector.UpdateClientStats(payload);

        if (payload.PresentationRecoveries is long recoveries && recoveries > _lastClientPresentationRecoveries)
        {
            Console.Error.WriteLine($"[cliente] o navegador decodificava mas não exibia o vídeo; reanexado ({recoveries}x nesta sessão)");
        }

        _lastClientPresentationRecoveries = payload.PresentationRecoveries ?? _lastClientPresentationRecoveries;

        if (payload.PacketsLost.HasValue)
        {
            _lastClientPacketsLost = payload.PacketsLost.Value;
        }

        if (payload.FramesDropped.HasValue)
        {
            _lastClientFramesDropped = payload.FramesDropped.Value;
        }

        // A janela do agente fecha aqui (uma por amostra do cliente): o tempo
        // de captura + codificacao entra na avaliacao de carga abaixo.
        string sessionId = _sessionManager.ActiveSessionId ?? "default";
        var snapshot = await _metricsCollector.EmitSnapshotAsync(sessionId, ct).ConfigureAwait(false);

        if (_adaptiveQualityController is not null && _activeStreamSession is not null)
        {
            var sample = new SecondMonitor.Agent.Streaming.ClientMetricsSample(
                RttMs: payload.RttMs ?? 0,
                JitterMs: payload.JitterMs ?? 0,
                PacketsLost: payload.PacketsLost ?? 0,
                PacketsReceived: payload.PacketsReceived ?? 0,
                FramesDecoded: payload.FramesDecoded ?? 0,
                FramesDropped: payload.FramesDropped ?? 0,
                RenderedFps: payload.RenderedFps ?? 0,
                AvgDecodeTimeMs: payload.AvgDecodeTimeMs ?? 0,
                ServerFrameTimeMs: snapshot.CaptureDurationMs + snapshot.EncodeDurationMs,
                // Quadro repetido so codifica; a captura conta nos que mudaram.
                ServerBusyRatio: (((snapshot.ChangedFps ?? snapshot.EncodedFps) * snapshot.CaptureDurationMs) +
                                  (snapshot.EncodedFps * snapshot.EncodeDurationMs)) / 1000.0);

            var eval = _adaptiveQualityController.ProcessMetricsSample(sample);
            if (eval.ProfileChanged || eval.FpsChanged)
            {
                int targetFps = eval.EffectiveFps > 0 ? eval.EffectiveFps : _requestedFps;
                Console.Error.WriteLine($"[quality] {eval.CurrentProfile.Name} @ {targetFps} fps: {eval.Reason}");
                await _activeStreamSession.SetTargetQualityAsync(
                    eval.CurrentProfile.TargetBitrateKbps,
                    targetFps,
                    ct).ConfigureAwait(false);

                await SendAsyncJsonToActiveSocket(new
                {
                    type = "quality_changed",
                    profile = (int)eval.CurrentProfile.Level,
                    profileName = eval.CurrentProfile.Name,
                    targetBitrateKbps = eval.CurrentProfile.TargetBitrateKbps,
                    targetFps = targetFps,
                    reason = eval.Reason
                }).ConfigureAwait(false);
            }
        }

        if (payload.FramesDecoded.HasValue)
        {
            _lastClientFramesDecoded = payload.FramesDecoded.Value;
        }

        return new SignalingResponseEnvelope
        {
            Type = "server_metrics",
            SessionId = sessionId,
            Metrics = snapshot,
            State = _sessionManager.CurrentState.ToString()
        };
    }

    /// <summary>
    /// Troca o atraso de exibicao no meio da sessao ("low" = exibe assim que
    /// decodifica; "stable" = jitter buffer adaptativo do navegador).
    /// </summary>
    private SignalingResponseEnvelope HandleSetLatencyMode(JsonElement root)
    {
        if (!root.TryGetProperty("mode", out var modeProp) ||
            modeProp.ValueKind != JsonValueKind.String ||
            !PlayoutLatencyModes.TryParse(modeProp.GetString(), out var mode))
        {
            return ErrorResponse("INVALID_LATENCY_MODE", "Field 'mode' must be 'low' or 'stable'.", shouldClose: false);
        }

        _latencyMode = mode;
        _activeStreamSession?.SetLatencyMode(mode);
        return new SignalingResponseEnvelope
        {
            Type = "latency_mode",
            LatencyMode = PlayoutLatencyModes.ToWireName(mode)
        };
    }

    private SignalingResponseEnvelope HandleSetAudio(JsonElement root)
    {
        if (!root.TryGetProperty("enabled", out var enabledProp) ||
            (enabledProp.ValueKind != JsonValueKind.True && enabledProp.ValueKind != JsonValueKind.False))
        {
            return ErrorResponse("INVALID_AUDIO_STATE", "Field 'enabled' must be true or false.", shouldClose: false);
        }

        _audioEnabled = enabledProp.GetBoolean();
        _activeStreamSession?.SetAudioEnabled(_audioEnabled);
        return new SignalingResponseEnvelope
        {
            Type = "audio_state",
            AudioEnabled = _audioEnabled
        };
    }

    // Antes, três pedidos em 10 s reiniciavam o ICE. Isso derrubava uma conexão boa
    // sem tocar no decodificador, que é onde está o problema: quando o quadro-chave
    // não resolve, o cliente abre uma transmissão nova, com decodificador novo.
    private SignalingResponseEnvelope HandleRequestKeyFrame()
    {
        _activeStreamSession?.RequestKeyFrame();
        return new SignalingResponseEnvelope { Type = "keyframe_ack", Success = true };
    }

    private async Task<SignalingResponseEnvelope> HandleSessionEndAsync(string sessionToken)
    {
        await _sessionManager.EndSessionAsync(sessionToken).ConfigureAwait(false);
        return new SignalingResponseEnvelope
        {
            Type = "session_ended",
            State = SessionState.Disconnected.ToString(),
            ShouldCloseConnection = true
        };
    }

    private async Task HandlePeerConnectionStateTransitionAsync(long generationId, string state)
    {
        // O fechamento de um stream já trocado chega atrasado: não diz respeito ao
        // que está no ar (cancelaria a recuperação dele ou reiniciaria o ICE à toa).
        if (generationId != _sessionManager.GenerationId)
        {
            return;
        }

        Console.Error.WriteLine($"[session] WebRTC: {state}");
        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
        switch (state)
        {
            case "connected":
                if (_sessionManager.CurrentState == SessionState.Recovering)
                {
                    await _sessionManager.HandleTransportRestoredAsync(generationId, nowUtc).ConfigureAwait(false);
                }
                else
                {
                    await _sessionManager.MarkConnectedAsync(generationId).ConfigureAwait(false);
                }
                break;

            case "disconnected":
                await _sessionManager.HandleTransportDisconnectedAsync(generationId, nowUtc).ConfigureAwait(false);
                break;

            case "failed":
            case "closed":
                await _sessionManager.HandleTransportFailedAsync(generationId, $"WebRTC state changed to {state}").ConfigureAwait(false);
                break;
        }

        if (_iceRestartCoordinator is not null)
        {
            await _iceRestartCoordinator.NotifyConnectionStateChangedAsync(state, CancellationToken.None).ConfigureAwait(false);
        }

        await SendAsyncJsonToActiveSocket(new
        {
            type = "session_state",
            state = _sessionManager.CurrentState.ToString()
        }).ConfigureAwait(false);
    }

    public async Task HandleWebSocketConnectionAsync(HttpContext context, WebSocket webSocket, CancellationToken ct)
    {
        string clientIp = context.Connection.RemoteIpAddress?.ToString() ?? "127.0.0.1";

        byte[] receiveBuffer = new byte[16 * 1024];
        using var ms = new MemoryStream();

        try
        {
            while (webSocket.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                ms.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await webSocket.ReceiveAsync(new ArraySegment<byte>(receiveBuffer), ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        await webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Client closed", CancellationToken.None).ConfigureAwait(false);
                        return;
                    }

                    ms.Write(receiveBuffer, 0, result.Count);
                    if (ms.Length > _options.MaxWebSocketPayloadBytes)
                    {
                        var err = ErrorResponse("PAYLOAD_TOO_LARGE", "Message exceeds maximum payload size.", shouldClose: true);
                        await SendEnvelopeAsync(webSocket, err, ct).ConfigureAwait(false);
                        await webSocket.CloseAsync(WebSocketCloseStatus.MessageTooBig, "Payload too large", CancellationToken.None).ConfigureAwait(false);
                        return;
                    }
                } while (!result.EndOfMessage);

                string rawJson = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                var response = await ProcessMessageForSocketAsync(webSocket, clientIp, rawJson, ct).ConfigureAwait(false);
                await SendEnvelopeAsync(webSocket, response, ct).ConfigureAwait(false);

                if (response.ShouldCloseConnection && webSocket.State == WebSocketState.Open)
                {
                    await webSocket.CloseAsync(WebSocketCloseStatus.PolicyViolation, response.ErrorCode ?? "Closed", CancellationToken.None).ConfigureAwait(false);
                    return;
                }
            }
        }
        finally
        {
            NotifySocketClosed(webSocket);
        }
    }

    private async Task SendEnvelopeAsync(WebSocket socket, SignalingResponseEnvelope envelope, CancellationToken ct)
    {
        if (socket.State != WebSocketState.Open)
        {
            return;
        }

        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(envelope, JsonOptions);
        await _socketSendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (socket.State == WebSocketState.Open)
            {
                await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _socketSendLock.Release();
        }
    }

    private async Task SendAsyncJsonToActiveSocket(object payload)
    {
        var socket = _activeSocket;
        if (socket is null || socket.State != WebSocketState.Open)
        {
            return;
        }

        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        await _socketSendLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (socket.State == WebSocketState.Open)
            {
                await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch
        {
            // Ignore write errors on closing sockets
        }
        finally
        {
            _socketSendLock.Release();
        }
    }

    /// <summary>
    /// Limpeza de um stream específico: se o cliente já retomou e outro stream
    /// está no ar, o atual não é tocado.
    /// </summary>
    private async Task TeardownStreamSessionAsync(IVideoStreamSession? expected)
    {
        await _sessionSwitchLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (expected is null || ReferenceEquals(expected, _activeStreamSession))
            {
                await TeardownStreamSessionInternalAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _sessionSwitchLock.Release();
        }

        // Prazo de recuperação vencido ou acesso revogado: o cliente precisa saber
        // já, para retomar. (Trocada por outro cliente, ele fica sabendo na
        // próxima mensagem que mandar.)
        if (expected is not null && _sessionManager.CurrentState == SessionState.Disconnected)
        {
            await SendAsyncJsonToActiveSocket(new
            {
                type = "session_state",
                state = SessionState.Disconnected.ToString()
            }).ConfigureAwait(false);
        }
    }

    private async Task TeardownStreamSessionInternalAsync()
    {
        _iceRestartCoordinator?.CancelActiveRecovery();
        _adaptiveQualityController?.Reset();
        _iceQueue.Reset();
        var session = _activeStreamSession;
        _activeStreamSession = null;
        if (session is not null)
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static SignalingResponseEnvelope ErrorResponse(string code, string message, bool shouldClose) =>
        new()
        {
            Type = "error",
            ErrorCode = code,
            Message = message,
            ShouldCloseConnection = shouldClose
        };

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        var socket = Interlocked.Exchange(ref _activeSocket, null);
        if (socket is not null && socket.State == WebSocketState.Open)
        {
            try
            {
                using var cts = new CancellationTokenSource(500);
                await socket.CloseAsync(WebSocketCloseStatus.EndpointUnavailable, "Agent shutting down", cts.Token).ConfigureAwait(false);
            }
            catch
            {
                // Ignore socket close errors during shutdown
            }
        }

        await TeardownStreamSessionAsync(expected: null).ConfigureAwait(false);
        _sessionSwitchLock.Dispose();
        _socketSendLock.Dispose();
    }
}
