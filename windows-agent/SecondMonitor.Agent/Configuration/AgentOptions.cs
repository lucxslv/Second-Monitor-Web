namespace SecondMonitor.Agent.Configuration;

public sealed class IceServerOption
{
    public List<string> Urls { get; set; } = new();
    public string? Username { get; set; }
    public string? Credential { get; set; }
}

public sealed class AgentOptions
{
    public const string SectionName = "Agent";

    public int HttpPort { get; set; } = 5000;
    public string? TlsCertificatePath { get; set; }
    public string? TlsCertificatePassword { get; set; }
    public int DefaultWidth { get; set; } = 1280;
    public int DefaultHeight { get; set; } = 720;
    public int DefaultFps { get; set; } = 30;
    public int PinExpirationMinutes { get; set; } = 5;
    public int SessionTokenExpirationHours { get; set; } = 8;
    public int DisconnectGracePeriodSeconds { get; set; } = 8;
    public int OrphanSessionTimeoutSeconds { get; set; } = 15;
    public int MaxWebSocketPayloadBytes { get; set; } = 65536;
    public string IceTransportPolicy { get; set; } = "all";
    public List<IceServerOption> IceServers { get; set; } = new()
    {
        new IceServerOption
        {
            Urls = new List<string> { "stun:stun.l.google.com:19302" }
        }
    };
    public string? TurnSharedSecret { get; set; }
    public int TurnCredentialTtlSeconds { get; set; } = 3600;
    public List<string> AllowedOrigins { get; set; } = new();
    public string MetricsLogDirectory { get; set; } = "logs";
    public int MaxInputCommandsPerSecond { get; set; } = 250;
    public int InputIdleReleaseSeconds { get; set; } = 10;
    public bool EnableVirtualDisplay { get; set; } = true;
    public string DefaultVirtualDisplayPlacement { get; set; } = "Right";
    public int VirtualDisplayWatchdogIntervalMs { get; set; } = 500;
}
