/// Atraso de exibição do vídeo.
///
/// O agente manda em cada pacote de vídeo a extensão RTP "playout-delay", que
/// é o que de fato controla o jitter buffer do Chrome (jitterBufferTarget = 0
/// não muda nada: 0 já é o mínimo padrão):
///   'low'    -> o quadro vai para a tela assim que decodifica (renderizador de
///               baixa latência do Chrome). Na rede local corta 15-30 ms; no
///               Wi-Fi, mais. Com rede instável o movimento fica irregular.
///   'stable' -> jitter buffer adaptativo (como até a 1.0.4): o vídeo espera o
///               necessário para sair em ritmo regular.
///
/// Preferência do usuário ('sm.latencia' no localStorage):
///   'auto' (padrão) -> começa em 'low' e passa para 'stable' quando a rede
///                      fica instável por alguns segundos; volta para 'low'
///                      depois de um bom tempo limpa.
///   'low' | 'stable' -> fixo.
export const LATENCY_PREFERENCES = ['auto', 'low', 'stable'];
export const LATENCY_STORAGE_KEY = 'sm.latencia';

// 'auto' (uma amostra por segundo).
export const AUTO_BAD_WINDOWS = 3;      // 3 s seguidos de rede instável -> 'stable'
export const AUTO_CLEAN_WINDOWS = 30;   // 30 s de rede limpa, sem uma janela ruim no meio -> 'low'
export const AUTO_BAD_JITTER_MS = 30;
export const AUTO_CLEAN_JITTER_MS = 15;
export const AUTO_BAD_LOSS_RATIO = 0.02;
// Mais que um quadro de 60 fps para o PC capturar e codificar cada imagem.
export const PC_SLOW_FRAME_MS = 17;

export function normalizeLatencyPreference(value) {
  const v = String(value ?? '').trim().toLowerCase();
  return LATENCY_PREFERENCES.includes(v) ? v : 'auto';
}

export function readLatencyPreference(storage) {
  try {
    return normalizeLatencyPreference(storage?.getItem(LATENCY_STORAGE_KEY));
  } catch {
    return 'auto';
  }
}

export function writeLatencyPreference(storage, preference) {
  try {
    storage?.setItem(LATENCY_STORAGE_KEY, normalizeLatencyPreference(preference));
  } catch {
    // Sem localStorage (modo anônimo restrito): vale só nesta página.
  }
}

/// Modo que vai para o agente quando a preferência é esta.
export function resolveLatencyMode(preference, autoState = null) {
  const pref = normalizeLatencyPreference(preference);
  if (pref === 'auto') return autoState?.mode === 'stable' ? 'stable' : 'low';
  return pref;
}

export function createAutoLatencyState(mode = 'low') {
  return {
    mode: mode === 'stable' ? 'stable' : 'low',
    badStreak: 0,
    cleanStreak: 0,
    lastPacketsLost: null,
    lastPacketsReceived: null
  };
}

/// Uma amostra de getStats (1 s) no modo 'auto'. Devolve o estado novo e se o
/// modo mudou. `sample`: { jitterMs, packetsLost, packetsReceived, stalled,
/// pcFrameMs }.
/// `stalled` = o vídeo parou de andar nesta janela (decoder sem quadro novo
/// com pacotes chegando).
/// `pcFrameMs` = tempo de captura + codificação por quadro no PC. Ele entra no
/// jitter que o navegador mede: com o PC lento, o jitter alto não é da rede, e
/// segurar o vídeo só somaria atraso.
export function stepAutoLatency(state, sample = {}) {
  const prev = state ?? createAutoLatencyState();
  const lost = Number(sample.packetsLost);
  const received = Number(sample.packetsReceived);
  let lossRatio = 0;
  if (
    Number.isFinite(lost) && Number.isFinite(received) &&
    prev.lastPacketsLost !== null && prev.lastPacketsReceived !== null
  ) {
    const dLost = Math.max(0, lost - prev.lastPacketsLost);
    const dReceived = Math.max(0, received - prev.lastPacketsReceived);
    const total = dLost + dReceived;
    lossRatio = total > 0 ? dLost / total : 0;
  }

  // getStats() pode omitir o jitter (null/undefined); Number(null) seria 0 e
  // contaria como rede limpa. Sem jitter, a janela não é limpa nem ruim.
  const jitter = typeof sample.jitterMs === 'number' ? sample.jitterMs : NaN;
  const hasJitter = Number.isFinite(jitter);
  const pcSlow = Number(sample.pcFrameMs) > PC_SLOW_FRAME_MS;
  const bad = Boolean(sample.stalled) ||
    lossRatio > AUTO_BAD_LOSS_RATIO ||
    (hasJitter && jitter > AUTO_BAD_JITTER_MS && !pcSlow);
  const clean = !sample.stalled && lossRatio === 0 && hasJitter && jitter < AUTO_CLEAN_JITTER_MS;

  const next = {
    ...prev,
    lastPacketsLost: Number.isFinite(lost) ? lost : prev.lastPacketsLost,
    lastPacketsReceived: Number.isFinite(received) ? received : prev.lastPacketsReceived,
    badStreak: bad ? prev.badStreak + 1 : 0,
    // Janela nem limpa nem ruim (jitter de 15 a 30 ms) não conta, mas também
    // não zera: uma a cada poucos segundos prendia o atraso por minutos.
    cleanStreak: clean ? prev.cleanStreak + 1 : bad ? 0 : prev.cleanStreak
  };

  if (prev.mode === 'low' && next.badStreak >= AUTO_BAD_WINDOWS) {
    return { state: { ...next, mode: 'stable', badStreak: 0, cleanStreak: 0 }, changed: true };
  }
  if (prev.mode === 'stable' && next.cleanStreak >= AUTO_CLEAN_WINDOWS) {
    return { state: { ...next, mode: 'low', badStreak: 0, cleanStreak: 0 }, changed: true };
  }
  return { state: next, changed: false };
}
