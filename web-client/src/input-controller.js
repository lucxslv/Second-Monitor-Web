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
  #lastTimestampSentAtMs = 0;
  #pressedMouseButtons = new Set();
  #touchPointers = new Map();
  #twoFingerScrollStartX = 0;
  #twoFingerScrollStartY = 0;
  #twoFingerStartTime = 0;
  #twoFingerHasMoved = false;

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
    this.#pressedMouseButtons.clear();
    for (const t of this.#touchPointers.values()) {
      if (t.longPressTimer) clearTimeout(t.longPressTimer);
    }
    this.#touchPointers.clear();
    return this.sendInputAction('release_all', {}, nowMs, true);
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

    videoElement.addEventListener('pointerdown', (ev) => {
      videoElement.focus?.();
      ev.preventDefault();
      if (!this.#enabled || !this.#isSessionConnected()) return;

      if (typeof videoElement.setPointerCapture === 'function') {
        try {
          videoElement.setPointerCapture(ev.pointerId);
        } catch {}
      }

      const { normX, normY } = coordsFromEvent(ev);
      const now = Date.now();

      if (ev.pointerType === 'touch') {
        const touchInfo = {
          pointerId: ev.pointerId,
          startX: ev.clientX,
          startY: ev.clientY,
          lastX: ev.clientX,
          lastY: ev.clientY,
          normX,
          normY,
          startTime: now,
          hasMoved: false,
          isDragging: false,
          isRightClick: false,
          longPressTimer: null
        };

        // Long press detection for right-click (> 500ms without moving)
        touchInfo.longPressTimer = setTimeout(() => {
          if (!touchInfo.hasMoved && this.#touchPointers.has(ev.pointerId) && this.#touchPointers.size === 1) {
            touchInfo.isRightClick = true;
            this.sendInputAction('mouse_move', { normX: touchInfo.normX, normY: touchInfo.normY }, Date.now(), false);
            this.sendInputAction('mouse_down', { button: 'right', normX: touchInfo.normX, normY: touchInfo.normY }, Date.now(), true);
            setTimeout(() => {
              this.sendInputAction('mouse_up', { button: 'right', normX: touchInfo.normX, normY: touchInfo.normY }, Date.now(), true);
            }, 30);
          }
        }, 500);

        this.#touchPointers.set(ev.pointerId, touchInfo);

        if (this.#touchPointers.size === 2) {
          for (const t of this.#touchPointers.values()) {
            if (t.longPressTimer) {
              clearTimeout(t.longPressTimer);
              t.longPressTimer = null;
            }
          }
          const touches = Array.from(this.#touchPointers.values());
          this.#twoFingerScrollStartX = (touches[0].lastX + touches[1].lastX) / 2;
          this.#twoFingerScrollStartY = (touches[0].lastY + touches[1].lastY) / 2;
          this.#twoFingerStartTime = now;
          this.#twoFingerHasMoved = false;
        }
        return;
      }

      // Mouse / stylus
      const button = BUTTON_MAP[ev.button] || 'left';
      this.#pressedMouseButtons.add(button);
      this.sendInputAction('mouse_down', { button, normX, normY }, now, true);
    });

    videoElement.addEventListener('pointermove', (ev) => {
      ev.preventDefault();
      if (!this.#enabled || !this.#isSessionConnected()) return;

      const now = Date.now();
      const { normX, normY } = coordsFromEvent(ev);

      if (ev.pointerType === 'touch') {
        const touch = this.#touchPointers.get(ev.pointerId);
        if (!touch) return;

        // Two-finger scroll
        if (this.#touchPointers.size === 2) {
          touch.lastX = ev.clientX;
          touch.lastY = ev.clientY;
          const touches = Array.from(this.#touchPointers.values());
          const currentCenterX = (touches[0].lastX + touches[1].lastX) / 2;
          const currentCenterY = (touches[0].lastY + touches[1].lastY) / 2;

          const distY = currentCenterY - this.#twoFingerScrollStartY;
          const distX = currentCenterX - this.#twoFingerScrollStartX;

          if (Math.abs(distY) > 5 || Math.abs(distX) > 5) {
            this.#twoFingerHasMoved = true;
            if (now - this.#lastMoveSentAtMs >= 16) {
              this.#lastMoveSentAtMs = now;
              const deltaY = Math.round(distY * 4.5);
              const deltaX = Math.round(-distX * 4.5);
              this.#twoFingerScrollStartX = currentCenterX;
              this.#twoFingerScrollStartY = currentCenterY;
              this.sendInputAction('mouse_wheel', { deltaX, deltaY }, now, false);
            }
          }
          return;
        }

        // Single finger
        touch.lastX = ev.clientX;
        touch.lastY = ev.clientY;
        touch.normX = normX;
        touch.normY = normY;

        const dist = Math.hypot(ev.clientX - touch.startX, ev.clientY - touch.startY);
        if (dist > 22) {
          touch.hasMoved = true;
          if (touch.longPressTimer) {
            clearTimeout(touch.longPressTimer);
            touch.longPressTimer = null;
          }

          if (now - this.#lastMoveSentAtMs < 14) return; // ~70 Hz pacing
          this.#lastMoveSentAtMs = now;

          if (!touch.isDragging && !touch.isRightClick) {
            touch.isDragging = true;
            this.#pressedMouseButtons.add('left');
            this.sendInputAction('mouse_down', { button: 'left', normX, normY }, now, true);
          }

          const includeTimestamp = (now - this.#lastTimestampSentAtMs >= 500);
          if (includeTimestamp) this.#lastTimestampSentAtMs = now;
          this.sendInputAction('mouse_move', { normX, normY }, now, includeTimestamp);
        }
        return;
      }

      // Mouse
      if (now - this.#lastMoveSentAtMs < 14) return;
      this.#lastMoveSentAtMs = now;
      const includeTimestamp = (now - this.#lastTimestampSentAtMs >= 500);
      if (includeTimestamp) this.#lastTimestampSentAtMs = now;
      this.sendInputAction('mouse_move', { normX, normY }, now, includeTimestamp);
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

        // Two-finger tap detection (Right Click)
        if (this.#touchPointers.size === 2) {
          if (!this.#twoFingerHasMoved && (now - this.#twoFingerStartTime < 350)) {
            this.sendInputAction('mouse_move', { normX, normY }, now, false);
            this.sendInputAction('mouse_down', { button: 'right', normX, normY }, now, true);
            setTimeout(() => {
              this.sendInputAction('mouse_up', { button: 'right', normX, normY }, Date.now(), true);
            }, 30);
          }
          this.#touchPointers.delete(ev.pointerId);
          return;
        }

        if (touch) {
          if (touch.isDragging) {
            // Drag release
            this.sendInputAction('mouse_up', { button: 'left', normX, normY }, now, true);
            this.#pressedMouseButtons.delete('left');
          } else if (!touch.isRightClick && !touch.hasMoved) {
            // Single tap -> Clean Left Click!
            this.sendInputAction('mouse_move', { normX, normY }, now, false);
            this.#pressedMouseButtons.add('left');
            this.sendInputAction('mouse_down', { button: 'left', normX, normY }, now, true);
            setTimeout(() => {
              this.sendInputAction('mouse_up', { button: 'left', normX, normY }, Date.now(), true);
              this.#pressedMouseButtons.delete('left');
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
      const button = BUTTON_MAP[ev.button] || 'left';
      this.#pressedMouseButtons.delete(button);
      this.sendInputAction('mouse_up', { button, normX, normY }, now, true);
    });

    const handlePointerReleaseOrCancel = (ev) => {
      if (typeof videoElement.releasePointerCapture === 'function' && ev?.pointerId) {
        try {
          videoElement.releasePointerCapture(ev.pointerId);
        } catch {}
      }

      const touch = ev?.pointerId ? this.#touchPointers.get(ev.pointerId) : null;
      if (touch) {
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

    const handleGlobalRelease = (ev) => {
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

      let scale = 1.0;
      if (ev.deltaMode === 1) { // Line delta
        scale = 120.0;
      } else if (ev.deltaMode === 2) { // Page delta
        scale = 360.0;
      } else { // Pixel delta (touchpad two-finger scroll)
        scale = 3.5;
      }

      const deltaX = Math.round(ev.deltaX * scale);
      const deltaY = Math.round(-ev.deltaY * scale);
      if (deltaX !== 0 || deltaY !== 0) {
        this.sendInputAction('mouse_wheel', { deltaX, deltaY }, Date.now(), false);
      }
    }, { passive: false });

    win.addEventListener('keydown', (ev) => {
      if (!this.#enabled || !this.#isSessionConnected()) return;
      if (ev.target && (ev.target.tagName === 'INPUT' || ev.target.tagName === 'SELECT')) return;
      if (ev.repeat) return;
      ev.preventDefault();
      this.sendInputAction('key_down', { code: ev.code }, Date.now(), true);
    });

    win.addEventListener('keyup', (ev) => {
      if (!this.#isSessionConnected()) return;
      if (ev.target && (ev.target.tagName === 'INPUT' || ev.target.tagName === 'SELECT')) return;
      ev.preventDefault();
      this.sendInputAction('key_up', { code: ev.code }, Date.now(), true);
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
