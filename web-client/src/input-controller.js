import { computeNormalizedVideoCoordinates } from './input-coordinates.js';

const BUTTON_MAP = {
  0: 'left',
  1: 'middle',
  2: 'right'
};

export class RemoteInputController {
  #getSessionToken;
  #isSessionConnected;
  #signaling;
  #onAckStats;
  #onModeChange;
  #dataChannel = null;
  #enabled = true;
  #seq = 0;
  #lastMoveSentAtMs = 0;

  constructor({
    getSessionToken,
    isSessionConnected,
    signaling,
    onAckStats = null,
    onModeChange = null
  }) {
    this.#getSessionToken = getSessionToken;
    this.#isSessionConnected = isSessionConnected;
    this.#signaling = signaling;
    this.#onAckStats = onAckStats;
    this.#onModeChange = onModeChange;
  }

  get isEnabled() {
    return this.#enabled;
  }

  get transportName() {
    return this.#dataChannel && this.#dataChannel.readyState === 'open'
      ? 'RTCDataChannel'
      : 'WebSocket';
  }

  setDataChannel(channel) {
    this.#dataChannel = channel || null;
    if (this.#dataChannel) {
      this.#dataChannel.onmessage = (event) => {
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

  sendInputAction(action, fields = {}, nowMs = Date.now()) {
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
      clientTimestampMs: nowMs,
      action,
      ...fields
    };

    if (this.#dataChannel && this.#dataChannel.readyState === 'open') {
      try {
        this.#dataChannel.send(JSON.stringify(payload));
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
    return this.sendInputAction('release_all', {}, nowMs);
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

    const coordsFromEvent = (ev) =>
      computeNormalizedVideoCoordinates(
        ev.clientX,
        ev.clientY,
        videoElement.getBoundingClientRect(),
        videoElement.videoWidth,
        videoElement.videoHeight
      );

    videoElement.addEventListener('pointermove', (ev) => {
      ev.preventDefault();
      if (!this.#enabled || !this.#isSessionConnected()) return;
      const now = Date.now();
      if (now - this.#lastMoveSentAtMs < 8) return; // Cap to ~120 Hz
      this.#lastMoveSentAtMs = now;
      const { normX, normY } = coordsFromEvent(ev);
      this.sendInputAction('mouse_move', { normX, normY }, now);
    });

    videoElement.addEventListener('pointerdown', (ev) => {
      videoElement.focus?.();
      ev.preventDefault();
      if (typeof videoElement.setPointerCapture === 'function') {
        try {
          videoElement.setPointerCapture(ev.pointerId);
        } catch {}
      }
      if (!this.#enabled || !this.#isSessionConnected()) return;
      const button = BUTTON_MAP[ev.button];
      if (!button) return;
      const { normX, normY } = coordsFromEvent(ev);
      this.sendInputAction('mouse_down', { button, normX, normY }, Date.now());
    });

    videoElement.addEventListener('pointerup', (ev) => {
      ev.preventDefault();
      if (typeof videoElement.releasePointerCapture === 'function') {
        try {
          videoElement.releasePointerCapture(ev.pointerId);
        } catch {}
      }
      if (!this.#isSessionConnected()) return;
      const button = BUTTON_MAP[ev.button];
      if (!button) return;
      const { normX, normY } = coordsFromEvent(ev);
      this.sendInputAction('mouse_up', { button, normX, normY }, Date.now());
    });

    videoElement.addEventListener('pointercancel', (ev) => {
      if (typeof videoElement.releasePointerCapture === 'function') {
        try {
          videoElement.releasePointerCapture(ev.pointerId);
        } catch {}
      }
      this.sendReleaseAll();
    });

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
      const deltaX = Math.round(ev.deltaX);
      const deltaY = Math.round(-ev.deltaY);
      this.sendInputAction('mouse_wheel', { deltaX, deltaY }, Date.now());
    }, { passive: false });

    win.addEventListener('keydown', (ev) => {
      if (!this.#enabled || !this.#isSessionConnected()) return;
      if (ev.target && (ev.target.tagName === 'INPUT' || ev.target.tagName === 'SELECT')) return;
      if (ev.repeat) return;
      ev.preventDefault();
      this.sendInputAction('key_down', { code: ev.code }, Date.now());
    });

    win.addEventListener('keyup', (ev) => {
      if (!this.#isSessionConnected()) return;
      if (ev.target && (ev.target.tagName === 'INPUT' || ev.target.tagName === 'SELECT')) return;
      ev.preventDefault();
      this.sendInputAction('key_up', { code: ev.code }, Date.now());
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
