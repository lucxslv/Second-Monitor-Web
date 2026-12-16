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

    // Teto de fps por CARGA, separado do perfil de rede. Menos quadros por
    // segundo nao alivia a rede (o que pesa nela e o bitrate, que o perfil ja
    // controla) e so tiraria fluidez; ja um decoder no cliente ou a captura +
    // codificacao no PC que nao dao conta do fps pedido melhoram com menos
    // quadros. Desce um degrau apos OverloadWindowsToLowerFps janelas seguidas
    // de decoder sobrecarregado; volta com RelaxedWindowsToRaiseFps janelas
    // folgadas no fps de cima.
    public static readonly IReadOnlyList<int> FpsSteps = [60, 45, 30, 20];
    public const int OverloadWindowsToLowerFps = 3;
    public const int RelaxedWindowsToRaiseFps = 15;
    // O PC é outro caso. Captura e codificação rodam em série e pegam sempre a
    // imagem mais nova: um PC lento entrega menos quadros, com teto ou sem, mas
    // não acumula atraso como a fila de um decoder. O teto serve para aliviar
    // uma carga que DURA. Medido com uma GPU fraca: 3-4 s de captura lenta
    // (religar a TV, por exemplo) prendiam o teto em 30-45 fps, uma das vezes
    // por mais de 7 min, com 13 ms por quadro no PC (60 fps pedem até 16,7).
    public const int ServerOverloadWindowsToLowerFps = 10;
    // Só vale um degrau perto do que o PC já entrega (tira no máximo 10%). Entre
    // degraus, o teto só tiraria fluidez: 28 ms por quadro são 36 fps, e o teto
    // ia a 30 e ficava lá depois de o PC voltar a fazer 40-48 (medido).
    private const double MinServerStepFill = 0.9;
    // Sem fila para esvaziar, a volta pode ser rápida: um terço das janelas do
    // decoder. Com 15, o fim da carga ainda custava 14 s a 30 fps (medido).
    public const int ServerRaiseSpeedup = 3;
    // Subida que não se sustenta (sobrecarga logo depois dela): a próxima
    // tentativa espera o dobro de janelas, até MaxRelaxedWindowsToRaiseFps.
    // Uma subida que dura RaiseHoldWindows janelas volta a espera ao normal.
    // Sem isso, um decoder cuja fila cresce com o fps faria o teto subir e
    // descer a cada ~18 s (tranco visível).
    public const int MaxRelaxedWindowsToRaiseFps = 240;
    public const int RaiseHoldWindows = 60;
    // Decoder sobrecarregado: o tempo medio por quadro passa do intervalo
    // com folga (decoder de hardware em pipeline mede a fila junto, entao o
    // limite e 1,5x) ou mais de 10% dos quadros sao descartados.
    private const double DecodeOverloadFactor = 1.5;
    private const double DroppedOverloadRatio = 0.10;
    private const int MinFramesForDropRatio = 20;
    // PC sobrecarregado: captura + codificacao por quadro passam do intervalo
    // com folga. Um pouco acima dele (17-19 ms a 60 fps) o loop ainda entrega
    // 52-58 fps, e um teto de 45 só tiraria fluidez.
    private const double ServerOverloadFactor = 1.2;
    // ...e o loop passa a maior parte do tempo trabalhando. Com a tela quase
    // parada a GPU reduz o clock e cada cópia sai lenta (medido: 13 ms com 2
    // quadros por segundo, 2 ms com 40): tempo alto sem carga não é sobrecarga,
    // e o teto baixava logo antes de um vídeo ou de uma rolagem começar.
    private const double ServerBusyRatio = 0.7;
    // Folga para subir: o fps de cima precisa caber com 20% de sobra no mesmo
    // critério que o derrubaria (PC a 60 fps: menos de 16 ms; cai acima de 20).
    // Antes a regra pedia metade do intervalo: captura + codificação de 1080p
    // levam 8-16 ms, e depois de descer o fps quase nunca voltava.
    private const double RelaxedMargin = 0.8;

    private readonly object _syncLock = new();
    private ClientMetricsSample? _lastSample;
    private int _raiseAfterWindows = RelaxedWindowsToRaiseFps;
    private int _windowsSinceRaise = -1; // -1 = nenhuma subida a confirmar
    private int _consecutiveCleanWindows;
    private QualityProfileLevel? _ceiling;
    private int _ceilingHoldWindows;
    private int _windowsSinceStepDown;
    private int _stepUpCooldownWindows;
    private int _stepDownCooldownWindows;
    private int _requestedFps = 60;
    private int _decoderOverloadedWindows;
    private int _serverOverloadedWindows;
    private double _serverOverloadSumMs;
    private int _relaxedWindows;
    private bool _loweredByServer;

    public QualityProfile CurrentProfile { get; private set; } = Profiles[QualityProfileLevel.Balanced];
    public QualityProfileLevel MaxAllowedProfile { get; set; } = QualityProfileLevel.Ultra;
    public QualityProfileLevel MinAllowedProfile { get; set; } = QualityProfileLevel.Constrained;

    /// <summary>Fps que o loop de encode deve usar: o pedido, ou menos sob carga.</summary>
    public int EffectiveFps { get; private set; } = 60;

    public event Action<QualityEvaluationResult>? OnQualityProfileChanged;

    public void Reset(QualityProfileLevel initialLevel = QualityProfileLevel.Balanced, int requestedFps = 60)
    {
        lock (_syncLock)
        {
            _requestedFps = Math.Clamp(requestedFps, 10, 60);
            RestoreFps();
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

    public void RestoreFps()
    {
        lock (_syncLock)
        {
            EffectiveFps = _requestedFps;
            ClearLoadCountsLocked();
            _raiseAfterWindows = RelaxedWindowsToRaiseFps;
            _windowsSinceRaise = -1;
        }
    }

    public QualityEvaluationResult ProcessMetricsSample(ClientMetricsSample sample)
    {
        ArgumentNullException.ThrowIfNull(sample);

        QualityEvaluationResult result;
        Action<QualityEvaluationResult>? handlerToInvoke = null;

        lock (_syncLock)
        {
            ClientMetricsSample? previousSample = _lastSample;
            result = EvaluateNetworkLocked(sample);
            if (result.ProfileChanged)
            {
                handlerToInvoke = OnQualityProfileChanged;
            }

            int previousFps = EffectiveFps;
            string? fpsReason = previousSample is null ? null : EvaluateLoadLocked(sample, previousSample);
            bool fpsChanged = EffectiveFps != previousFps;
            result = result with
            {
                EffectiveFps = EffectiveFps,
                FpsChanged = fpsChanged,
                Reason = fpsChanged && fpsReason is not null && !result.ProfileChanged ? fpsReason : result.Reason,
            };
        }

        handlerToInvoke?.Invoke(result);
        return result;
    }

    /// <summary>
    /// Sobrecarga de decodificacao (cliente) ou de captura + codificacao (PC)
    /// no fps atual. Devolve o motivo quando o teto muda.
    /// </summary>
    private string? EvaluateLoadLocked(ClientMetricsSample sample, ClientMetricsSample previous)
    {
        double budgetMs = 1000.0 / EffectiveFps;
        long decoded = Math.Max(0, sample.FramesDecoded - previous.FramesDecoded);
        long dropped = Math.Max(0, sample.FramesDropped - previous.FramesDropped);
        long frames = decoded + dropped;
        double dropRatio = frames >= MinFramesForDropRatio ? (double)dropped / frames : 0.0;

        bool decoderOverloaded = sample.AvgDecodeTimeMs > budgetMs * DecodeOverloadFactor || dropRatio > DroppedOverloadRatio;
        bool serverSlow = sample.ServerFrameTimeMs > budgetMs * ServerOverloadFactor;
        bool serverOverloaded = serverSlow && sample.ServerBusyRatio >= ServerBusyRatio;
        if (_windowsSinceRaise >= 0)
        {
            _windowsSinceRaise++;
        }

        _decoderOverloadedWindows = decoderOverloaded ? _decoderOverloadedWindows + 1 : 0;
        _serverOverloadedWindows = serverOverloaded ? _serverOverloadedWindows + 1 : 0;
        _serverOverloadSumMs = serverOverloaded ? _serverOverloadSumMs + sample.ServerFrameTimeMs : 0;

        if (decoderOverloaded)
        {
            _relaxedWindows = 0;
            int lower = NextFpsStep(EffectiveFps, down: true);
            if (_decoderOverloadedWindows < OverloadWindowsToLowerFps || lower >= EffectiveFps)
            {
                return null;
            }

            _loweredByServer = false;
            return LowerFpsLocked(lower, $"decodificação no cliente ({sample.AvgDecodeTimeMs:F1} ms/quadro, {dropRatio:P0} descartados)");
        }

        if (serverOverloaded)
        {
            _relaxedWindows = Math.Max(0, _relaxedWindows - 1);
            if (_serverOverloadedWindows < ServerOverloadWindowsToLowerFps)
            {
                return null;
            }

            // Vai direto ao degrau em que o tempo médio cabe quase justo. Se não
            // há um (entre degraus, ou monitor desligado: ~90 ms por quadro),
            // deixa o teto: a captura já dita o ritmo.
            double averageMs = _serverOverloadSumMs / _serverOverloadedWindows;
            _serverOverloadedWindows = 0;
            _serverOverloadSumMs = 0;
            int fits = FpsSteps.FirstOrDefault(step => step < EffectiveFps &&
                averageMs <= 1000.0 / step && averageMs >= 1000.0 / step * MinServerStepFill);
            if (fits == 0)
            {
                return null;
            }

            _loweredByServer = true;
            return LowerFpsLocked(fits, $"captura + codificação no PC ({averageMs:F1} ms/quadro)");
        }

        if (_windowsSinceRaise >= RaiseHoldWindows)
        {
            _raiseAfterWindows = RelaxedWindowsToRaiseFps; // a última subida se sustentou
            _windowsSinceRaise = -1;
        }

        int upper = NextFpsStep(EffectiveFps, down: false);
        if (upper <= EffectiveFps)
        {
            _relaxedWindows = 0;
            return null;
        }

        if (serverSlow)
        {
            return null; // lento mas ocioso: não diz nada sobre caber mais fps
        }

        // Sobe direto ao maior fps em que o tempo medido cabe com folga. De
        // degrau em degrau, uma captura lenta passageira (77 ms no GDI, teto em
        // 20) custava 45 s para voltar a 60 depois de resolvida.
        while (NextFpsStep(upper, down: false) is var next && next > upper && Fits(next))
        {
            upper = next;
        }

        bool Fits(int fps) => DecoderFits(fps) && sample.ServerFrameTimeMs < 1000.0 / fps * ServerOverloadFactor * RelaxedMargin;
        bool DecoderFits(int fps) => sample.AvgDecodeTimeMs < 1000.0 / fps * DecodeOverloadFactor * RelaxedMargin;

        if (dropped > 0 || !DecoderFits(upper))
        {
            _relaxedWindows = 0;
        }
        else if (Fits(upper))
        {
            _relaxedWindows++;
        }
        else if (sample.ServerFrameTimeMs > 1000.0 / upper * ServerOverloadFactor)
        {
            // Pico isolado do PC: desconta, não zera. Uma janela lenta a cada
            // 5 s, entre outras de 6 ms, prendia o teto em 45 fps.
            _relaxedWindows = Math.Max(0, _relaxedWindows - 1);
        }

        int waited = _loweredByServer ? _raiseAfterWindows / ServerRaiseSpeedup : _raiseAfterWindows;
        if (_relaxedWindows >= waited)
        {
            _relaxedWindows = 0;
            _windowsSinceRaise = 0;
            EffectiveFps = upper;
            return $"Carga folgada por {waited} janelas; teto de fps de volta a {upper}.";
        }

        return null;
    }

    private string LowerFpsLocked(int fps, string who)
    {
        string reason = $"Sobrecarga de {who} para {1000.0 / EffectiveFps:F1} ms por quadro; teto de fps reduzido para {fps}.";
        if (_windowsSinceRaise >= 0 && _windowsSinceRaise < RaiseHoldWindows)
        {
            _raiseAfterWindows = Math.Min(_raiseAfterWindows * 2, MaxRelaxedWindowsToRaiseFps);
        }

        _windowsSinceRaise = -1;
        ClearLoadCountsLocked();
        EffectiveFps = fps;
        return reason;
    }

    private void ClearLoadCountsLocked()
    {
        _decoderOverloadedWindows = 0;
        _serverOverloadedWindows = 0;
        _serverOverloadSumMs = 0;
        _relaxedWindows = 0;
    }

    /// <summary>Degrau vizinho em FpsSteps (decrescente), nunca acima do fps pedido.</summary>
    private int NextFpsStep(int current, bool down)
    {
        if (down)
        {
            foreach (int step in FpsSteps)
            {
                if (step < current)
                {
                    return step;
                }
            }

            return current;
        }

        for (int i = FpsSteps.Count - 1; i >= 0; i--)
        {
            if (FpsSteps[i] > current)
            {
                return Math.Max(current, Math.Min(FpsSteps[i], _requestedFps));
            }
        }

        return current;
    }

    private QualityEvaluationResult EvaluateNetworkLocked(ClientMetricsSample sample)
    {
        QualityEvaluationResult result;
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

                    return result;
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

                    return result;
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
        }
    }
}
