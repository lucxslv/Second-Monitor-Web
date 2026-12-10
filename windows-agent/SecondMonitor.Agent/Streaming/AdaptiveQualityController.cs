namespace SecondMonitor.Agent.Streaming;

public sealed class AdaptiveQualityController : IAdaptiveQualityController
{
    private static readonly IReadOnlyDictionary<QualityProfileLevel, QualityProfile> Profiles =
        new Dictionary<QualityProfileLevel, QualityProfile>
        {
            [QualityProfileLevel.Constrained] = new(QualityProfileLevel.Constrained, "Constrained", 3500, 25, 960, 540),
            [QualityProfileLevel.Low] = new(QualityProfileLevel.Low, "Low", 5000, 30, 1280, 720),
            [QualityProfileLevel.Balanced] = new(QualityProfileLevel.Balanced, "Balanced", 7500, 30, 1280, 720),
            [QualityProfileLevel.High] = new(QualityProfileLevel.High, "High", 10000, 60, 1920, 1080),
            [QualityProfileLevel.Ultra] = new(QualityProfileLevel.Ultra, "Ultra", 14000, 60, 1920, 1080),
        };

    // Teto com espera crescente. O Wi-Fi do Chromebook "some" ~0,5-1 s a cada
    // ~20 s (medido em todas as sessoes longas). Com bitrate alto o roteador
    // descarta a rajada acumulada; com histerese fixa de 3 janelas a qualidade
    // voltava ao maximo logo antes do apagao seguinte e a perda se repetia.
    // Agora o nivel que perdeu pacotes fica bloqueado por uma espera que dobra a
    // cada nova falha (15 s, 30 s, ... 5 min) e a qualidade assenta no nivel
    // mais alto que o link aguenta, retestando o de cima de tempos em tempos.
    public const int CleanWindowsToStepUp = 3;
    public const int BaseCeilingHoldWindows = 15;
    public const int MaxCeilingHoldWindows = 300;
    private const int WindowsToForgetFailures = 600;

    private readonly object _syncLock = new();
    private ClientMetricsSample? _lastSample;
    private int _consecutiveCleanWindows;
    private QualityProfileLevel? _ceiling;
    private int _ceilingHoldWindows;
    private int _windowsSinceStepDown;

    public QualityProfile CurrentProfile { get; private set; } = Profiles[QualityProfileLevel.Balanced];
    public QualityProfileLevel MaxAllowedProfile { get; set; } = QualityProfileLevel.Ultra;
    public QualityProfileLevel MinAllowedProfile { get; set; } = QualityProfileLevel.Constrained;

    public event Action<QualityEvaluationResult>? OnQualityProfileChanged;

    public void Reset(QualityProfileLevel initialLevel = QualityProfileLevel.Balanced)
    {
        lock (_syncLock)
        {
            QualityProfileLevel clamped = (QualityProfileLevel)Math.Clamp(
                (int)initialLevel,
                (int)MinAllowedProfile,
                (int)MaxAllowedProfile);

            CurrentProfile = Profiles[clamped];
            _lastSample = null;
            _consecutiveCleanWindows = 0;
            _ceiling = null;
            _ceilingHoldWindows = 0;
            _windowsSinceStepDown = 0;
        }
    }

