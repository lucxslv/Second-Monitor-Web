// Volta sozinho depois de uma queda, sem PIN e sem clique.
//
// Antes, qualquer queda levava à tela do PIN: o agente recusava o token da
// sessão perdida com UNAUTHORIZED, a página entendia "acesso revogado" e
// apagava a chave deste aparelho, que ainda valia.
//
// A chave só é esquecida quando o PC a recusa (`revoked`), e a sessão só não é
// retomada quando outro aparelho a assumiu (`replaced`): insistir aí faria os
// dois ficarem se derrubando.

export const RETRY_DELAYS_MS = Object.freeze([500, 1000, 2000, 3000, 5000]);

/**
 * Uma tentativa completa. `link` faz a parte concreta (ver app.js):
 * - connect(): garante a conexão com o PC (lança se não der);
 * - resume(): resposta de resume_session, ou null se não há token de sessão;
 * - authenticate(): resposta da chave salva, ou null se não há chave;
 * - wantsStream(): havia transmissão pedida;
 * - videoIsArriving(): o vídeo desta página ainda anda (só o WebSocket caiu);
 * - startStream(): repete o último pedido; 'connected' | 'replaced' | 'no-path' | 'failed'.
 *
 * Retorna { outcome: 'recovered' | 'retry' | 'stopped' | 'cancelled', reason?, retryInMs? }.
 */
export async function attemptRecovery(link, isCancelled = () => false) {
  const cancelled = { outcome: 'cancelled' };
  try {
    await link.connect();
    if (isCancelled()) return cancelled;

    let session = await link.resume();
    if (isCancelled()) return cancelled;
    if (session?.errorCode === 'SESSION_REPLACED') {
      return { outcome: 'stopped', reason: 'replaced' };
    }

    // Sem sessão para retomar (o agente reiniciou, o prazo venceu): entra de
    // novo com a chave deste aparelho.
    const resumed = session?.type === 'session_resumed';
    if (!resumed) {
      session = await link.authenticate();
      if (isCancelled()) return cancelled;
      if (!session) return { outcome: 'stopped', reason: 'pin-needed' };
      if (!session.success) {
        if (session.errorCode === 'UNAUTHORIZED') return { outcome: 'stopped', reason: 'revoked' };
        return { outcome: 'retry', reason: session.errorCode, retryInMs: (Number(session.retryAfterSeconds) || 0) * 1000 };
      }
    }

    if (!link.wantsStream()) return { outcome: 'recovered' };

    if (resumed && (session.state === 'Connected' || session.state === 'Recovering')) {
      const arriving = await link.videoIsArriving();
      if (isCancelled()) return cancelled;
      if (arriving) return { outcome: 'recovered' };
    }

    const result = await link.startStream();
    if (isCancelled()) return cancelled;
    if (result === 'connected') return { outcome: 'recovered' };
    if (result === 'replaced' || result === 'no-path') return { outcome: 'stopped', reason: result };
    return { outcome: 'retry', reason: 'stream' };
  } catch (err) {
    return isCancelled() ? cancelled : { outcome: 'retry', reason: err?.message || 'error' };
  }
}

/** Repete attemptRecovery, com espera crescente, até voltar ou não fazer mais sentido. */
export class SessionRecovery {
  #link;
  #onStart;
  #onRetry;
  #onRecovered;
  #onStopped;
  #setTimer;
  #clearTimer;
  #run = 0; // muda a cada begin/cancel: respostas de uma tentativa velha são ignoradas
  #active = false;
  #attempting = false;
  #failures = 0;
  #timer = null;

  constructor(link, {
    onStart = () => {},
    onRetry = () => {},
    onRecovered = () => {},
    onStopped = () => {},
    setTimer = (fn, ms) => setTimeout(fn, ms),
    clearTimer = (id) => clearTimeout(id)
  } = {}) {
    this.#link = link;
    this.#onStart = onStart;
    this.#onRetry = onRetry;
    this.#onRecovered = onRecovered;
    this.#onStopped = onStopped;
    this.#setTimer = setTimer;
    this.#clearTimer = clearTimer;
  }

  get active() {
    return this.#active;
  }

  /// Pode ser chamado por todo sinal de queda; só o primeiro começa.
  begin(reason) {
    if (this.#active) return;
    this.#active = true;
    this.#failures = 0;
    this.#run += 1;
    this.#onStart(reason);
    this.#attempt();
  }

  /// A rede voltou ou a página reapareceu: não espera o resto do intervalo.
  retryNow() {
    if (this.#active && !this.#attempting) this.#attempt();
  }

  cancel() {
    this.#run += 1;
    this.#active = false;
    this.#attempting = false;
    this.#clearTimer(this.#timer);
    this.#timer = null;
  }

  async #attempt() {
    this.#clearTimer(this.#timer);
    this.#timer = null;
    this.#attempting = true;
    const run = this.#run;
    const result = await attemptRecovery(this.#link, () => run !== this.#run);
    if (run !== this.#run) return;
    this.#attempting = false;

    if (result.outcome === 'retry') {
      const delay = RETRY_DELAYS_MS[Math.min(this.#failures, RETRY_DELAYS_MS.length - 1)];
      this.#failures += 1;
      this.#onRetry(result.reason);
      this.#timer = this.#setTimer(() => this.#attempt(), Math.max(delay, result.retryInMs || 0));
      return;
    }

    this.cancel();
    if (result.outcome === 'recovered') this.#onRecovered();
    else this.#onStopped(result.reason);
  }
}

// ---------- O que estava sendo transmitido ----------

const PEDIDO_SALVO = 'sm.transmissao';

/**
 * O índice de um monitor muda quando outro é ligado ou desligado. Ao retomar,
 * vale o nome dele; se saiu, o principal.
 */
export function resolveSourceDisplay(request, displays) {
  if (!request || request.selectedDisplay === 'virtual' || !Array.isArray(displays) || displays.length === 0) {
    return request;
  }
  const same = displays.find((d) => request.displayName && d.name === request.displayName)
    || (!request.displayName && displays.find((d) => String(d.index) === String(request.selectedDisplay)));
  const chosen = same || displays.find((d) => d.isPrimary) || displays[0];
  return { ...request, selectedDisplay: String(chosen.index) };
}

/// Guarda o pedido enquanto a aba existir: se o navegador recarregar a página
/// (falta de memória no Chromebook, F5), a transmissão volta sozinha.
export function saveStreamRequest(storage, request) {
  try {
    if (request) storage.setItem(PEDIDO_SALVO, JSON.stringify(request));
    else storage.removeItem(PEDIDO_SALVO);
  } catch {
    // Sem armazenamento: só não sobrevive a um recarregamento.
  }
}

export function loadStreamRequest(storage) {
  try {
    const request = JSON.parse(storage.getItem(PEDIDO_SALVO));
    return typeof request?.selectedDisplay === 'string' && typeof request?.resolution === 'string' ? request : null;
  } catch {
    return null;
  }
}
