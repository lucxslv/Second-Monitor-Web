namespace SecondMonitor.Agent.Streaming;

public interface IAdaptiveQualityController
{
    QualityProfile CurrentProfile { get; }
    QualityProfileLevel MaxAllowedProfile { get; set; }
    QualityProfileLevel MinAllowedProfile { get; set; }
    int EffectiveFps { get; }

    event Action<QualityEvaluationResult>? OnQualityProfileChanged;

    QualityEvaluationResult ProcessMetricsSample(ClientMetricsSample sample);
    void Reset(QualityProfileLevel initialLevel = QualityProfileLevel.Balanced, int requestedFps = 60);

    /// <summary>O motivo da lentidão acabou (outro monitor assumiu): volta já ao fps pedido.</summary>
    void RestoreFps();
}
