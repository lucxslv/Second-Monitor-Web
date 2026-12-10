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

    // Anti-oscilacao. Tudo contado em janelas de metricas (o cliente manda ~1
    // por segundo), nao em relogio de parede: comportamento deterministico.
    //
    // 1. Histerese de limiares: descer pede perda > 5% (ou RTT/jitter severos);
    //    subir pede rede limpa de verdade (0% perda, RTT < 60 ms, jitter < 50 ms)
    //    por 4 janelas seguidas e pelo menos 10 janelas desde a ultima mudanca.
    // 2. Teto com espera crescente. O Wi-Fi do Chromebook "some" ~0,5-1 s a cada
    //    ~20 s (medido em todas as sessoes longas). Com bitrate alto o roteador
    //    descarta a rajada acumulada; com histerese fixa a qualidade voltava ao
    //    maximo logo antes do apagao seguinte e a perda se repetia (o ping-pong
    //    10000<->7500). O nivel que perdeu pacotes fica bloqueado por uma espera
    //    que dobra a cada nova falha (15 s, 30 s, ... 5 min): a qualidade assenta
    //    no nivel mais alto que o link aguenta e retesta o de cima de tempos em tempos.
    // 3. Descer e imediato, inclusive logo depois de subir (o nivel novo falhando
    //    e o caso mais urgente). So depois de uma DESCIDA espera 3 janelas antes
    //    de descer de novo: a mesma rajada costuma aparecer em 2 janelas seguidas
    //    e um unico apagao nao deve derrubar 2 niveis.
    public const int CleanWindowsToStepUp = 4;
    public const int MinWindowsBetweenChangeAndStepUp = 10;
    public const int WindowsBetweenStepDowns = 3;
    public const int BaseCeilingHoldWindows = 15;
    public const int MaxCeilingHoldWindows = 300;
    private const int WindowsToForgetFailures = 600;

    private readonly object _syncLock = new();
    private ClientMetricsSample? _lastSample;
    private int _consecutiveCleanWindows;
    private QualityProfileLevel? _ceiling;
    private int _ceilingHoldWindows;
    private int _windowsSinceStepDown;
    private int _stepUpCooldownWindows;
    private int _stepDownCooldownWindows;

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
            _stepUpCooldownWindows = 0;
            _stepDownCooldownWindows = 0;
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

            if (_stepUpCooldownWindows > 0) _stepUpCooldownWindows--;
            if (_stepDownCooldownWindows > 0) _stepDownCooldownWindows--;
            if (_windowsSinceStepDown < WindowsToForgetFailures)
            {
                _windowsSinceStepDown++;
            }
            else
            {
                _ceilingHoldWindows = 0; // 10 min sem falha: rede mudou, recomeca do zero
            }

            // Jitter em Wi-Fi domestico varia 30-100 ms naturalmente (rajadas de
            // quadros VP8): so degrada por jitter se for severo.
            bool isDegraded = lossRatio > 0.05 ||
                              sample.RttMs > 200.0 ||
                              (sample.JitterMs > 180.0 && sample.RttMs > 100.0) ||
                              sample.JitterMs > 300.0;

            if (isDegraded)
            {
                _consecutiveCleanWindows = 0;

                if (_stepDownCooldownWindows > 0)
                {
                    return new QualityEvaluationResult(
                        PreviousProfile: previousProfile,
                        CurrentProfile: previousProfile,
                        ProfileChanged: false,
                        Reason: "Rede degradada logo após uma redução; aguardando o efeito dela antes de reduzir de novo.");
                }

                if (CurrentProfile.Level > MinAllowedProfile)
                {
                    var nextLevel = (QualityProfileLevel)((int)CurrentProfile.Level - 1);
                    CurrentProfile = Profiles[nextLevel];
                    _ceiling = nextLevel;
                    _ceilingHoldWindows = _ceilingHoldWindows == 0
                        ? BaseCeilingHoldWindows
                        : Math.Min(_ceilingHoldWindows * 2, MaxCeilingHoldWindows);
                    _windowsSinceStepDown = 0;
                    _stepDownCooldownWindows = WindowsBetweenStepDowns;
                    _stepUpCooldownWindows = MinWindowsBetweenChangeAndStepUp;

                    result = new QualityEvaluationResult(
                        PreviousProfile: previousProfile,
                        CurrentProfile: CurrentProfile,
                        ProfileChanged: true,
                        Reason: $"Degradação de rede (Perda: {lossRatio:P1}, RTT: {sample.RttMs:F0}ms, Jitter: {sample.JitterMs:F0}ms).");

                    handlerToInvoke = OnQualityProfileChanged;
                    goto InvokeAndReturn;
                }

                return new QualityEvaluationResult(
                    PreviousProfile: previousProfile,
                    CurrentProfile: previousProfile,
                    ProfileChanged: false,
                    Reason: "Rede degradada mas já no nível mínimo configurado.");
            }

            // Subir pede rede limpa de verdade: 0% perda, RTT < 60 ms, jitter < 50 ms.
            if (lossRatio == 0.0 && sample.RttMs < 60.0 && sample.JitterMs < 50.0)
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

                    if (_stepUpCooldownWindows > 0)
                    {
                        return new QualityEvaluationResult(
                            PreviousProfile: previousProfile,
                            CurrentProfile: previousProfile,
                            ProfileChanged: false,
                            Reason: $"Rede estável; próxima promoção em {_stepUpCooldownWindows}s (intervalo mínimo entre mudanças).");
                    }

                    _consecutiveCleanWindows = 0;
                    _ceiling = null; // teste acima do teto: se falhar de novo, a espera dobra
                    _stepUpCooldownWindows = MinWindowsBetweenChangeAndStepUp;
                    CurrentProfile = Profiles[nextLevel];

                    result = new QualityEvaluationResult(
                        PreviousProfile: previousProfile,
                        CurrentProfile: CurrentProfile,
                        ProfileChanged: true,
                        Reason: $"Rede estável por {CleanWindowsToStepUp} janelas consecutivas (0% perda, RTT < 60ms, Jitter < 50ms). Promovendo qualidade.");

                    handlerToInvoke = OnQualityProfileChanged;
                    goto InvokeAndReturn;
                }

                return new QualityEvaluationResult(
                    PreviousProfile: previousProfile,
                    CurrentProfile: previousProfile,
                    ProfileChanged: false,
                    Reason: $"Rede estável ({Math.Min(_consecutiveCleanWindows, CleanWindowsToStepUp)}/{CleanWindowsToStepUp} confirmações).");
            }

            // Rede intermediária: zera acumulador para prevenir oscilação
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
