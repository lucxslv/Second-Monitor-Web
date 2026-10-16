namespace SecondMonitor.Agent.Streaming;

public enum QualityProfileLevel
{
    Constrained = 0, // P0: 1000 kbps, 20 fps, 720p/540p
    Low = 1,         // P1: 2000 kbps, 25 fps, 720p
    Balanced = 2,    // P2: 3500 kbps, 30 fps, 720p (Padrão inicial)
    High = 3,        // P3: 6000 kbps, 30 fps, 1080p
    Ultra = 4        // P4: 10000 kbps, 60 fps, 1080p
}

public sealed record QualityProfile(
    QualityProfileLevel Level,
    string Name,
    int TargetBitrateKbps,
    int TargetFps,
    int TargetWidth,
    int TargetHeight);

public sealed record ClientMetricsSample(
    double RttMs,
    double JitterMs,
    long PacketsLost,
    long PacketsReceived,
    long FramesDecoded,
    long FramesDropped,
    double RenderedFps,
    double AvgDecodeTimeMs);

public sealed record QualityEvaluationResult(
    QualityProfile PreviousProfile,
    QualityProfile CurrentProfile,
    bool ProfileChanged,
    string Reason);
