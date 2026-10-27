import { ClientStateMachine, SessionStates } from './state-machine.js';
import { SignalingClient } from './signaling-client.js';
import { WebRtcReceiver } from './webrtc-receiver.js';
import { parseWebRtcStatsReport } from './metrics-collector.js';
import { RemoteInputController } from './input-controller.js';
import {
  buildStartSessionPayload,
  buildClientMetricsPayload,
  determineIceTransportPolicy,
  shouldPerformIceRestart,
  buildAuthPayload,
  savePairedToken,
  loadPairedToken,
  clearPairedToken
} from './session-builder.js';

const stateMachine = new ClientStateMachine();
const signaling = new SignalingClient();

const els = {
  stateBadge: document.getElementById('state-badge'),
  pinInput: document.getElementById('pin-input'),
  rememberCheckbox: document.getElementById('remember-device-checkbox'),
  connectBtn: document.getElementById('connect-btn'),
  shortcutsBtn: document.getElementById('shortcuts-btn'),
  closeShortcutsBtn: document.getElementById('close-shortcuts-btn'),
  shortcutsModal: document.getElementById('shortcuts-modal'),
  offlineBanner: document.getElementById('offline-banner'),
  pairingBar: document.querySelector('.pairing-bar'),
  startStreamBtn: document.getElementById('start-stream-btn'),
  settingsToggleBtn: document.getElementById('settings-toggle-btn'),
  toggleInputBtn: document.getElementById('toggle-input-btn'),
  endSessionBtn: document.getElementById('end-session-btn'),
  fullscreenBtn: document.getElementById('fullscreen-btn'),
  displaySelect: document.getElementById('display-select'),
  placementSelect: document.getElementById('placement-select'),
  resolutionSelect: document.getElementById('resolution-select'),
  fpsSelect: document.getElementById('fps-select'),
  sessionControls: document.getElementById('session-controls'),
  errorBanner: document.getElementById('error-banner'),
  video: document.getElementById('remote-video'),
  mCapture: document.getElementById('m-capture'),
  mEncode: document.getElementById('m-encode'),
  mTransport: document.getElementById('m-transport'),
  rtcWarning: document.getElementById('rtc-warning'),
  mDecode: document.getElementById('m-decode'),
  mRender: document.getElementById('m-render'),
  mInput: document.getElementById('m-input'),
  mAgent: document.getElementById('m-agent')
};

let sessionToken = null;
let iceServers = [];
let iceTransportPolicy = 'all';
let statsTimer = null;
let prevStatsSample = null;
let consecutiveStallTicks = 0;
let linkStallTicks = 0;
let avisoStallExibido = false;

// Banner persistente de estado do caminho de video (P2P x TURN).
// Nao confundir com showError (toast transitório): este aviso fica ate o
// estado mudar, porque explica um estado, nao um evento.
function mostrarAvisoRtc(texto, tipo) {
  if (!els.rtcWarning) return;
  els.rtcWarning.textContent = texto;
  els.rtcWarning.className = 'rtc-warning visivel' + (tipo === 'ok' ? ' ok' : '');
  els.rtcWarning.style.display = 'block';
}

function esconderAvisoRtc() {
  if (!els.rtcWarning) return;
  els.rtcWarning.style.display = 'none';
  els.rtcWarning.className = 'rtc-warning';
}

function setStreamingUi(isStreaming) {
  if (els.video) {
    els.video.classList.toggle('streaming', Boolean(isStreaming));
  }
  if (els.sessionControls) {
    els.sessionControls.dataset.streaming = isStreaming ? 'true' : 'false';
    if (!isStreaming) {
      els.sessionControls.classList.remove('show-settings');
      if (els.settingsToggleBtn) {
        els.settingsToggleBtn.textContent = '⚙ Ajustar';
      }
      if (els.startStreamBtn) {
        els.startStreamBtn.textContent = 'Iniciar Transmissão';
      }
    }
  }
}

