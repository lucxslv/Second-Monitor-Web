namespace SecondMonitor.Agent.Session;

public sealed record AuthResult(
    bool Success,
    string? SessionId,
    string? SessionToken,
    DateTimeOffset? ExpiresAtUtc,
    string? ErrorCode,
    string? ErrorMessage,
    TimeSpan RetryAfter);

public sealed record NegotiationLease(
    string SessionId,
    long GenerationId,
    int DisplayIndex,
    int Width,
    int Height,
    int Fps);

public sealed class SessionContext
{
    public required string SessionId { get; init; }
    public required string SessionToken { get; init; }
    public required string ClientIp { get; init; }
    public required string ClientName { get; init; }
    public required DateTimeOffset CreatedAtUtc { get; init; }
    public required DateTimeOffset ExpiresAtUtc { get; set; }
    public DateTimeOffset?DisconnectedSinceUtc { get; set; }
    public int DisplayIndex { get; set; }
    public int Width { get; set; } = 1280;
    public int Height { get; set; } = 720;
    public int Fps { get; set; } = 30;
}
