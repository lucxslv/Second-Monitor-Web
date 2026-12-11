using System.Text.Json.Serialization;

namespace SecondMonitor.Agent.Networking;

public sealed record IceCandidateDto(
    [property: JsonPropertyName("candidate")] string Candidate,
    [property: JsonPropertyName("sdpMid")] string? SdpMid,
    [property: JsonPropertyName("sdpMLineIndex")] int? SdpMLineIndex);

public sealed record IceServerDto(
    [property: JsonPropertyName("urls")] IReadOnlyList<string> Urls,
    [property: JsonPropertyName("username")] string? Username = null,
    [property: JsonPropertyName("credential")] string? Credential = null);

public sealed record DisplayDto(
    [property: JsonPropertyName("index")] int Index,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("width")] int Width,
    [property: JsonPropertyName("height")] int Height,
    [property: JsonPropertyName("isPrimary")] bool IsPrimary);

public sealed record ClientMetricsPayload(
    [property: JsonPropertyName("rttMs")] double? RttMs,
    [property: JsonPropertyName("jitterMs")] double? JitterMs,
    [property: JsonPropertyName("packetsLost")] long? PacketsLost,
    [property: JsonPropertyName("packetsReceived")] long? PacketsReceived = null,
    [property: JsonPropertyName("bitrateKbps")] double? BitrateKbps = null,
    [property: JsonPropertyName("framesDecoded")] long? FramesDecoded = null,
    [property: JsonPropertyName("avgDecodeTimeMs")] double? AvgDecodeTimeMs = null,
    [property: JsonPropertyName("renderedFps")] double? RenderedFps = null,
    [property: JsonPropertyName("framesDropped")] long? FramesDropped = null,
    // Quadros que o <video> do cliente PINTOU por segundo (requestVideoFrameCallback);
    // renderedFps é o que o decoder entrega, e a tela podia parar com ele a 60.
    [property: JsonPropertyName("presentedFps")] double? PresentedFps = null,
    [property: JsonPropertyName("presentationRecoveries")] long? PresentationRecoveries = null);