let lastInputUiUpdateMs = 0;
function updateInputUi(enabled, stats = null) {
  if (stats) {
    const now = Date.now();
    if (now - lastInputUiUpdateMs < 500) {
      return;
    }
    lastInputUiUpdateMs = now;
  }

  if (els.toggleInputBtn) {
    els.toggleInputBtn.textContent = enabled ? 'Controle: Ativo' : 'Controle: Visualização';
    els.toggleInputBtn.dataset.enabled = String(enabled);
  }
  if (els.mInput) {
    if (!enabled) {
      els.mInput.textContent = 'Somente Visualização (bloqueado)';
    } else if (stats) {
      els.mInput.textContent = `${stats.transport} | RTT: ${stats.rttMs ?? '-'} ms | Injeção: ${stats.processDurationMs ?? '-'} ms`;
    } else {
      els.mInput.textContent = `Ativo (${inputController.transportName})`;
    }
  }
}

const inputController = new RemoteInputController({
  getSessionToken: () => sessionToken,
  isSessionConnected: () => stateMachine.state === SessionStates.Connected || stateMachine.state === SessionStates.Recovering,
  signaling,
  onAckStats: (stats) => updateInputUi(inputController.isEnabled, stats),
  onModeChange: (enabled) => updateInputUi(enabled)
});

inputController.attachToDom(els.video);

if (els.video) {
  try {
    els.video.disablePictureInPicture = true;
    els.video.defaultMuted = true;
    els.video.muted = true;
    els.video.playsInline = true;
  } catch {}
  els.video.addEventListener('pause', () => {
    if (stateMachine.state === SessionStates.Connected) {
      els.video.play().catch(() => {});
    }
  });
}

const receiver = new WebRtcReceiver(els.video, {
  onLocalCandidate: (cand) => {
    if (!sessionToken) return;
    signaling.send({
      type: 'ice_candidate',
      sessionToken,
      candidate: cand.candidate,
      sdpMid: cand.sdpMid,
      sdpMLineIndex: cand.sdpMLineIndex
    });
  },
  onConnectionState: (rtcState) => {
    if (rtcState === 'connected') {
      esconderAvisoRtc();
      setStreamingUi(true);
      stateMachine.transitionTo(SessionStates.Connected, 'Media stream established');
      updateInputUi(inputController.isEnabled);
      // Relay (TURN) e o caminho quando o P2P direto nao atravessa NAT cruzado.
      // Sinaliza: funciona, mas a latencia sera um pouco maior que a local.
      setTimeout(() => {
        if (typeof receiver?.getSelectedCandidateType === 'function') {
          receiver.getSelectedCandidateType().then((tipo) => {
            if (stateMachine.state === SessionStates.Connected && tipo === 'relay') {
              mostrarAvisoRtc('V\u00eddeo chegando via TURN (relay Cloudflare) \u2014 lat\u00eancia um pouco maior que P2P direto.', 'ok');
            }
          }).catch(() => {});
        }
      }, 1500);
    } else if (rtcState === 'disconnected') {
      inputController.sendReleaseAll();
      stateMachine.transitionTo(SessionStates.Recovering, 'Transient disconnect; waiting grace period');
    } else if (rtcState === 'failed') {
      inputController.sendReleaseAll();
      stateMachine.transitionTo(SessionStates.Failed, 'WebRTC connection failed');
      // Antes deste aviso, a tela ficava simplesmente preta — "sem sinal de
      // vida". Agora o motivo e o caminho ficam claros para quem usa.
      mostrarAvisoRtc(
        'A conex\u00e3o de v\u00eddeo (P2P) falhou: n\u00e3o h\u00e1 caminho direto entre este dispositivo e o host pela internet. ' +
        'No host, abra o painel \u2192 aba Remoto \u2192 configure o TURN Cloudflare (gr\u00e1tis at\u00e9 1.000 GB/m\u00eas) e reconecte.',
        'erro'
      );
    }
  },
  onDataChannel: (channel) => {
    inputController.setDataChannel(channel);
    channel.onopen = () => updateInputUi(inputController.isEnabled);
    channel.onclose = () => {
      inputController.setDataChannel(null);
      updateInputUi(inputController.isEnabled);
    };
  }
});

stateMachine.onChange((newState, _prev, reason) => {
  els.stateBadge.textContent = newState;
  els.stateBadge.dataset.state = newState;
  if (reason && (newState === SessionStates.Failed || newState === SessionStates.Revoked)) {
    showError(`${newState}: ${reason}`);
  }
  if (els.offlineBanner) {
    const isOffline = newState === SessionStates.Recovering;
    els.offlineBanner.hidden = !isOffline;
    els.offlineBanner.style.display = isOffline ? 'block' : 'none';
  }
});

