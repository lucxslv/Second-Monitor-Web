import { computeNormalizedVideoCoordinates } from './input-coordinates.js';

const BUTTON_MAP = {
  0: 'left',
  1: 'middle',
  2: 'right'
};

// PointerEvent.buttons: bit de cada botao (ev.button 0/1/2 -> bits 1/4/2).
const BUTTON_BITS = {
  0: 1,
  1: 4,
  2: 2
};

// Um "dente" da roda do mouse vale 120 no Windows (WHEEL_DELTA). O Chrome
// informa o dente em wheelDeltaX/Y ja nessa escala.
const WHEEL_NOTCH = 120;

// Alt e Windows/Busca sao o comeco dos atalhos do proprio Chromebook
// (Alt+Tab, Busca = inicializador). Sem o Keyboard Lock o sistema rouba a
// segunda tecla e a pagina so ve o modificador: enviado na hora, ele chegava
// sozinho ao PC (menu da janela, menu Iniciar). Por isso ficam retidos ate a
// tecla seguinte provar que o atalho e para o PC.
const DEFERRED_MODIFIERS = new Map([
  ['AltLeft', 'altKey'],
  ['AltRight', 'altKey'],
  ['MetaLeft', 'metaKey'],
  ['MetaRight', 'metaKey']
]);
const PIXEL_WHEEL_GAIN = 3.5;     // touchpad (deltas em px, sem dente)

/**
 * Converte um WheelEvent do navegador para mouse_wheel do Windows
 * (positivo = rolar para cima / para a direita).
 *
 * Mouse com roda: o Chrome informa deltaMode 0 (pixels, ~100 por dente) e
 * wheelDeltaY = ±120 por dente. Antes o pixel era multiplicado por 3.5 e cada
 * dente virava ~350 (quase 3 dentes no PC): a rolagem pulava demais e perdia
 * a precisao. Agora o dente vai como 1 dente. Touchpad (sem dente inteiro)
 * continua com o ganho em pixels.
 */
export function computeWheelDelta(ev) {
  const notchX = Number(ev.wheelDeltaX) || 0;
  const notchY = Number(ev.wheelDeltaY) || 0;
  const isNotched = (ev.deltaMode ?? 0) === 0 &&
    (notchX !== 0 || notchY !== 0) &&
    notchX % WHEEL_NOTCH === 0 && notchY % WHEEL_NOTCH === 0;

  if (isNotched) {
    // wheelDelta tem o sinal invertido em relacao a delta: Y ja e "para cima
    // positivo" como no Windows; X precisa inverter (Windows: direita positivo).
    return { deltaX: notchX === 0 ? 0 : -notchX, deltaY: notchY };
  }

  let scale;
  if (ev.deltaMode === 1) {        // linhas
    scale = WHEEL_NOTCH;
  } else if (ev.deltaMode === 2) { // paginas
    scale = WHEEL_NOTCH * 3;
  } else {                         // pixels (touchpad)
    scale = PIXEL_WHEEL_GAIN;
  }
  const deltaX = Math.round((Number(ev.deltaX) || 0) * scale);
  const deltaY = Math.round(-(Number(ev.deltaY) || 0) * scale);
  return { deltaX: deltaX === 0 ? 0 : deltaX, deltaY: deltaY === 0 ? 0 : deltaY };
}

// Toque. Valores em px CSS / ms.
const TOUCH_SLOP_PX = 14;          // dedo parado treme alguns px; acima disso vira arrasto
const LONG_PRESS_MS = 500;         // segurar parado = clique direito
const DOUBLE_TAP_MS = 500;
const DOUBLE_TAP_SLOP_PX = 32;
const MOVE_INTERVAL_MS = 8;        // ate ~125 Hz de mouse_move (o Chrome ja agrupa por quadro)
const RELATIVE_INTERVAL_MS = 8;    // modo jogo: deltas somados e enviados a ~125 Hz
const GESTURE_DECIDE_PX = 12;      // 2 dedos: quanto andar antes de decidir rolar x pinca
const SCROLL_GAIN = 4.5;           // unidades de roda (120 = 1 "dente") por px de dedo
const PINCH_GAIN = 3;              // 40 px de pinca = 1 passo de zoom (Ctrl+roda 120)
const FLING_MIN_SPEED = 0.35;      // px/ms ao soltar para a rolagem continuar por inercia
const FLING_DECAY_PER_16MS = 0.94;
const FLING_STOP_SPEED = 0.03;
const FLING_SAMPLE_WINDOW_MS = 100;

