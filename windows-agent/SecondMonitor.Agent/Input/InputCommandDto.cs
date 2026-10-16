using System.Text.Json.Serialization;

namespace SecondMonitor.Agent.Input;

public sealed record InputCommandDto
{
    [JsonPropertyName("type")]
    public string Type { get; init; } = "input_command";

    [JsonPropertyName("sessionToken")]
    public string? SessionToken { get; init; }

    [JsonPropertyName("seq")]
    public long Seq { get; init; }

    [JsonPropertyName("clientTimestampMs")]
    public long? ClientTimestampMs { get; init; }

    [JsonPropertyName("action")]
    public string Action { get; init; } = string.Empty;

    [JsonPropertyName("normX")]
    public double? NormX { get; init; }

    [JsonPropertyName("normY")]
    public double? NormY { get; init; }

    [JsonPropertyName("button")]
    public string? Button { get; init; }

    [JsonPropertyName("deltaX")]
    public int? DeltaX { get; init; }

    [JsonPropertyName("deltaY")]
    public int? DeltaY { get; init; }

    [JsonPropertyName("code")]
    public string? Code { get; init; }
}

public readonly record struct InputCommandResult(
    bool Accepted,
    string StatusCode,
    double ProcessDurationMs,
    long? EchoClientTimestampMs);