function showError(msg) {
  if (els.errorBanner) {
    els.errorBanner.textContent = msg;
    els.errorBanner.hidden = !msg;
    els.errorBanner.style.display = msg ? 'block' : 'none';
  }
}

signaling.on('auth_response', (msg) => {
  if (!msg.success) {
    if (msg.errorCode === 'UNAUTHORIZED' || msg.errorCode === 'INVALID_PIN') {
      clearPairedToken();
      if (els.pinInput) {
        els.pinInput.value = '';
        els.pinInput.placeholder = 'PIN (6 dígitos)';
      }
      if (els.pairingBar) {
        els.pairingBar.hidden = false;
        els.pairingBar.style.display = 'flex';
      }
    }
    stateMachine.transitionTo(SessionStates.Disconnected, msg.message);
    showError(`${msg.errorCode || 'AUTH_ERROR'}: ${msg.message} (aguarde ${msg.retryAfterSeconds || 0}s)`);
    return;
  }

  showError('');
  sessionToken = msg.sessionToken;
  iceServers = msg.iceServers || [];
  iceTransportPolicy = msg.iceTransportPolicy || 'all';

  if (msg.pairedToken) {
    savePairedToken(msg.pairedToken);
  }

  if (els.pairingBar) {
    els.pairingBar.hidden = true;
    els.pairingBar.style.display = 'none';
  }
  if (els.offlineBanner) {
    els.offlineBanner.hidden = true;
    els.offlineBanner.style.display = 'none';
  }

  if (typeof msg.inputEnabled === 'boolean') {
    inputController.setEnabled(msg.inputEnabled, false);
  }

  els.displaySelect.innerHTML = '';
  if (msg.virtualDisplaySupported) {
    const vOpt = document.createElement('option');
    vOpt.value = 'virtual';
    vOpt.textContent = `➕ Monitor Virtual Estendido (${msg.virtualDisplayDriverName || 'IDD'})`;
    vOpt.selected = true;
    els.displaySelect.appendChild(vOpt);
  }

  for (const d of msg.displays || []) {
    const opt = document.createElement('option');
    opt.value = String(d.index);
    opt.textContent = `${d.name} (${d.width}×${d.height})${d.isPrimary ? ' [Principal]' : ''}`;
    if (!msg.virtualDisplaySupported && d.isPrimary) {
      opt.selected = true;
    }
    els.displaySelect.appendChild(opt);
  }

  // Auto-detect client screen resolution: default to comfortable 1366x768 for Chromebooks/laptops
  if (els.resolutionSelect) {
    const isChromebook = navigator.userAgent.includes('CrOS') || /Chromebook/i.test(navigator.userAgent);
    const screenWidth = window.screen ? Math.round(window.screen.width * (window.devicePixelRatio || 1)) : 1366;
    const screenHeight = window.screen ? Math.round(window.screen.height * (window.devicePixelRatio || 1)) : 768;

    if (isChromebook || screenWidth <= 1500 || screenHeight <= 850) {
      els.resolutionSelect.value = '1366x768';
    } else if (screenWidth >= 1920 && screenHeight >= 1080) {
      els.resolutionSelect.value = '1920x1080';
    } else if (screenWidth >= 1600) {
      els.resolutionSelect.value = '1600x900';
    } else {
      els.resolutionSelect.value = '1366x768';
    }
  }
  if (els.fpsSelect) {
    els.fpsSelect.value = '60';
  }

  setStreamingUi(false);
  updatePlacementVisibility();
  if (els.sessionControls) {
    els.sessionControls.hidden = false;
    els.sessionControls.style.display = 'flex';
  }
  stateMachine.transitionTo(SessionStates.Authorized, 'Session authorized');
});

function updatePlacementVisibility() {
  if (els.placementSelect) {
    els.placementSelect.hidden = els.displaySelect.value !== 'virtual';
  }
}

els.displaySelect.addEventListener('change', updatePlacementVisibility);