    public QualityEvaluationResult ProcessMetricsSample(ClientMetricsSample sample)
    {
        ArgumentNullException.ThrowIfNull(sample);

        QualityEvaluationResult result;
        Action<QualityEvaluationResult>? handlerToInvoke = null;

        lock (_syncLock)
        {
            QualityProfile previousProfile = CurrentProfile;

            if (_lastSample is null)
            {
                _lastSample = sample;
                return new QualityEvaluationResult(
                    PreviousProfile: previousProfile,
                    CurrentProfile: previousProfile,
                    ProfileChanged: false,
                    Reason: "Amostra inicial registrada.");
            }

            long deltaLost = Math.Max(0, sample.PacketsLost - _lastSample.PacketsLost);
            long deltaReceived = Math.Max(0, sample.PacketsReceived - _lastSample.PacketsReceived);
            long totalPackets = deltaReceived + deltaLost;
            double lossRatio = totalPackets > 0 ? (double)deltaLost / totalPackets : 0.0;
            _lastSample = sample;

            _windowsSinceStepDown++;
            if (_windowsSinceStepDown >= WindowsToForgetFailures)
            {
                _ceilingHoldWindows = 0; // 10 min sem falha: rede mudou, recomeca do zero
            }

            // Degradação Imediata (Multiplicative Step Down)
            // Jitter em Wi-Fi doméstico varia entre 30-100ms naturalmente devido a rajadas de quadros VP8;
            // só degradar por jitter se for severo (> 150ms com RTT elevado) ou perda de pacotes real (> 4%).
            bool isDegraded = lossRatio > 0.04 ||
                              sample.RttMs > 200.0 ||
                              (sample.JitterMs > 150.0 && sample.RttMs > 80.0) ||
                              sample.JitterMs > 250.0;

            if (isDegraded)
            {
                _consecutiveCleanWindows = 0;

                if (CurrentProfile.Level > MinAllowedProfile)
                {
                    var nextLevel = (QualityProfileLevel)((int)CurrentProfile.Level - 1);
                    CurrentProfile = Profiles[nextLevel];
                    _ceiling = nextLevel;
                    _ceilingHoldWindows = _ceilingHoldWindows == 0
                        ? BaseCeilingHoldWindows
                        : Math.Min(_ceilingHoldWindows * 2, MaxCeilingHoldWindows);
                    _windowsSinceStepDown = 0;

                    string reason = $"Degradação de rede detectada (Perda: {lossRatio:P1}, RTT: {sample.RttMs:F0}ms, Jitter: {sample.JitterMs:F0}ms).";
                    result = new QualityEvaluationResult(
                        PreviousProfile: previousProfile,
                        CurrentProfile: CurrentProfile,
                        ProfileChanged: true,
                        Reason: reason);

                    handlerToInvoke = OnQualityProfileChanged;
                    goto InvokeAndReturn;
                }

                return new QualityEvaluationResult(
                    PreviousProfile: previousProfile,
                    CurrentProfile: previousProfile,
                    ProfileChanged: false,
                    Reason: "Rede degradada mas já no nível mínimo configurado.");
            }

            // Promoção Progressiva (Additive Step Up com Histerese de 3 janelas limpas)
            if (lossRatio == 0.0 && sample.RttMs < 80.0 && sample.JitterMs < 80.0)
            {
                _consecutiveCleanWindows++;

                if (_consecutiveCleanWindows >= CleanWindowsToStepUp && CurrentProfile.Level < MaxAllowedProfile)
                {
                    var nextLevel = (QualityProfileLevel)((int)CurrentProfile.Level + 1);
                    if (_ceiling is { } ceiling && nextLevel > ceiling && _windowsSinceStepDown < _ceilingHoldWindows)
                    {
                        // Contador limpo preservado: sobe assim que a espera acabar.
                        return new QualityEvaluationResult(
                            PreviousProfile: previousProfile,
                            CurrentProfile: previousProfile,
                            ProfileChanged: false,
                            Reason: $"Rede estável, mas {nextLevel} perdeu pacotes há {_windowsSinceStepDown}s; novo teste em {_ceilingHoldWindows - _windowsSinceStepDown}s.");
                    }

                    _consecutiveCleanWindows = 0;
                    _ceiling = null; // teste acima do teto: se falhar de novo, a espera dobra
                    CurrentProfile = Profiles[nextLevel];

                    result = new QualityEvaluationResult(
                        PreviousProfile: previousProfile,
                        CurrentProfile: CurrentProfile,
                        ProfileChanged: true,
                        Reason: $"Rede estável por {CleanWindowsToStepUp} janelas consecutivas (0% perda, RTT: {sample.RttMs:F0}ms). Promovendo qualidade.");

                    handlerToInvoke = OnQualityProfileChanged;
                    goto InvokeAndReturn;
                }

                return new QualityEvaluationResult(
                    PreviousProfile: previousProfile,
                    CurrentProfile: previousProfile,
                    ProfileChanged: false,
                    Reason: $"Rede estável ({Math.Min(_consecutiveCleanWindows, CleanWindowsToStepUp)}/{CleanWindowsToStepUp} confirmações).");
            }

            // Rede intermediária/medíocre: zera acumulador de subida para prevenir oscilação (ping-pong)
            _consecutiveCleanWindows = 0;
            return new QualityEvaluationResult(
                PreviousProfile: previousProfile,
                CurrentProfile: previousProfile,
                ProfileChanged: false,
                Reason: "Condições de rede moderadas sem gatilho de alteração.");

        InvokeAndReturn:;
        }

        handlerToInvoke?.Invoke(result);
        return result;
    }
}
