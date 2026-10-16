namespace SecondMonitor.Agent.Streaming;

public interface IAdaptiveQualityController
{
    QualityProfile CurrentProfile { get; }
    QualityProfileLevel MaxAllowedProfile { get; set; }
    QualityProfileLevel MinAllowedProfile { get; set; }

    event Action<QualityEvaluationResult>? OnQualityProfileChanged;

    QualityEvaluationResult ProcessMetricsSample(ClientMetricsSample sample);
    void Reset(QualityProfileLevel initialLevel = QualityProfileLevel.Balanced);
}