signaling.on('webrtc_offer', async (msg) => {
  try {
    const isRestart = shouldPerformIceRestart(msg);
    if (!isRestart) {
      setStreamingUi(true);
      stateMachine.transitionTo(SessionStates.Negotiating, 'Received SDP offer from Windows Agent');
    }
    if (typeof msg.inputEnabled === 'boolean') {
      inputController.setEnabled(msg.inputEnabled, false);
    }
    if (msg.virtualDisplayActive) {
      showError(''); // Clear error if virtual display activated cleanly
      if (els.mInput) {
        els.mInput.title = `Monitor Virtual Estendido Ativo: Display #${msg.activeDisplayIndex}`;
      }
    } else if (msg.virtualDisplayStatusMessage) {
      showError(`Info: ${msg.virtualDisplayStatusMessage}`);
    }
    const activeTransportPolicy = determineIceTransportPolicy(msg, iceTransportPolicy);
    const answerSdp = await receiver.handleOfferAndCreateAnswer(msg.sdp, iceServers, activeTransportPolicy, isRestart);
    signaling.send({
      type: 'webrtc_answer',
      sessionToken,
      sdp: answerSdp
    });
    startMetricsReporting();
  } catch (err) {
    stateMachine.transitionTo(SessionStates.Failed, err.message);
  }
});

signaling.on('quality_changed', (msg) => {
  if (els.mTransport && msg.profileName) {
    els.mTransport.title = `Qualidade Adaptativa: ${msg.profileName} (${msg.targetBitrateKbps} kbps, ${msg.targetFps} FPS) — ${msg.reason || ''}`;
  }
});

signaling.on('ice_candidate', async (msg) => {
  await receiver.addServerIceCandidate({
    candidate: msg.candidate,
    sdpMid: msg.sdpMid,
    sdpMLineIndex: msg.sdpMLineIndex
  });
});

signaling.on('input_ack', (msg) => {
  inputController.handleInputAck(msg, Date.now());
});

signaling.on('input_mode_changed', (msg) => {
  if (typeof msg.inputEnabled === 'boolean') {
    inputController.setEnabled(msg.inputEnabled, false);
  }
});

signaling.on('server_metrics', (msg) => {
  const m = msg.metrics;
  if (!m) return;
  els.mCapture.textContent = `${m.captureDurationMs?.toFixed(2) ?? '-'} ms (${m.width}×${m.height})`;
  els.mEncode.textContent = `${m.encodeDurationMs?.toFixed(2) ?? '-'} ms (${m.encodedFps ?? 0} FPS)`;
  els.mTransport.textContent = `RTT: ${m.rttMs ?? '-'} ms | Jitter: ${m.jitterMs ?? '-'} ms | Loss: ${m.packetsLost ?? 0} | ${m.bitrateKbps ?? 0} kbps`;
  els.mDecode.textContent = `Média: ${m.avgDecodeTimeMs ?? '-'} ms/quadro (${m.framesDecoded ?? 0} quadros)`;
  els.mRender.textContent = `${m.renderedFps ?? '-'} FPS (Drops: ${m.framesDropped ?? 0})`;
  els.mAgent.textContent = `CPU: ${m.agentCpuPercent ?? 0}% | RAM: ${m.agentMemoryMb ?? 0} MB`;
});

signaling.on('session_state', (msg) => {
  if (msg.state && SessionStates[msg.state]) {
    stateMachine.transitionTo(SessionStates[msg.state]);
  }
});

signaling.on('error', (msg) => {
  showError(`${msg.errorCode}: ${msg.message}`);
  if (msg.errorCode === 'UNAUTHORIZED') {
    clearPairedToken();
    if (els.pinInput) {
      els.pinInput.value = '';
      els.pinInput.placeholder = 'PIN (6 dígitos)';
    }
    if (els.pairingBar) {
      els.pairingBar.hidden = false;
      els.pairingBar.style.display = 'flex';
    }
    teardownClient(SessionStates.Revoked, msg.message);
  }
});

signaling.on('close', () => {
  if (stateMachine.state !== SessionStates.Disconnected) {
    teardownClient(SessionStates.Disconnected, 'Signaling connection closed');
  }
});

