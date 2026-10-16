import { ClientStateMachine, SessionStates } from './state-machine.js';
import { SignalingClient } from './signaling-client.js';
import { WebRtcReceiver } from './webrtc-receiver.js';
import { parseWebRtcStatsReport } from './metrics-collector.js';
import { RemoteInputController } from './input-controller.js';
import { buildStartSessionPayload, buildClientMetricsPayload, determineIceTransportPolicy, shouldPerformIceRestart } from './session-builder.js';

const stateMachine = new ClientStateMachine();
const signaling = new SignalingClient();

const els = {
  stateBadge: document.getElementById('state-badge'),
  pinInput: document.getElementById('pin-input'),
  connectBtn: document.getElementById('connect-btn'),
  startStreamBtn: document.getElementById('start-stream-btn'),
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

function updateInputUi(enabled, stats = null) {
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
  isSessionConnected: () => stateMachine.state === SessionStates.Connected,
  signaling,
  onAckStats: (stats) => updateInputUi(inputController.isEnabled, stats),
  onModeChange: (enabled) => updateInputUi(enabled)
});

inputController.attachToDom(els.video);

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
      stateMachine.transitionTo(SessionStates.Connected, 'Media stream established');
      updateInputUi(inputController.isEnabled);
    } else if (rtcState === 'disconnected') {
      inputController.sendReleaseAll();
      stateMachine.transitionTo(SessionStates.Recovering, 'Transient disconnect; waiting grace period');
    } else if (rtcState === 'failed') {
      inputController.sendReleaseAll();
      stateMachine.transitionTo(SessionStates.Failed, 'WebRTC connection failed');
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
});

function showError(msg) {
  els.errorBanner.textContent = msg;
  els.errorBanner.hidden = !msg;
}

signaling.on('auth_response', (msg) => {
  if (!msg.success) {
    stateMachine.transitionTo(SessionStates.Disconnected, msg.message);
    showError(`${msg.errorCode || 'AUTH_ERROR'}: ${msg.message} (aguarde ${msg.retryAfterSeconds || 0}s)`);
    return;
  }

  showError('');
  sessionToken = msg.sessionToken;
  iceServers = msg.iceServers || [];
  iceTransportPolicy = msg.iceTransportPolicy || 'all';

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

  updatePlacementVisibility();
  els.sessionControls.hidden = false;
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
  statsTimer = setInterval(async () => {
    const pc = receiver.peerConnection;
    if (!pc || !sessionToken) return;
    try {
      const report = await pc.getStats();
      const { payload, nextSample } = parseWebRtcStatsReport(report.values(), prevStatsSample, Date.now());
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
  inputController.sendReleaseAll();
  inputController.setDataChannel(null);
  stopMetricsReporting();
  receiver.close();
  signaling.close();
  sessionToken = null;
  els.sessionControls.hidden = true;
  stateMachine.transitionTo(targetState, reason);
}

els.connectBtn.addEventListener('click', async () => {
  const pin = els.pinInput.value.trim();
  if (pin.length !== 6) {
    showError('Informe o PIN de 6 dígitos exibido no Agente Windows.');
    return;
  }

  try {
    showError('');
    stateMachine.transitionTo(SessionStates.Authenticating, 'Connecting to Windows Agent');
    const proto = window.location.protocol === 'https:' ? 'wss:' : 'ws:';
    const wsUrl = `${proto}//${window.location.host}/ws/signaling`;
    await signaling.connect(wsUrl);
    signaling.send({
      type: 'auth_request',
      pin,
      clientName: navigator.userAgent.includes('CrOS') ? 'Chromebook-CrOS' : 'Browser-Client'
    });
  } catch {
    stateMachine.transitionTo(SessionStates.Disconnected, 'Failed to open WebSocket');
    showError('Não foi possível conectar ao Agente Windows.');
  }
});

els.startStreamBtn.addEventListener('click', () => {
  if (!sessionToken) return;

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

els.fullscreenBtn.addEventListener('click', () => {
  if (els.video.requestFullscreen) {
    els.video.requestFullscreen();
  }
});