export class RemoteInputController {
  #getSessionToken;
  #isSessionConnected;
  #signaling;
  #onAckStats;
  #onModeChange;
  #dataChannel = null;
  #moveChannel = null;          // 'input-move': so mouse_move, sem ordem
  #enabled = true;
  #seq = 0;
  #lastMoveSentAtMs = 0;
  #lastTimestampSentAtMs = 0;
  #pressedMouseButtons = new Set();
  #gameMode = false;            // modo jogo: clique no video trava o cursor (Pointer Lock)
  #pointerLocked = false;       // cursor travado: o mouse manda deslocamento, nao posicao
  #relX = 0;                    // deslocamento ainda nao enviado (fracao incluida)
  #relY = 0;
  #relTimer = null;
  #onPointerLockChange = null;
  #exitPointerLock = null;
  #touchPointers = new Map();
  #twoFingerScrollStartX = 0;
  #twoFingerScrollStartY = 0;
  #twoFingerOriginX = 0;
  #twoFingerOriginY = 0;
  #twoFingerStartTime = 0;
  #twoFingerHasMoved = false;
  #gestureMode = null;          // null (indefinido) | 'scroll' | 'pinch'
  #pinchStartDistance = 0;
  #pinchLastDistance = 0;
  #pinchCtrlDown = false;
  #scrollSamples = [];          // centro dos 2 dedos nos ultimos ms, para a inercia
  #scrollRemainderX = 0;
  #scrollRemainderY = 0;
  #flingTimer = null;
  #pendingFlingSamples = null;  // inercia aguardando o ultimo dedo sair da tela
  #lastTap = null;              // { atMs, clientX, clientY, normX, normY }
  #pendingMove = null;
  #pendingMoveTimer = null;
  #keyboardLocked = false;      // Keyboard Lock ativo: o sistema nao rouba atalhos
  #deferredModifiers = new Set(); // Alt/Meta apertados aqui e ainda nao enviados

  constructor({
    getSessionToken,
    isSessionConnected,
    signaling,
    onAckStats = null,
    onModeChange = null,
    onPointerLockChange = null
  }) {
    this.#getSessionToken = getSessionToken;
    this.#isSessionConnected = isSessionConnected;
    this.#signaling = signaling;
    this.#onAckStats = onAckStats;
    this.#onModeChange = onModeChange;
    this.#onPointerLockChange = onPointerLockChange;
  }

  get isGameMode() {
    return this.#gameMode;
  }

  get isPointerLocked() {
    return this.#pointerLocked;
  }

  // Modo jogo: o proximo clique do mouse no video trava o cursor nele. Sai
  // dele soltando a trava (Esc do navegador) ou desligando o modo.
  setGameMode(on) {
    this.#gameMode = Boolean(on);
    if (!this.#gameMode && this.#pointerLocked) {
      this.#exitPointerLock?.();
    }
  }