function startMetricsReporting() {
  stopMetricsReporting();
  prevStatsSample = null;
  consecutiveStallTicks = 0;
  linkStallTicks = 0;
  avisoStallExibido = false;
  statsTimer = setInterval(async () => {
    const pc = receiver.peerConnection;
    if (!pc || !sessionToken) return;
    try {
      const report = await pc.getStats();
      const { payload, nextSample } = parseWebRtcStatsReport(report.values(), prevStatsSample, Date.now());

      // Vigilancia ativa em Connected E Recovering: durante Recovering
      // (transport flapeou, ICE restart em andamento) o detector anterior
      // ficava DESARMADO — era exatamente quando mais precisava (sessao
      // congelada em producao com o contador parado no estado errado).
      const streamLive = stateMachine.state === SessionStates.Connected
        || stateMachine.state === SessionStates.Recovering;
      if (streamLive && prevStatsSample) {
        const packetsAreMoving = (payload.packetsReceived || 0) > (prevStatsSample.packetsReceived || 0);
        const decoderStuck = payload.renderedFps === 0 && payload.framesDecoded === prevStatsSample.framesDecoded;

        // Recuperacao de congelamento — cobre as duas patologias:
        // (a) link morto: pacotes param de chegar; (b) decoder morto: pacotes
        // chegam mas nada decodifica (18 drops em producao congelaram 9 min).
        // Nivel 1 (~5s): banner explicativo. Nivel 2 (~15s): reinicio nuclear
        // — recarrega a pagina; com dispositivo pareado a reconexao e imediata.
        if (decoderStuck || !packetsAreMoving) {
          linkStallTicks += 1;

          if (decoderStuck && packetsAreMoving) {
            consecutiveStallTicks += 1;
            if (consecutiveStallTicks >= 5) {
              console.warn('[WebRTC] Decoder stuck detected, requesting keyframe');
              consecutiveStallTicks = 0;
              signaling.send({
                type: 'request_keyframe',
                sessionToken
              });
            }
          }

          if (linkStallTicks === 5 && !avisoStallExibido) {
            avisoStallExibido = true;
            mostrarAvisoRtc(
              'Sem v\u00eddeo \u2014 o link/decoder travou (o host segue transmitindo). Tentando recuperar sozinho\u2026',
              'erro'
            );
          }

          if (linkStallTicks >= 15) {
            mostrarAvisoRtc(
              'Congelado por ~15 s \u2014 reiniciando a conex\u00e3o automaticamente\u2026',
              'erro'
            );
            setTimeout(() => location.reload(), 1500);
          }
        } else {
          consecutiveStallTicks = 0;
          linkStallTicks = 0;
          if (avisoStallExibido) {
            avisoStallExibido = false;
            esconderAvisoRtc();
          }
        }
      }

      prevStatsSample = nextSample;
      signaling.send(buildClientMetricsPayload(sessionToken, payload));
    } catch {
      // Ignore stats failure during teardown
    }
  }, 1000);
}

function stopMetricsReporting() {
  if (statsTimer) {
    clearInterval(statsTimer);
    statsTimer = null;
  }
}

function teardownClient(targetState, reason) {
  setStreamingUi(false);
  inputController.sendReleaseAll();
  inputController.setDataChannel(null);
  stopMetricsReporting();
  receiver.close();
  signaling.close();
  sessionToken = null;
  if (els.sessionControls) {
    els.sessionControls.hidden = true;
    els.sessionControls.style.display = 'none';
  }
  if (els.pairingBar) {
    els.pairingBar.hidden = false;
    els.pairingBar.style.display = 'flex';
  }
  stateMachine.transitionTo(targetState, reason);
}

async function performAuthentication({ pin, pairedToken, rememberDevice }) {
  try {
    showError('');
    stateMachine.transitionTo(SessionStates.Authenticating, 'Connecting to Windows Agent');
    const proto = window.location.protocol === 'https:' ? 'wss:' : 'ws:';
    const wsUrl = `${proto}//${window.location.host}/ws/signaling`;
    await signaling.connect(wsUrl);
    const clientName = navigator.userAgent.includes('CrOS') ? 'Chromebook-CrOS' : 'Browser-Client';
    const authPayload = buildAuthPayload({ pin, pairedToken, rememberDevice, clientName });
    signaling.send(authPayload);
  } catch {
    stateMachine.transitionTo(SessionStates.Disconnected, 'Failed to open WebSocket');
    showError('Não foi possível conectar ao Agente Windows.');
  }
}

