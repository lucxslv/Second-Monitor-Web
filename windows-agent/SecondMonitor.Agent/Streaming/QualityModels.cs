namespace SecondMonitor.Agent.Streaming;

// Valores em AdaptiveQualityController.Profiles. O perfil controla o
// BITRATE; o fps segue a carga (EffectiveFps) e a resolucao fica fixa na
// sessao (o libvpx nao aceita mudar de tamanho no meio do stream).
public enum QualityProfileLevel
{
    Constrained = 0, // P0: 3500 kbps
    Low = 1,         // P1: 5000 kbps
    Balanced = 2,    // P2: 7500 kbps
    High = 3,        // P3: 10000 kbps
    Ultra = 4        // P4: 14000 kbps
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
    double AvgDecodeTimeMs,
    // Captura + codificacao media por quadro no agente na mesma janela (0 = sem dado).
    double ServerFrameTimeMs = 0,
    // Fracao da janela em que o loop esteve capturando ou codificando (1 = sem folga).
    double ServerBusyRatio = 1);

public sealed record QualityEvaluationResult(
    QualityProfile PreviousProfile,
    QualityProfile CurrentProfile,
    bool ProfileChanged,
    string Reason,
    // Teto de fps por carga (decoder do cliente, captura + codificacao no PC).
    int EffectiveFps = 0,
    bool FpsChanged = false);