  // Soma o movimento e envia no maximo a cada RELATIVE_INTERVAL_MS. Nada e
  // descartado (diferente da posicao absoluta, aqui cada pixel conta para a
  // camera) e a fracao fica para o proximo envio.
  #queueRelativeMove(dx, dy) {
    this.#relX += dx;
    this.#relY += dy;
    if (!this.#relTimer) {
      this.#relTimer = setTimeout(() => {
        this.#relTimer = null;
        this.#flushRelativeMove(Date.now());
      }, RELATIVE_INTERVAL_MS);
    }
  }

  #flushRelativeMove(now) {
    if (this.#relTimer) {
      clearTimeout(this.#relTimer);
      this.#relTimer = null;
    }
    const dx = Math.trunc(this.#relX);
    const dy = Math.trunc(this.#relY);
    if (dx === 0 && dy === 0) return;
    this.#relX -= dx;
    this.#relY -= dy;
    this.sendInputAction('mouse_move_relative', { deltaX: dx, deltaY: dy }, now, false);
  }

  #resetRelativeMove() {
    if (this.#relTimer) clearTimeout(this.#relTimer);
    this.#relTimer = null;
    this.#relX = 0;
    this.#relY = 0;
  }

  get isEnabled() {
    return this.#enabled;
  }

  get isKeyboardLocked() {
    return this.#keyboardLocked;
  }

  // Com o Keyboard Lock (tela cheia) todas as teclas chegam a pagina, entao
  // nada precisa ser retido.
  setKeyboardLocked(locked) {
    this.#keyboardLocked = Boolean(locked);
    if (this.#keyboardLocked) {
      this.#deferredModifiers.clear();
    }
  }

  // Envia os modificadores retidos que AINDA estao apertados (segundo o
  // evento atual) e descarta os que o sistema engoliu.
  #flushDeferredModifiers(ev, now) {
    if (this.#deferredModifiers.size === 0) return;
    for (const code of Array.from(this.#deferredModifiers)) {
      this.#deferredModifiers.delete(code);
      const flag = DEFERRED_MODIFIERS.get(code);
      if (ev && ev[flag] === false) continue; // ja foi solto fora da pagina
      this.sendInputAction('key_down', { code }, now, true);
    }
  }

  get transportName() {
    return this.#dataChannel && this.#dataChannel.readyState === 'open'
      ? 'RTCDataChannel'
      : 'WebSocket';
  }

  setDataChannel(channel) {
    this.#dataChannel = channel || null;
    this.#listenForAcks(this.#dataChannel);
  }

  /// Canal so do movimento absoluto do mouse, confiavel e SEM ordem: um
  /// pacote perdido nao segura os movimentos seguintes nem os cliques (que vao
  /// pelo 'control'). O agente descarta movimento atrasado pelo seq.
  setMoveChannel(channel) {
    this.#moveChannel = channel || null;
    this.#listenForAcks(this.#moveChannel);
  }

  #listenForAcks(channel) {
    if (!channel) return;
    channel.onmessage = (event) => {
      try {
        const msg = JSON.parse(event.data);
        if (msg && msg.type === 'input_ack') {
          this.handleInputAck(msg, Date.now());
        }
      } catch {
        // Ignore malformed ack
      }
    };
  }

  setEnabled(enabled, notifyServer = false) {
    const next = Boolean(enabled);
    const wasEnabled = this.#enabled;
    this.#enabled = next;

    if (wasEnabled && !next) {
      this.sendReleaseAll(Date.now());
    }

    if (notifyServer) {
      const sessionToken = this.#getSessionToken();
      if (sessionToken && this.#signaling) {
        this.#signaling.send({
          type: 'input_toggle',
          sessionToken,
          enabled: next
        });
      }
    }

    if (this.#onModeChange) {
      this.#onModeChange(this.#enabled);
    }
  }

  sendInputAction(action, fields = {}, nowMs = Date.now(), includeTimestamp = true) {
    const sessionToken = this.#getSessionToken();
    if (!sessionToken || !this.#isSessionConnected()) {
      return false;
    }

    if (action !== 'release_all' && !this.#enabled) {
      return false;
    }

    this.#seq += 1;
    const payload = {
      type: 'input_command',
      sessionToken,
      seq: this.#seq,
      action,
      ...fields
    };

    if (includeTimestamp) {
      payload.clientTimestampMs = nowMs;
    }

    const json = JSON.stringify(payload);
    if (action === 'mouse_move' && this.#moveChannel && this.#moveChannel.readyState === 'open') {
      try {
        this.#moveChannel.send(json);
        return true;
      } catch {
        // Cai para o canal 'control' abaixo
      }
    }

    if (this.#dataChannel && this.#dataChannel.readyState === 'open') {
      try {
        this.#dataChannel.send(json);
        return true;
      } catch {
        // Fallback to WebSocket below
      }
    }

    if (this.#signaling) {
      this.#signaling.send(payload);
      return true;
    }

    return false;
  }

  sendReleaseAll(nowMs = Date.now()) {
    // Modificador retido e nunca enviado: o PC nem sabe dele. Ex.: Alt+Tab do
    // Chromebook tira o foco da pagina; o Alt some daqui sem tocar o PC.
    this.#deferredModifiers.clear();
    this.#pressedMouseButtons.clear();
    for (const t of this.#touchPointers.values()) {
      if (t.longPressTimer) clearTimeout(t.longPressTimer);
    }
    this.#touchPointers.clear();
    this.#stopFling();
    this.#clearPendingMove();
    this.#resetRelativeMove();
    this.#gestureMode = null;
    this.#pinchCtrlDown = false; // o release_all do agente solta o Ctrl da pinca
    return this.sendInputAction('release_all', {}, nowMs, true);
  }

  // mouse_move a no maximo ~70 Hz, sem perder a posicao final: um movimento
  // dentro da janela fica guardado e sai no fim dela. Antes ele era descartado
  // e o cursor parava ate 14 ms de movimento antes de onde o dedo/mouse parou.
  #sendMovePaced(normX, normY, now) {
    const elapsed = now - this.#lastMoveSentAtMs;
    if (elapsed >= MOVE_INTERVAL_MS) {
      this.#clearPendingMove();
      this.#lastMoveSentAtMs = now;
      const includeTimestamp = now - this.#lastTimestampSentAtMs >= 500;
      if (includeTimestamp) this.#lastTimestampSentAtMs = now;
      this.sendInputAction('mouse_move', { normX, normY }, now, includeTimestamp);
      return;
    }

    this.#pendingMove = { normX, normY };
    if (!this.#pendingMoveTimer) {
      this.#pendingMoveTimer = setTimeout(() => {
        this.#pendingMoveTimer = null;
        const pending = this.#pendingMove;
        this.#pendingMove = null;
        if (pending) this.#sendMovePaced(pending.normX, pending.normY, Date.now());
      }, MOVE_INTERVAL_MS - elapsed);
    }
  }

  #clearPendingMove() {
    if (this.#pendingMoveTimer) clearTimeout(this.#pendingMoveTimer);
    this.#pendingMoveTimer = null;
    this.#pendingMove = null;
  }

  // Segunda batida de um duplo toque repete a posicao exata da primeira: o
  // Windows so reconhece duplo clique com ~4 px de tolerancia e o dedo nunca
  // cai duas vezes no mesmo pixel (abrir pasta/arquivo com duplo toque falhava).
  #resolveTapPosition(clientX, clientY, normX, normY, now) {
    const last = this.#lastTap;
    if (last && now - last.atMs <= DOUBLE_TAP_MS &&
        Math.hypot(clientX - last.clientX, clientY - last.clientY) <= DOUBLE_TAP_SLOP_PX) {
      this.#lastTap = { ...last, atMs: now }; // permite triplo toque (selecionar paragrafo)
      return { normX: last.normX, normY: last.normY };
    }
    this.#lastTap = { atMs: now, clientX, clientY, normX, normY };
    return { normX, normY };
  }

  // Rolagem em px de dedo -> mouse_wheel, acumulando a fracao que o
  // arredondamento perderia (essencial para a inercia, que anda devagar no fim).
  #sendScroll(distXPx, distYPx, now) {
    this.#scrollRemainderX += -distXPx * SCROLL_GAIN;
    this.#scrollRemainderY += distYPx * SCROLL_GAIN;
    const deltaX = Math.trunc(this.#scrollRemainderX);
    const deltaY = Math.trunc(this.#scrollRemainderY);
    this.#scrollRemainderX -= deltaX;
    this.#scrollRemainderY -= deltaY;
    if (deltaX !== 0 || deltaY !== 0) {
      this.sendInputAction('mouse_wheel', { deltaX, deltaY }, now, false);
    }
  }

  #recordScrollSample(now, x, y) {
    this.#scrollSamples.push({ t: now, x, y });
    while (this.#scrollSamples.length > 2 && now - this.#scrollSamples[0].t > FLING_SAMPLE_WINDOW_MS) {
      this.#scrollSamples.shift();
    }
  }

  // Inercia ao soltar os 2 dedos, como a rolagem nativa do ChromeOS: a pagina
  // continua andando e desacelera. Qualquer novo toque/clique para na hora.
  #startFling(now, samples) {
    if (!samples || samples.length < 2) return;
    const first = samples[0];
    const last = samples[samples.length - 1];
    const dt = last.t - first.t;
    if (dt <= 0 || now - last.t > 50) return; // dedos ja tinham parado antes de soltar
    let vx = (last.x - first.x) / dt;
    let vy = (last.y - first.y) / dt;
    if (Math.hypot(vx, vy) < FLING_MIN_SPEED) return;

    this.#stopFling();
    let lastTick = now;
    const tick = () => {
      const t = Date.now();
      const elapsed = Math.max(1, t - lastTick);
      lastTick = t;
      const decay = Math.pow(FLING_DECAY_PER_16MS, elapsed / 16);
      vx *= decay;
      vy *= decay;
      if (Math.hypot(vx, vy) < FLING_STOP_SPEED || !this.#enabled || !this.#isSessionConnected()) {
        this.#flingTimer = null;
        return;
      }
      this.#sendScroll(vx * elapsed, vy * elapsed, t);
      this.#flingTimer = setTimeout(tick, 16);
    };
    this.#flingTimer = setTimeout(tick, 16);
  }

  #stopFling() {
    if (this.#flingTimer) clearTimeout(this.#flingTimer);
    this.#flingTimer = null;
    this.#pendingFlingSamples = null;
  }

  #endTwoFingerGesture(now, allowFling) {
    if (this.#pinchCtrlDown) {
      this.#pinchCtrlDown = false;
      this.sendInputAction('key_up', { code: 'ControlLeft' }, now, true);
    }
    if (allowFling && this.#gestureMode === 'scroll') {
      // Com um dedo ainda na tela a inercia espera: rolar sozinho sob um dedo
      // apoiado parece defeito. Ela sai quando o ultimo dedo levanta, e so se
      // levantar logo (#startFling descarta amostras com mais de 50 ms).
      if (this.#touchPointers.size === 0) {
        this.#startFling(now, this.#scrollSamples);
      } else {
        this.#pendingFlingSamples = this.#scrollSamples;
      }
    }
    this.#gestureMode = null;
    this.#scrollSamples = [];
    // O dedo que sobra na tela pertence ao gesto: nao pode virar arrasto/clique.
    for (const t of this.#touchPointers.values()) {
      t.gestureConsumed = true;
    }
  }

  handleFocusLoss(nowMs = Date.now()) {
    return this.sendReleaseAll(nowMs);
  }

  handleInputAck(ackMsg, nowMs = Date.now()) {
    if (typeof ackMsg.inputEnabled === 'boolean' && ackMsg.inputEnabled !== this.#enabled) {
      this.#enabled = ackMsg.inputEnabled;
      if (this.#onModeChange) {
        this.#onModeChange(this.#enabled);
      }
    }

    const rttMs = typeof ackMsg.clientTimestampMs === 'number'
      ? Math.max(0, Math.round((nowMs - ackMsg.clientTimestampMs) * 100) / 100)
      : null;
    const processDurationMs = typeof ackMsg.inputProcessDurationMs === 'number'
      ? ackMsg.inputProcessDurationMs
      : null;

    const stats = {
      seq: ackMsg.seq,
      accepted: Boolean(ackMsg.success ?? ackMsg.accepted),
      statusCode: ackMsg.statusCode || 'OK',
      rttMs,
      processDurationMs,
      transport: this.transportName
    };

    if (this.#onAckStats) {
      this.#onAckStats(stats);
    }

    return stats;
  }

  attachToDom(videoElement, win = window, doc = document) {
    if (!videoElement) return;

    // Um getBoundingClientRect por quadro de animacao: varios eventos no
    // mesmo quadro (toque com 2 dedos, ponteiro + clique) reaproveitam a
    // medida, e ela nunca fica velha mais de um quadro (a barra do topo e a
    // tela cheia mudam o video de lugar sem mudar o tamanho).
    const raf = typeof win?.requestAnimationFrame === 'function' ? win.requestAnimationFrame.bind(win) : null;
    let cachedRect = null;
    const videoRect = () => {
      if (!raf) return videoElement.getBoundingClientRect();
      if (!cachedRect) {
        cachedRect = videoElement.getBoundingClientRect();
        raf(() => { cachedRect = null; });
      }
      return cachedRect;
    };
    const coordsFromPoint = (clientX, clientY) =>
      computeNormalizedVideoCoordinates(
        clientX,
        clientY,
        videoRect(),
        videoElement.videoWidth,
        videoElement.videoHeight
      );
    const coordsFromEvent = (ev) => coordsFromPoint(ev.clientX, ev.clientY);

    // ---- Pointer Lock (modo jogo) ----
    const requestLock = () => {
      if (typeof videoElement.requestPointerLock !== 'function') {
        this.#onPointerLockChange?.({ locked: false, error: 'unsupported' });
        return;
      }
      const fail = () => this.#onPointerLockChange?.({ locked: false, error: 'denied' });
      try {
        // unadjustedMovement: deltas crus do mouse, sem a aceleracao do
        // ChromeOS (a mira acompanharia a velocidade, nao a distancia).
        const result = videoElement.requestPointerLock({ unadjustedMovement: true });
        if (result && typeof result.catch === 'function') {
          result.catch(() => {
            // Sistema sem suporte a movimento cru: trava assim mesmo.
            try {
              const retry = videoElement.requestPointerLock();
              if (retry && typeof retry.catch === 'function') retry.catch(fail);
            } catch { fail(); }
          });
        }
      } catch {
        fail();
      }
    };
    this.#exitPointerLock = () => {
      try { doc.exitPointerLock?.(); } catch {}
    };

    doc.addEventListener?.('pointerlockchange', () => {
      const locked = doc.pointerLockElement === videoElement;
      if (locked === this.#pointerLocked) return;
      this.#pointerLocked = locked;
      if (!locked) {
        // Esc no meio de um tiro: o botao nao pode ficar preso no PC.
        this.#flushRelativeMove(Date.now());
        this.#resetRelativeMove();
        for (const btn of Array.from(this.#pressedMouseButtons)) {
          this.sendInputAction('mouse_up', { button: btn }, Date.now(), true);
        }
        this.#pressedMouseButtons.clear();
      }
      this.#onPointerLockChange?.({ locked });
    });
    doc.addEventListener?.('pointerlockerror', () => {
      this.#onPointerLockChange?.({ locked: false, error: 'denied' });
    });

    videoElement.addEventListener('pointerdown', (ev) => {
      videoElement.focus?.();
      ev.preventDefault();
      if (!this.#enabled || !this.#isSessionConnected()) return;

      if (ev.pointerType === 'mouse' && this.#pointerLocked) {
        // Cursor travado: botao vai sem posicao (a mira fica onde o jogo
        // deixou). O movimento que veio antes sai primeiro.
        const now = Date.now();
        this.#flushRelativeMove(now);
        this.#flushDeferredModifiers(ev, now);
        const button = BUTTON_MAP[ev.button] || 'left';
        this.#pressedMouseButtons.add(button);
        this.sendInputAction('mouse_down', { button }, now, true);
        return;
      }

      if (ev.pointerType === 'mouse' && this.#gameMode) {
        // Este clique so trava o cursor; nao chega ao PC (nao dispara no jogo).
        requestLock();
        return;
      }

      if (typeof videoElement.setPointerCapture === 'function') {
        try {
          videoElement.setPointerCapture(ev.pointerId);
        } catch {}
      }

      const { normX, normY } = coordsFromEvent(ev);
      const now = Date.now();
      this.#stopFling();

      if (ev.pointerType === 'touch') {
        const touchInfo = {
          pointerId: ev.pointerId,
          startX: ev.clientX,
          startY: ev.clientY,
          lastX: ev.clientX,
          lastY: ev.clientY,
          startNormX: normX,
          startNormY: normY,
          normX,
          normY,
          startTime: now,
          hasMoved: false,
          isDragging: false,
          isRightClick: false,
          gestureConsumed: false,
          longPressTimer: null
        };

        // Segurar parado -> clique direito
        touchInfo.longPressTimer = setTimeout(() => {
          if (!touchInfo.hasMoved && this.#touchPointers.has(ev.pointerId) && this.#touchPointers.size === 1) {
            touchInfo.isRightClick = true;
            this.sendInputAction('mouse_move', { normX: touchInfo.normX, normY: touchInfo.normY }, Date.now(), false);
            this.sendInputAction('mouse_down', { button: 'right', normX: touchInfo.normX, normY: touchInfo.normY }, Date.now(), true);
            setTimeout(() => {
              this.sendInputAction('mouse_up', { button: 'right', normX: touchInfo.normX, normY: touchInfo.normY }, Date.now(), true);
            }, 30);
          }
        }, LONG_PRESS_MS);

        this.#touchPointers.set(ev.pointerId, touchInfo);

        if (this.#touchPointers.size === 2) {
          for (const t of this.#touchPointers.values()) {
            if (t.longPressTimer) {
              clearTimeout(t.longPressTimer);
              t.longPressTimer = null;
            }
            // Arrasto de 1 dedo em andamento: solta antes de rolar/pincar.
            if (t.isDragging) {
              t.isDragging = false;
              this.#clearPendingMove();
              this.sendInputAction('mouse_up', { button: 'left', normX: t.normX, normY: t.normY }, now, true);
              this.#pressedMouseButtons.delete('left');
            }
            t.gestureConsumed = true;
          }
          const touches = Array.from(this.#touchPointers.values());
          this.#twoFingerScrollStartX = (touches[0].lastX + touches[1].lastX) / 2;
          this.#twoFingerScrollStartY = (touches[0].lastY + touches[1].lastY) / 2;
          this.#twoFingerOriginX = this.#twoFingerScrollStartX;
          this.#twoFingerOriginY = this.#twoFingerScrollStartY;
          this.#pinchStartDistance = Math.hypot(touches[0].lastX - touches[1].lastX, touches[0].lastY - touches[1].lastY);
          this.#pinchLastDistance = this.#pinchStartDistance;
          this.#twoFingerStartTime = now;
          this.#twoFingerHasMoved = false;
          this.#gestureMode = null;
          this.#scrollSamples = [];
          this.#scrollRemainderX = 0;
          this.#scrollRemainderY = 0;
        }
        return;
      }

      // Mouse / stylus
      // Um mouse_move ainda na fila de cadencia sairia DEPOIS do mouse_down e
      // levaria o cursor de volta a uma posicao antiga com o botao apertado:
      // o clique virava um micro-arrasto (selecao de texto, slider, janela).
      this.#clearPendingMove();
      this.#flushDeferredModifiers(ev, now); // Alt+clique / Win+clique
      const button = BUTTON_MAP[ev.button] || 'left';
      this.#pressedMouseButtons.add(button);
      this.sendInputAction('mouse_down', { button, normX, normY }, now, true);
    });

    videoElement.addEventListener('pointermove', (ev) => {
      ev.preventDefault();
      if (!this.#enabled || !this.#isSessionConnected()) return;

      if (ev.pointerType === 'mouse' && this.#pointerLocked) {
        const now = Date.now();
        if (typeof ev.button === 'number' && ev.button >= 0 && BUTTON_MAP[ev.button]) {
          const button = BUTTON_MAP[ev.button];
          const isDown = (Number(ev.buttons) & BUTTON_BITS[ev.button]) !== 0;
          if (isDown !== this.#pressedMouseButtons.has(button)) {
            this.#flushRelativeMove(now);
            if (isDown) this.#pressedMouseButtons.add(button);
            else this.#pressedMouseButtons.delete(button);
            this.sendInputAction(isDown ? 'mouse_down' : 'mouse_up', { button }, now, true);
          }
        }
        const dx = Number(ev.movementX) || 0;
        const dy = Number(ev.movementY) || 0;
        if (dx !== 0 || dy !== 0) this.#queueRelativeMove(dx, dy);
        return;
      }

      const now = Date.now();
      const { normX, normY } = coordsFromEvent(ev);

      if (ev.pointerType === 'touch') {
        const touch = this.#touchPointers.get(ev.pointerId);
        if (!touch) return;

        // Dois dedos: rolar (com inercia) ou pinca (Ctrl+roda = zoom)
        if (this.#touchPointers.size === 2) {
          touch.lastX = ev.clientX;
          touch.lastY = ev.clientY;
          const [first, second] = Array.from(this.#touchPointers.values());
          const centerX = (first.lastX + second.lastX) / 2;
          const centerY = (first.lastY + second.lastY) / 2;
          const distance = Math.hypot(first.lastX - second.lastX, first.lastY - second.lastY);

          if (!this.#gestureMode) {
            const pan = Math.hypot(centerX - this.#twoFingerOriginX, centerY - this.#twoFingerOriginY);
            const spread = Math.abs(distance - this.#pinchStartDistance);
            if (pan < GESTURE_DECIDE_PX && spread < GESTURE_DECIDE_PX * 2) return;
            this.#twoFingerHasMoved = true;
            this.#gestureMode = spread > pan ? 'pinch' : 'scroll';
            if (this.#gestureMode === 'pinch') {
              // O zoom ancora no cursor: leva-o para onde a pinca comecou.
              const center = coordsFromPoint(this.#twoFingerOriginX, this.#twoFingerOriginY);
              this.sendInputAction('mouse_move', { normX: center.normX, normY: center.normY }, now, false);
              this.sendInputAction('key_down', { code: 'ControlLeft' }, now, true);
              this.#pinchCtrlDown = true;
            }
          }

          if (this.#gestureMode === 'pinch') {
            if (now - this.#lastMoveSentAtMs >= 16) {
              const deltaY = Math.round((distance - this.#pinchLastDistance) * PINCH_GAIN);
              if (deltaY !== 0) {
                this.#lastMoveSentAtMs = now;
                this.#pinchLastDistance = distance;
                this.sendInputAction('mouse_wheel', { deltaX: 0, deltaY }, now, false);
              }
            }
            return;
          }

          this.#recordScrollSample(now, centerX, centerY);
          if (now - this.#lastMoveSentAtMs >= 16) {
            this.#lastMoveSentAtMs = now;
            const distX = centerX - this.#twoFingerScrollStartX;
            const distY = centerY - this.#twoFingerScrollStartY;
            this.#twoFingerScrollStartX = centerX;
            this.#twoFingerScrollStartY = centerY;
            this.#sendScroll(distX, distY, now);
          }
          return;
        }

        // Dedo que sobrou de um gesto de 2 dedos: so acompanha, nunca arrasta.
        if (touch.gestureConsumed) {
          touch.lastX = ev.clientX;
          touch.lastY = ev.clientY;
          this.#pendingFlingSamples = null; // o dedo que ficou se mexeu: sem inercia
          return;
        }

        // Single finger
        touch.lastX = ev.clientX;
        touch.lastY = ev.clientY;
        touch.normX = normX;
        touch.normY = normY;

        const dist = Math.hypot(ev.clientX - touch.startX, ev.clientY - touch.startY);
        if (dist > TOUCH_SLOP_PX || touch.hasMoved) {
          touch.hasMoved = true;
          if (touch.longPressTimer) {
            clearTimeout(touch.longPressTimer);
            touch.longPressTimer = null;
          }

          if (!touch.isDragging && !touch.isRightClick) {
            // Pressiona onde o dedo TOCOU, nao onde ele esta agora: antes o
            // botao descia ja deslocado e arrastar janela, selecionar texto ou
            // mover slider comecava fora do lugar.
            touch.isDragging = true;
            this.#clearPendingMove();
            this.#pressedMouseButtons.add('left');
            this.sendInputAction('mouse_move', { normX: touch.startNormX, normY: touch.startNormY }, now, false);
            this.sendInputAction('mouse_down', { button: 'left', normX: touch.startNormX, normY: touch.startNormY }, now, true);
            this.#lastMoveSentAtMs = 0; // o primeiro trecho do arrasto sai na hora
          }

          this.#sendMovePaced(normX, normY, now);
        }
        return;
      }

      // Mouse. Apertar/soltar um botao enquanto OUTRO ja esta apertado nao gera
      // pointerdown/pointerup (spec de Pointer Events, "chorded buttons"): chega
      // como pointermove com ev.button >= 0. Sem isto o segundo botao se perdia
      // e podia ficar preso no PC.
      if (typeof ev.button === 'number' && ev.button >= 0 && BUTTON_MAP[ev.button]) {
        const button = BUTTON_MAP[ev.button];
        const isDown = (Number(ev.buttons) & BUTTON_BITS[ev.button]) !== 0;
        if (isDown !== this.#pressedMouseButtons.has(button)) {
          this.#clearPendingMove();
          if (isDown) {
            this.#pressedMouseButtons.add(button);
          } else {
            this.#pressedMouseButtons.delete(button);
          }
          this.sendInputAction(isDown ? 'mouse_down' : 'mouse_up', { button, normX, normY }, now, true);
          return;
        }
      }

      this.#sendMovePaced(normX, normY, now);
    });

    videoElement.addEventListener('pointerup', (ev) => {
      ev.preventDefault();
      if (typeof videoElement.releasePointerCapture === 'function') {
        try {
          videoElement.releasePointerCapture(ev.pointerId);
        } catch {}
      }

      const { normX, normY } = coordsFromEvent(ev);
      const now = Date.now();

      if (ev.pointerType === 'touch') {
        const touch = this.#touchPointers.get(ev.pointerId);
        if (touch && touch.longPressTimer) {
          clearTimeout(touch.longPressTimer);
          touch.longPressTimer = null;
        }

        // Fim de gesto de 2 dedos; toque rapido parado = clique direito
        if (this.#touchPointers.size === 2) {
          if (!this.#twoFingerHasMoved && (now - this.#twoFingerStartTime < 350)) {
            this.sendInputAction('mouse_move', { normX, normY }, now, false);
            this.sendInputAction('mouse_down', { button: 'right', normX, normY }, now, true);
            setTimeout(() => {
              this.sendInputAction('mouse_up', { button: 'right', normX, normY }, Date.now(), true);
            }, 30);
          }
          this.#touchPointers.delete(ev.pointerId);
          this.#endTwoFingerGesture(now, true);
          return;
        }

        if (touch && touch.gestureConsumed) {
          this.#touchPointers.delete(ev.pointerId);
          if (this.#touchPointers.size === 0 && this.#pendingFlingSamples) {
            const samples = this.#pendingFlingSamples;
            this.#pendingFlingSamples = null;
            this.#startFling(now, samples);
          }
          return;
        }

        if (touch) {
          this.#clearPendingMove();
          if (touch.isDragging) {
            // Drag release
            this.sendInputAction('mouse_up', { button: 'left', normX, normY }, now, true);
            this.#pressedMouseButtons.delete('left');
          } else if (!touch.isRightClick && !touch.hasMoved) {
            // Toque simples -> clique esquerdo onde o dedo pousou
            // (Fora de #pressedMouseButtons: a limpeza logo abaixo soltaria o
            // botao na hora e o mouse_up agendado sairia duplicado.)
            const tap = this.#resolveTapPosition(touch.startX, touch.startY, touch.startNormX, touch.startNormY, now);
            this.sendInputAction('mouse_move', { normX: tap.normX, normY: tap.normY }, now, false);
            this.sendInputAction('mouse_down', { button: 'left', normX: tap.normX, normY: tap.normY }, now, true);
            setTimeout(() => {
              this.sendInputAction('mouse_up', { button: 'left', normX: tap.normX, normY: tap.normY }, Date.now(), true);
            }, 30);
          }
          this.#touchPointers.delete(ev.pointerId);
        }

        if (this.#touchPointers.size === 0 && this.#pressedMouseButtons.size > 0) {
          for (const btn of Array.from(this.#pressedMouseButtons)) {
            this.sendInputAction('mouse_up', { button: btn }, Date.now(), true);
          }
          this.#pressedMouseButtons.clear();
        }
        return;
      }

      // Mouse
      this.#clearPendingMove();
      const button = BUTTON_MAP[ev.button] || 'left';
      this.#pressedMouseButtons.delete(button);
      if (this.#pointerLocked) {
        this.#flushRelativeMove(now);
        this.sendInputAction('mouse_up', { button }, now, true);
        return;
      }
      this.sendInputAction('mouse_up', { button, normX, normY }, now, true);
    });

    const handlePointerReleaseOrCancel = (ev) => {
      if (typeof videoElement.releasePointerCapture === 'function' && ev?.pointerId) {
        try {
          videoElement.releasePointerCapture(ev.pointerId);
        } catch {}
      }

      const touch = ev?.pointerId ? this.#touchPointers.get(ev.pointerId) : null;
      if (touch && this.#touchPointers.size === 2) {
        this.#touchPointers.delete(ev.pointerId);
        this.#endTwoFingerGesture(Date.now(), false);
        return;
      }
      if (touch) {
        if (touch.gestureConsumed) this.#pendingFlingSamples = null; // cancelado: sem inercia
        if (touch.longPressTimer) clearTimeout(touch.longPressTimer);
        if (touch.isDragging) {
          this.sendInputAction('mouse_up', { button: 'left', normX: touch.normX, normY: touch.normY }, Date.now(), true);
          this.#pressedMouseButtons.delete('left');
        }
        this.#touchPointers.delete(ev.pointerId);
      }

      if (this.#touchPointers.size === 0 && this.#pressedMouseButtons.size > 0) {
        for (const btn of Array.from(this.#pressedMouseButtons)) {
          this.sendInputAction('mouse_up', { button: btn }, Date.now(), true);
        }
        this.#pressedMouseButtons.clear();
      }
    };

    videoElement.addEventListener('pointercancel', handlePointerReleaseOrCancel);
    videoElement.addEventListener('lostpointercapture', handlePointerReleaseOrCancel);

    // Rede de seguranca para quando o dedo/botao e solto FORA do video sem
    // captura. Eventos do proprio video ja foram tratados acima: sem este
    // filtro o pointerup/touchend que sobe ate a janela soltava o botao na hora
    // e o mouse_up agendado do toque saia duplicado.
    const handleGlobalRelease = (ev) => {
      if (ev && ev.target === videoElement) return;
      if (this.#pressedMouseButtons.size > 0) {
        for (const btn of Array.from(this.#pressedMouseButtons)) {
          this.sendInputAction('mouse_up', { button: btn }, Date.now(), true);
        }
        this.#pressedMouseButtons.clear();
      }
      if (ev?.pointerId && this.#touchPointers.has(ev.pointerId)) {
        const touch = this.#touchPointers.get(ev.pointerId);
        if (touch?.longPressTimer) clearTimeout(touch.longPressTimer);
        this.#touchPointers.delete(ev.pointerId);
      }
    };

    win.addEventListener('pointerup', handleGlobalRelease);
    win.addEventListener('touchend', handleGlobalRelease);
    win.addEventListener('touchcancel', handleGlobalRelease);

    videoElement.addEventListener('click', (ev) => {
      ev.preventDefault();
    });

    videoElement.addEventListener('contextmenu', (ev) => {
      if (this.#enabled && this.#isSessionConnected()) {
        ev.preventDefault();
      }
    });

    videoElement.addEventListener('wheel', (ev) => {
      if (!this.#enabled || !this.#isSessionConnected()) return;
      ev.preventDefault();
      this.#stopFling();

      const { deltaX, deltaY } = computeWheelDelta(ev);
      if (deltaX !== 0 || deltaY !== 0) {
        this.#flushDeferredModifiers(ev, Date.now()); // Alt+roda

        this.sendInputAction('mouse_wheel', { deltaX, deltaY }, Date.now(), false);
      }
    }, { passive: false });

    win.addEventListener('keydown', (ev) => {
      if (!this.#enabled || !this.#isSessionConnected()) return;
      if (ev.target && (ev.target.tagName === 'INPUT' || ev.target.tagName === 'SELECT')) return;
      ev.preventDefault();
      const now = Date.now();

      if (!this.#keyboardLocked && DEFERRED_MODIFIERS.has(ev.code)) {
        // Retido (ver DEFERRED_MODIFIERS). Repeticoes do modificador nao
        // fazem falta ao Windows.
        if (!ev.repeat) this.#deferredModifiers.add(ev.code);
        return;
      }

      // Outra tecla com Alt/Meta seguro: o atalho e para o PC.
      this.#flushDeferredModifiers(ev, now);
      // Repeticoes tambem vao: o Windows NAO repete sozinho uma tecla injetada
      // por SendInput (quem repete e o teclado fisico). Sem isto, segurar
      // Backspace/setas no Chromebook agia uma vez so.
      this.sendInputAction('key_down', { code: ev.code }, now, true);
    });

    win.addEventListener('keyup', (ev) => {
      if (!this.#isSessionConnected()) return;
      if (ev.target && (ev.target.tagName === 'INPUT' || ev.target.tagName === 'SELECT')) return;
      ev.preventDefault();
      const now = Date.now();

      if (this.#deferredModifiers.delete(ev.code)) {
        // Alt/Meta apertado e solto sozinho dentro da pagina: foi intencional
        // (ex.: Alt para abrir o menu do app). Vai inteiro para o PC.
        if (this.#enabled) {
          this.sendInputAction('key_down', { code: ev.code }, now, true);
          this.sendInputAction('key_up', { code: ev.code }, now, true);
        }
        return;
      }

      this.sendInputAction('key_up', { code: ev.code }, now, true);
    });

    win.addEventListener('blur', () => {
      this.handleFocusLoss(Date.now());
    });

    doc.addEventListener('visibilitychange', () => {
      if (doc.hidden) {
        this.handleFocusLoss(Date.now());
      }
    });
  }
}
