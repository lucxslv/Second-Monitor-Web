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

    private readonly object _syncLock = new();
    private ClientMetricsSample? _lastSample;
    private int _consecutiveCleanWindows;
    private DateTimeOffset _lastProfileChangeUtc = DateTimeOffset.MinValue;
    private int _recentChangeCount;
    private DateTimeOffset _changeWindowStartUtc = DateTimeOffset.MinValue;

    // Estabilizadores anti-oscilação (ping-pong)
    private static readonly TimeSpan MinimumTimeBetweenChanges = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ChangeCooldownWindow = TimeSpan.FromSeconds(30);
    private static readonly int MaxChangesPerCooldownWindow = 2;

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
            _lastProfileChangeUtc = DateTimeOffset.MinValue;
            _recentChangeCount = 0;
            _changeWindowStartUtc = DateTimeOffset.MinValue;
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

                        // --- GUARD: Cooldown anti-oscilação ---
                        DateTimeOffset now = DateTimeOffset.UtcNow;
                        if (now - _lastProfileChangeUtc < MinimumTimeBetweenChanges)
                        {
                            return new QualityEvaluationResult(
                                PreviousProfile: previousProfile,
                                CurrentProfile: previousProfile,
                                ProfileChanged: false,
                                Reason: $"Aguardando cooldown ({MinimumTimeBetweenChanges.TotalSeconds:F0}s) após última mudança de perfil.");
                        }

                        // Janela deslizante de mudanças recentes
                        if (now - _changeWindowStartUtc < ChangeCooldownWindow)
                        {
                            if (_recentChangeCount >= MaxChangesPerCooldownWindow)
                            {
                                return new QualityEvaluationResult(
                                    PreviousProfile: previousProfile,
                                    CurrentProfile: previousProfile,
                                    ProfileChanged: false,
                                    Reason: $"Limite de {MaxChangesPerCooldownWindow} mudanças em {ChangeCooldownWindow.TotalSeconds:F0}s atingido — aguardando estabilização.");
                            }
                        }
                        else
                        {
                            // Janela expirou: reseta contador
                            _recentChangeCount = 0;
                            _changeWindowStartUtc = now;
                        }

                        // Degradação Imediata (com histerese: precisa de condição mais severa para descer)
                        // Jitter WiFi doméstico varia 30-100ms naturalmente — só degrada se for SEVERO.
                        bool isDegraded = lossRatio > 0.05 ||              // 5% perda (era 4%)
                                          sample.RttMs > 200.0 ||
                                          (sample.JitterMs > 180.0 && sample.RttMs > 100.0) ||  // era 150/80
                                          sample.JitterMs > 300.0;         // era 250

            if (isDegraded)
            {
                _consecutiveCleanWindows = 0;

                if (CurrentProfile.Level > MinAllowedProfile)
                {
                    var nextLevel = (QualityProfileLevel)((int)CurrentProfile.Level - 1);
                    CurrentProfile = Profiles[nextLevel];

                    string reason = $"Degradação de rede (Perda: {lossRatio:P1}, RTT: {sample.RttMs:F0}ms, Jitter: {sample.JitterMs:F0}ms).";
                    result = new QualityEvaluationResult(
                        PreviousProfile: previousProfile,
                        CurrentProfile: CurrentProfile,
                        ProfileChanged: true,
                        Reason: reason);

                    RegisterChange(now);
                    handlerToInvoke = OnQualityProfileChanged;
                    goto InvokeAndReturn;
                }

                return new QualityEvaluationResult(
                    PreviousProfile: previousProfile,
                    CurrentProfile: previousProfile,
                    ProfileChanged: false,
                    Reason: "Rede degradada mas já no nível mínimo configurado.");
            }

            // Promoção Progressiva (com histerese MAIOR para subir: 4 janelas, thresholds mais rigorosos)
            // Subir precisa de rede VERDADEIRAMENTE limpa — perda 0%, RTT < 60, Jitter < 50
            if (lossRatio == 0.0 && sample.RttMs < 60.0 && sample.JitterMs < 50.0)
            {
                _consecutiveCleanWindows++;

                if (_consecutiveCleanWindows >= 4)  // era 3
                {
                    _consecutiveCleanWindows = 0;

                    if (CurrentProfile.Level < MaxAllowedProfile)
                    {
                        var nextLevel = (QualityProfileLevel)((int)CurrentProfile.Level + 1);
                        CurrentProfile = Profiles[nextLevel];

                        string reason = $"Rede estável por 4 janelas consecutivas (0% perda, RTT < 60ms, Jitter < 50ms). Promovendo qualidade.";
                        result = new QualityEvaluationResult(
                            PreviousProfile: previousProfile,
                            CurrentProfile: CurrentProfile,
                            ProfileChanged: true,
                            Reason: reason);

                        RegisterChange(now);
                        handlerToInvoke = OnQualityProfileChanged;
                        goto InvokeAndReturn;
                    }
                }

                return new QualityEvaluationResult(
                    PreviousProfile: previousProfile,
                    CurrentProfile: previousProfile,
                    ProfileChanged: false,
                    Reason: $"Rede estável ({_consecutiveCleanWindows}/4 confirmações).");
            }

            // Rede intermediária: zera acumulador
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

    private void RegisterChange(DateTimeOffset now)
    {
        _lastProfileChangeUtc = now;
        _recentChangeCount++;
        if (_changeWindowStartUtc == DateTimeOffset.MinValue)
        {
            _changeWindowStartUtc = now;
        }
    }
}