els.connectBtn.addEventListener('click', async () => {
  const pin = els.pinInput.value.trim();
  if (pin.length !== 6) {
    showError('Informe o PIN de 6 dígitos exibido no Agente Windows.');
    return;
  }
  const remember = els.rememberCheckbox ? els.rememberCheckbox.checked : false;
  await performAuthentication({ pin, rememberDevice: remember });
});

els.startStreamBtn.addEventListener('click', () => {
  if (!sessionToken) return;

  if (els.sessionControls) {
    els.sessionControls.classList.remove('show-settings');
    if (els.settingsToggleBtn) {
      els.settingsToggleBtn.textContent = '⚙ Ajustar';
    }
  }
  setStreamingUi(true);

  const payload = buildStartSessionPayload({
    sessionToken,
    selectedDisplay: els.displaySelect.value,
    resolution: els.resolutionSelect.value,
    fps: Number(els.fpsSelect.value) || 30,
    placement: els.placementSelect ? els.placementSelect.value : 'Right',
    fallbackDisplayIndex: 0
  });

  signaling.send(payload);
});

if (els.settingsToggleBtn) {
  els.settingsToggleBtn.addEventListener('click', () => {
    if (els.sessionControls) {
      const isExpanded = els.sessionControls.classList.toggle('show-settings');
      els.settingsToggleBtn.textContent = isExpanded ? '✕ Fechar Ajustes' : '⚙ Ajustar';
      if (els.startStreamBtn) {
        els.startStreamBtn.textContent = isExpanded ? 'Aplicar Mudanças' : 'Iniciar Transmissão';
      }
    }
  });
}

if (els.toggleInputBtn) {
  els.toggleInputBtn.addEventListener('click', () => {
    inputController.setEnabled(!inputController.isEnabled, true);
  });
}

els.endSessionBtn.addEventListener('click', () => {
  if (sessionToken) {
    inputController.sendReleaseAll();
    signaling.send({ type: 'session_end', sessionToken });
  }
  teardownClient(SessionStates.Disconnected, 'Ended by user');
});

function toggleFullscreen() {
  if (!document.fullscreenElement) {
    if (els.video.requestFullscreen) {
      els.video.requestFullscreen().catch(() => {});
    }
  } else {
    if (document.exitFullscreen) {
      document.exitFullscreen().catch(() => {});
    }
  }
}

els.fullscreenBtn.addEventListener('click', toggleFullscreen);

function openShortcutsModal() {
  if (els.shortcutsModal) {
    els.shortcutsModal.hidden = false;
    els.shortcutsModal.classList.remove('hidden');
    els.shortcutsModal.style.display = 'flex';
  }
}

function closeShortcutsModal() {
  if (els.shortcutsModal) {
    els.shortcutsModal.hidden = true;
    els.shortcutsModal.classList.add('hidden');
    els.shortcutsModal.style.display = 'none';
  }
}

// Guarantee modal starts closed
closeShortcutsModal();

if (els.shortcutsBtn) {
  els.shortcutsBtn.addEventListener('click', openShortcutsModal);
}

if (els.closeShortcutsBtn) {
  els.closeShortcutsBtn.addEventListener('click', closeShortcutsModal);
  els.closeShortcutsBtn.addEventListener('touchend', (e) => {
    e.preventDefault();
    closeShortcutsModal();
  });
}

if (els.shortcutsModal) {
  els.shortcutsModal.addEventListener('click', (e) => {
    if (e.target === els.shortcutsModal) {
      closeShortcutsModal();
    }
  });
}

window.addEventListener('keydown', (e) => {
  if (e.key === 'F4') {
    e.preventDefault();
    toggleFullscreen();
  } else if (e.key === 'Escape' && els.shortcutsModal && (!els.shortcutsModal.hidden || els.shortcutsModal.style.display !== 'none')) {
    closeShortcutsModal();
  }
});

// Auto-reconnect with persistent pairedToken if present in browser storage
const savedToken = loadPairedToken();
if (savedToken) {
  if (els.pinInput) {
    els.pinInput.placeholder = 'Reconectando com chave salva...';
  }
  performAuthentication({ pairedToken: savedToken, rememberDevice: true });
}
