import { ClientStateMachine, SessionStates } from './state-machine.js';
import { SignalingClient } from './signaling-client.js';
import { WebRtcReceiver } from './webrtc-receiver.js';
import { SessionRecovery, loadStreamRequest, resolveSourceDisplay, saveStreamRequest } from './session-recovery.js';
import { classifyStreamHealth, parseWebRtcStatsReport } from './metrics-collector.js';
import { VideoPresentationMonitor, shouldRecoverPresentation } from './video-presentation-monitor.js';
import { RemoteInputController } from './input-controller.js';
import {
  createAutoLatencyState,
  readLatencyPreference,
  resolveLatencyMode,
  stepAutoLatency,
  writeLatencyPreference
} from './latency-mode.js';
import { keepVideoPixelExact } from './video-fit.js';
import { RetractableBar } from './retractable-bar.js';
import { BarKeyboardAccess } from './bar-keyboard-access.js';
import { readAudioPreference, writeAudioPreference } from './audio-output.js';
import {
  buildStartSessionPayload,
  buildResolutionChoices,
  physicalScreenSize,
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
  audioBtn: document.getElementById('audio-btn'),
  audio: document.getElementById('remote-audio'),
  gameModeBtn: document.getElementById('game-mode-btn'),
  endSessionBtn: document.getElementById('end-session-btn'),
  fullscreenBtn: document.getElementById('fullscreen-btn'),
  modeTabs: document.querySelectorAll('.mode-tab'),
  modeHint: document.getElementById('mode-hint'),
  configGroup: document.getElementById('config-group'),
  sourceField: document.getElementById('source-field'),
  sourceSelect: document.getElementById('source-select'),
  gameModeBadge: document.getElementById('game-mode-badge'),
  placementSelect: document.getElementById('placement-select'),
  resolutionSelect: document.getElementById('resolution-select'),
  fpsSelect: document.getElementById('fps-select'),
  sessionControls: document.getElementById('session-controls'),
  errorBanner: document.getElementById('error-banner'),
  errorBannerText: document.getElementById('error-banner-text'),
  errorBannerClose: document.getElementById('error-banner-close'),
  video: document.getElementById('remote-video'),
  mCapture: document.getElementById('m-capture'),
  mEncode: document.getElementById('m-encode'),
  mTransport: document.getElementById('m-transport'),
  rtcWarning: document.getElementById('rtc-warning'),
  rtcWarningText: document.getElementById('rtc-warning-text'),
  rtcWarningClose: document.getElementById('rtc-warning-close'),
  mDecode: document.getElementById('m-decode'),
  mRender: document.getElementById('m-render'),
  mInput: document.getElementById('m-input'),
  mAgent: document.getElementById('m-agent'),
  pairingForm: document.getElementById('pairing-form'),
  configPanel: document.getElementById('config-panel'),
  configCancelBtn: document.getElementById('config-cancel-btn'),
  metricsBtn: document.getElementById('metrics-btn'),
  metricsHud: document.getElementById('metrics-hud'),
  topbar: document.getElementById('topbar'),
  topbarHandle: document.getElementById('topbar-handle'),
  pinBarBtn: document.getElementById('pin-bar-btn'),
  latencyBtn: document.getElementById('latency-btn'),
  latencyMarker: document.getElementById('latency-marker'),
  audioLabel: document.getElementById('audio-label'),
  placementField: document.getElementById('placement-field'),
  placementHint: document.getElementById('placement-hint'),
  resolutionHint: document.getElementById('resolution-hint'),
  resolutionField: document.getElementById('resolution-field'),
  virtualResolutionSelect: document.getElementById('virtual-resolution-select'),
  virtualResolutionField: document.getElementById('virtual-resolution-field'),
  placementSlots: document.querySelectorAll('.arrangement .slot'),
  fpsSegs: document.querySelectorAll('.segmented .seg[data-fps]'),
  latencySegs: document.querySelectorAll('.segmented .seg[data-latency]'),
  latencyHint: document.getElementById('latency-hint')
};

// ---------- Fases da interface ----------
// pairing: painel do PIN | setup: escolha de modo/resolução | streaming: só o vídeo.
// "Ajustes" reabre o painel de configuração por cima do vídeo.
let fase = 'pairing';
let ajustesAbertos = false;

function aplicarLayout() {
  document.body.dataset.phase = fase;
  if (els.pairingBar) els.pairingBar.hidden = fase !== 'pairing';
  if (els.sessionControls) els.sessionControls.hidden = fase === 'pairing';
  // Encerrar fica isolado no fim da barra, fora do grupo de controles.
  if (els.endSessionBtn) els.endSessionBtn.hidden = fase === 'pairing';
  if (els.configPanel) {
    els.configPanel.hidden = !(fase === 'setup' || (fase === 'streaming' && ajustesAbertos));
  }
  if (els.settingsToggleBtn) {
    els.settingsToggleBtn.setAttribute('aria-expanded', String(ajustesAbertos));
  }
  if (els.startStreamBtn) {
    els.startStreamBtn.textContent = fase === 'streaming' ? 'Aplicar' : 'Iniciar transmissão';
  }
  atualizarBotaoParear();
  if (els.metricsHud) {
    els.metricsHud.hidden = !(fase === 'streaming' && metricasVisiveis && !ajustesAbertos);
  }
  atualizarMarcador();
}

// ---------- Barra retrátil durante a transmissão (ver retractable-bar.js) ----------
const barra = new RetractableBar({
  setVisible: (visivel) => document.body.classList.toggle('toolbar-visible', visivel),
  setInteractive: (liberada) => document.body.classList.toggle('toolbar-interactive', liberada),
  isActive: () => fase === 'streaming',
  // Ajustes abertos, foco do teclado nela ou conexão instável: fica à vista.
  mustStayOpen: () => ajustesAbertos || tecladoNaBarra.isActive || stateMachine.state !== SessionStates.Connected,
  pinned: localStorage.getItem('sm.barraFixa') === '1'
});

function mostrarBarra(ms) {
  barra.show(ms);
}

window.addEventListener('pointermove', (ev) => {
  if (ev.pointerType !== 'mouse' || document.pointerLockElement) return;
  barra.pointerMoved({
    x: ev.clientX,
    y: ev.clientY,
    buttons: ev.buttons,
    viewportWidth: window.innerWidth,
    barWidth: els.topbar?.offsetWidth ?? 0
  });
});
document.documentElement.addEventListener('pointerleave', () => barra.pointerLeftPage());
if (els.topbar) {
  els.topbar.addEventListener('pointerenter', (ev) => { if (ev.pointerType === 'mouse') barra.pointerEntered(); });
  els.topbar.addEventListener('pointerleave', (ev) => { if (ev.pointerType === 'mouse') barra.pointerLeft(); });
  els.topbar.addEventListener('pointerdown', (ev) => {
    if (fase !== 'streaming') return;
    barra.gestureStarted();
    // Toque não deixa o ponteiro "em cima": cada toque renova os 3 s.
    if (ev.pointerType !== 'mouse') mostrarBarra();
  }, true);
  els.topbar.addEventListener('click', (ev) => {
    // detail 0 = teclado ou leitor de tela, sem toque por trás.
    if (fase !== 'streaming' || ev.detail === 0 || barra.acceptsClick()) return;
    ev.preventDefault();
    ev.stopPropagation();
  }, true);
}
if (els.topbarHandle) {
  // Com o mouse a aproximação já abre (pointermove acima); no toque e na caneta
  // é o primeiro toque. Esse gesto só abre: nada dele chega aos botões nem ao PC.
  const consumir = (ev) => {
    if (ev.cancelable) ev.preventDefault();
    ev.stopPropagation();
  };
  els.topbarHandle.addEventListener('pointerdown', (ev) => {
    consumir(ev);
    mostrarBarra();
  });
  for (const tipo of ['pointerup', 'touchstart', 'touchend', 'mousedown', 'mouseup', 'click', 'contextmenu']) {
    els.topbarHandle.addEventListener(tipo, consumir, { passive: false });
  }
}

function atualizarBotaoFixar() {
  if (!els.pinBarBtn) return;
  els.pinBarBtn.setAttribute('aria-pressed', String(barra.isPinned));
  els.pinBarBtn.dataset.tip = barra.isPinned ? 'Soltar barra' : 'Fixar barra';
}
atualizarBotaoFixar();
if (els.pinBarBtn) {
  els.pinBarBtn.addEventListener('click', () => {
    barra.setPinned(!barra.isPinned);
    localStorage.setItem('sm.barraFixa', barra.isPinned ? '1' : '0');
    atualizarBotaoFixar();
  });
}

// ---------- Barra pelo teclado: Shift+F4 (ver bar-keyboard-access.js) ----------
const tecladoNaBarra = new BarKeyboardAccess({
  isAvailable: () => fase === 'streaming',
  onEnter: () => {
    inputController.handleFocusLoss(Date.now()); // o Shift do atalho já foi para o PC
    mostrarBarra();
    els.settingsToggleBtn?.focus();
  },
  onLeave: () => {
    document.activeElement?.blur?.();
    if (fase === 'streaming') mostrarBarra();
  },
  onEscape: () => {
    if (!els.shortcutsModal || els.shortcutsModal.hidden) return false;
    closeShortcutsModal();
    return true;
  }
});
window.addEventListener('keydown', (ev) => tecladoNaBarra.handleKeyDown(ev), true);
window.addEventListener('keyup', (ev) => tecladoNaBarra.handleKeyUp(ev), true);
window.addEventListener('pointerdown', () => tecladoNaBarra.leave(), true);
document.addEventListener('focusout', () => {
  // O foco novo só existe depois deste evento.
  setTimeout(() => {
    const dentro = [els.topbar, els.configPanel, els.shortcutsModal].some((el) => el?.contains(document.activeElement));
    if (!dentro) tecladoNaBarra.leave();
  }, 0);
});

// ---------- Latência na barra e marcador sobre o vídeo ----------
let marcadorVisivel = false;

function atualizarLatencia(rttMs = null) {
  if (!els.latencyBtn) return;
  els.latencyBtn.hidden = stateMachine.state !== SessionStates.Connected;
  const texto = typeof rttMs === 'number' ? `${Math.round(rttMs)} ms` : '– ms';
  els.latencyBtn.textContent = texto;
  els.latencyBtn.setAttribute('aria-label', `Latência da rede: ${texto}. Mostrar o marcador de latência`);
}

function atualizarMarcador() {
  const visivel = marcadorVisivel && fase === 'streaming';
  els.latencyBtn?.setAttribute('aria-pressed', String(visivel));
  if (!els.latencyMarker || els.latencyMarker.hidden === !visivel) return;
  // Sem página carregada enquanto oculto: o relógio redesenha a cada quadro.
  if (visivel) els.latencyMarker.src = '/latency-stamp.html?sobreposto';
  else els.latencyMarker.removeAttribute('src');
  els.latencyMarker.hidden = !visivel;
}

if (els.latencyBtn) {
  els.latencyBtn.addEventListener('click', () => {
    marcadorVisivel = !marcadorVisivel;
    atualizarMarcador();
  });
}

// ---------- Métricas (ocultas por padrão; preferência salva) ----------
let metricasVisiveis = localStorage.getItem('sm.metricas') === '1';
function atualizarBotaoMetricas() {
  if (els.metricsBtn) els.metricsBtn.setAttribute('aria-pressed', String(metricasVisiveis));
}
atualizarBotaoMetricas();
if (els.metricsBtn) {
  els.metricsBtn.addEventListener('click', () => {
    metricasVisiveis = !metricasVisiveis;
    localStorage.setItem('sm.metricas', metricasVisiveis ? '1' : '0');
    atualizarBotaoMetricas();
    aplicarLayout();
  });
}

// ---------- Posição (diagrama) e FPS (segmentado) ----------
// Os <select> continuam sendo a fonte da verdade lida pelo start_session;
// os controles visuais só escrevem neles.
const DICAS_POSICAO = {
  Right: 'O mouse passa para esta tela pela borda direita do PC.',
  Left: 'O mouse passa para esta tela pela borda esquerda do PC.',
  Above: 'O mouse passa para esta tela pela borda de cima do PC.',
  Below: 'O mouse passa para esta tela pela borda de baixo do PC.'
};

function sincronizarPosicao() {
  const valor = els.placementSelect ? els.placementSelect.value : 'Right';
  els.placementSlots.forEach((slot) => {
    slot.setAttribute('aria-checked', String(slot.dataset.placement === valor));
    slot.tabIndex = slot.dataset.placement === valor ? 0 : -1;
  });
  if (els.placementHint) els.placementHint.textContent = DICAS_POSICAO[valor] || '';
}

els.placementSlots.forEach((slot) => {
  slot.addEventListener('click', () => {
    if (els.placementSelect) els.placementSelect.value = slot.dataset.placement;
    sincronizarPosicao();
  });
});

function sincronizarFps() {
  const valor = els.fpsSelect ? els.fpsSelect.value : '60';
  els.fpsSegs.forEach((seg) => {
    seg.setAttribute('aria-checked', String(seg.dataset.fps === valor));
  });
}

els.fpsSegs.forEach((seg) => {
  seg.addEventListener('click', () => {
    if (els.fpsSelect) els.fpsSelect.value = seg.dataset.fps;
    sincronizarFps();
  });
});

// ---------- Atraso do vídeo (segmentado) ----------
// Preferência persistida; 'auto' decide entre 'low' e 'stable' pela rede
// (ver latency-mode.js). Vale também no meio da transmissão.
const DICAS_LATENCIA = {
  auto: 'Mostra cada quadro assim que ele chega; se a rede oscilar, segura um pouco para o vídeo sair regular.',
  low: 'Cada quadro vai para a tela assim que chega. Menor atraso; em Wi-Fi instável o movimento fica irregular.',
  stable: 'O navegador segura o vídeo o necessário para sair em ritmo regular. Mais suave, com um pouco mais de atraso.'
};
let preferenciaLatencia = readLatencyPreference(globalThis.localStorage);
let latenciaAuto = createAutoLatencyState();
let quadroDoPcMs = 0; // captura + codificação por quadro na última janela do PC

function modoLatenciaAtual() {
  return resolveLatencyMode(preferenciaLatencia, latenciaAuto);
}

function sincronizarLatencia() {
  els.latencySegs.forEach((seg) => {
    seg.setAttribute('aria-checked', String(seg.dataset.latency === preferenciaLatencia));
  });
  if (els.latencyHint) els.latencyHint.textContent = DICAS_LATENCIA[preferenciaLatencia] || '';
}

function enviarModoLatencia() {
  if (!sessionToken) return;
  signaling.send({ type: 'set_latency_mode', sessionToken, mode: modoLatenciaAtual() });
}

els.latencySegs.forEach((seg) => {
  seg.addEventListener('click', () => {
    preferenciaLatencia = seg.dataset.latency;
    writeLatencyPreference(globalThis.localStorage, preferenciaLatencia);
    latenciaAuto = createAutoLatencyState();
    sincronizarLatencia();
    enviarModoLatencia();
  });
});

sincronizarPosicao();
sincronizarFps();
sincronizarLatencia();

// ---------- Som do PC ----------
// Preferência persistida. Desligado, o agente nem grava o som. O Chrome só
// deixa tocar som depois de um toque ou tecla na página: se a reprodução for
// recusada (página recarregada sozinha), o próximo toque libera — o toque
// continua indo para o PC normalmente.
let somLigado = readAudioPreference(globalThis.localStorage);
let somAguardandoToque = false;

function sincronizarBotaoSom() {
  if (!els.audioBtn) return;
  const esperando = somLigado && somAguardandoToque;
  if (els.audioLabel) els.audioLabel.textContent = esperando ? 'Toque para ouvir' : 'Áudio';
  els.audioBtn.title = esperando
    ? 'O navegador só libera o som depois de um toque ou tecla nesta página.'
    : `Som do PC neste aparelho: ${somLigado ? 'ligado' : 'desligado'}. O PC continua tocando: abaixe o volume dele para ouvir só aqui.`;
  els.audioBtn.dataset.enabled = String(somLigado);
  els.audioBtn.setAttribute('aria-pressed', String(somLigado));
}

function liberarSomNoToque() {
  document.removeEventListener('pointerdown', liberarSomNoToque, true);
  document.removeEventListener('keydown', liberarSomNoToque, true);
  somAguardandoToque = false;
  tocarSom();
}

function tocarSom() {
  if (!els.audio) return;
  els.audio.muted = !somLigado;
  if (!somLigado || !els.audio.srcObject) {
    somAguardandoToque = false;
    sincronizarBotaoSom();
    return;
  }
  const reproducao = els.audio.play();
  if (reproducao && typeof reproducao.catch === 'function') {
    reproducao.then(() => {
      somAguardandoToque = false;
      sincronizarBotaoSom();
    }).catch(() => {
      somAguardandoToque = true;
      sincronizarBotaoSom();
      document.addEventListener('pointerdown', liberarSomNoToque, true);
      document.addEventListener('keydown', liberarSomNoToque, true);
    });
  }
  sincronizarBotaoSom();
}

if (els.audioBtn) {
  els.audioBtn.addEventListener('click', () => {
    somLigado = !somLigado;
    writeAudioPreference(globalThis.localStorage, somLigado);
    tocarSom();
    if (sessionToken) signaling.send({ type: 'set_audio', sessionToken, enabled: somLigado });
  });
}
sincronizarBotaoSom();

// ---------- Textos de estado e erro em português ----------
const ROTULOS_ESTADO = {
  Disconnected: 'Desconectado',
  Authenticating: 'Conectando…',
  Authorized: 'Pareado',
  Negotiating: 'Abrindo vídeo…',
  Connected: 'Transmitindo',
  Recovering: 'Reconectando…',
  Revoked: 'Acesso revogado',
  Expired: 'Sessão expirada',
  Failed: 'Falhou'
};

function mensagemDeAuth(msg) {
  const espera = Math.ceil(Number(msg.retryAfterSeconds) || 0);
  const aguarde = espera > 0 ? ` Tente de novo em ${espera} s.` : '';
  switch (msg.errorCode) {
    case 'INVALID_PIN':
      return 'PIN incorreto ou expirado. Confira o PIN no painel do PC.' + aguarde;
    case 'RATE_LIMITED':
      return 'Muitas tentativas seguidas.' + (aguarde || ' Aguarde um pouco e tente de novo.');
    case 'UNAUTHORIZED':
      return 'A chave salva deste Chromebook não vale mais. Digite o PIN para parear de novo.';
    default:
      return `${msg.message || 'Não foi possível parear.'}${aguarde}`;
  }
}

let sessionToken = null;
// O que está sendo transmitido (ver enviarPedido). Fica guardado enquanto a
// pessoa quiser a transmissão: é o que se repete depois de uma queda.
let pedidoAtivo = null;
// Já houve vídeo nesta conexão: o caminho existe, então vale insistir. Se nunca
// houve, insistir não resolve (falta o relay TURN, por exemplo).
let jaConectou = false;
let esperaVideo = null;
let pcAnterior = null; // conexão de vídeo que está sendo trocada (ver startStream)
let iceServers = [];
let iceTransportPolicy = 'all';
let statsTimer = null;
let prevStatsSample = null;
let consecutiveStallTicks = 0;
let linkStallTicks = 0;
let avisoStallExibido = false;
let presentationMonitor = null;
let presentationRecoveries = 0;
let lastPresentationRecoveryAt = 0;

// ---------- Avisos ----------
// Nenhum aviso bloqueia o vídeo: todos deixam toque/clique passar (CSS) e
// podem ser fechados. Durante a transmissão os avisos de evento somem sozinhos;
// os de estado (caminho do vídeo) ficam até o estado mudar ou o usuário fechar.
const AVISO_TRANSMISSAO_MS = 8000;
let avisoTimer = null;

function mostrarAviso(texto, { tom = 'erro', duracaoMs = null } = {}) {
  if (!els.errorBanner) return;
  clearTimeout(avisoTimer);
  avisoTimer = null;
  if (!texto) {
    els.errorBanner.hidden = true;
    return;
  }
  const classeTom = tom === 'info' ? 'notice-info' : tom === 'alerta' ? 'notice-warn' : 'notice-error';
  els.errorBanner.className = `notice ${classeTom}`;
  if (els.errorBannerText) els.errorBannerText.textContent = texto;
  els.errorBanner.hidden = false;
  // Fora da transmissão (PIN errado, PC fora do ar) o aviso fica até a próxima
  // ação: é o único retorno que a pessoa tem naquela tela.
  const duracao = duracaoMs ?? (fase === 'streaming' ? AVISO_TRANSMISSAO_MS : 0);
  if (duracao > 0) {
    avisoTimer = setTimeout(() => {
      avisoTimer = null;
      if (els.errorBanner) els.errorBanner.hidden = true;
    }, duracao);
  }
}

function showError(msg) {
  mostrarAviso(msg, { tom: 'erro' });
}

if (els.errorBannerClose) {
  els.errorBannerClose.addEventListener('click', () => mostrarAviso(''));
}

// Estado do caminho de vídeo (P2P x TURN, vídeo parado): fica até o estado
// mudar, porque explica um estado, não um evento — mas pode ser fechado.
let avisoRtcTimer = null;
function mostrarAvisoRtc(texto, tipo, duracaoMs = 0) {
  if (!els.rtcWarning) return;
  clearTimeout(avisoRtcTimer);
  avisoRtcTimer = null;
  if (els.rtcWarningText) els.rtcWarningText.textContent = texto;
  els.rtcWarning.className = 'notice rtc-warning' + (tipo === 'ok' ? ' ok' : '');
  els.rtcWarning.hidden = false;
  if (duracaoMs > 0) avisoRtcTimer = setTimeout(esconderAvisoRtc, duracaoMs);
}

function esconderAvisoRtc() {
  if (!els.rtcWarning) return;
  clearTimeout(avisoRtcTimer);
  avisoRtcTimer = null;
  els.rtcWarning.hidden = true;
  els.rtcWarning.className = 'notice rtc-warning';
}

if (els.rtcWarningClose) {
  els.rtcWarningClose.addEventListener('click', esconderAvisoRtc);
}

function setStreamingUi(isStreaming) {
  if (els.video) {
    els.video.classList.toggle('streaming', Boolean(isStreaming));
  }
  if (els.sessionControls) {
    els.sessionControls.dataset.streaming = isStreaming ? 'true' : 'false';
  }
  const entrando = isStreaming && fase !== 'streaming';
  if (isStreaming) {
    fase = 'streaming';
  } else if (fase === 'streaming') {
    fase = 'setup';
  }
  ajustesAbertos = false;
  aplicarLayout();
  if (entrando) {
    mostrarBarra(3500); // mostra uma vez onde ficam os controles
  }
  // Entrou já em tela cheia: captura os atalhos. Saiu: devolve ao Chromebook.
  atualizarCapturaDeAtalhos();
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
    els.toggleInputBtn.title = enabled
      ? 'Controle do PC ligado. Clique para só visualizar.'
      : 'Só visualizando: cliques e teclas não são enviados ao PC.';
    els.toggleInputBtn.dataset.enabled = String(enabled);
    els.toggleInputBtn.setAttribute('aria-pressed', String(enabled));
  }
  if (els.mInput) {
    if (!enabled) {
      els.mInput.textContent = 'Só visualização';
    } else if (stats) {
      els.mInput.textContent = `${stats.transport} · RTT ${stats.rttMs ?? '–'} ms · injeção ${stats.processDurationMs ?? '–'} ms`;
    } else {
      els.mInput.textContent = `Ativo · ${inputController.transportName}`;
    }
  }
}

const inputController = new RemoteInputController({
  getSessionToken: () => sessionToken,
  isSessionConnected: () => stateMachine.state === SessionStates.Connected || stateMachine.state === SessionStates.Recovering,
  signaling,
  onAckStats: (stats) => updateInputUi(inputController.isEnabled, stats),
  onModeChange: (enabled) => updateInputUi(enabled),
  onPointerLockChange: ({ locked, error }) => atualizarModoJogo({ locked, error })
});

// ---------- Modo jogo (Pointer Lock) ----------
// Jogos em primeira pessoa prendem a mira no centro e leem só o deslocamento
// do mouse. Com o cursor travado no vídeo, o navegador some com o cursor do
// Chromebook e o mouse passa a mandar deslocamento (movimento relativo) ao PC.
function atualizarModoJogo({ locked = inputController.isPointerLocked, error = null } = {}) {
  const ligado = inputController.isGameMode;
  if (els.gameModeBtn) {
    els.gameModeBtn.setAttribute('aria-pressed', String(ligado));
    // Ligado = botão realçado; o selo aparece com o mouse travado.
    els.gameModeBtn.title = ligado
      ? (locked ? 'Mouse travado no vídeo. Esc solta o mouse.' : 'Modo jogo ligado: clique no vídeo para travar o mouse.')
      : 'Trava o mouse no vídeo para jogos em primeira pessoa (mira no centro). Esc solta.';
  }
  if (els.gameModeBadge) {
    els.gameModeBadge.hidden = !(ligado && locked);
  }
  document.body.classList.toggle('pointer-locked', Boolean(locked));

  if (error) {
    mostrarAviso(error === 'unsupported'
      ? 'Este navegador não deixa travar o mouse.'
      : 'O navegador não travou o mouse. Clique no vídeo de novo (o Chrome espera um instante depois de soltar).', { tom: 'alerta', duracaoMs: 6000 });
    return;
  }
  if (locked) {
    mostrarAviso('Mouse travado no PC: a câmera do jogo gira livre. Esc solta o mouse.', { tom: 'info', duracaoMs: 4000 });
  } else if (ligado) {
    mostrarAviso('Mouse solto. Clique no vídeo para travar de novo, ou desligue o Modo jogo na barra.', { tom: 'info', duracaoMs: 5000 });
  }
}

if (els.gameModeBtn) {
  els.gameModeBtn.addEventListener('click', () => {
    inputController.setGameMode(!inputController.isGameMode);
    if (inputController.isGameMode) {
      // O clique no botão é um gesto do usuário: já dá para travar aqui.
      try {
        const r = els.video.requestPointerLock?.({ unadjustedMovement: true });
        r?.catch?.(() => { try { els.video.requestPointerLock?.(); } catch {} });
      } catch {}
    }
    atualizarModoJogo();
  });
}

inputController.attachToDom(els.video);
if (els.video?.parentElement) keepVideoPixelExact(els.video, els.video.parentElement);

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
  audioElement: els.audio,
  onAudioTrack: () => tocarSom(),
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
    // Notícia atrasada da conexão que está sendo trocada: não fala da nova.
    if (esperaVideo && receiver.peerConnection === pcAnterior) return;
    if (rtcState === 'connected') {
      jaConectou = true;
      saveStreamRequest(globalThis.sessionStorage, pedidoAtivo);
      esconderAvisoRtc();
      if (fase !== 'streaming') setStreamingUi(true);
      stateMachine.transitionTo(SessionStates.Connected, 'Media stream established');
      updateInputUi(inputController.isEnabled);
      // Relay (TURN) e o caminho quando o P2P direto nao atravessa NAT cruzado.
      // Sinaliza: funciona, mas a latencia sera um pouco maior que a local.
      setTimeout(() => {
        if (typeof receiver?.getSelectedCandidateType === 'function') {
          receiver.getSelectedCandidateType().then((tipo) => {
            if (stateMachine.state === SessionStates.Connected && tipo === 'relay') {
              mostrarAvisoRtc('O vídeo está passando pelo relay TURN da Cloudflare. Funciona, com um pouco mais de atraso que a conexão direta.', 'ok', 8000);
            }
          }).catch(() => {});
        }
      }, 1500);
      concluirEsperaDoVideo('connected');
    } else if (rtcState === 'disconnected') {
      inputController.sendReleaseAll();
      stateMachine.transitionTo(SessionStates.Recovering, 'Transient disconnect; waiting grace period');
    } else if (rtcState === 'failed') {
      inputController.sendReleaseAll();
      perdeuOVideo('a conexão do vídeo falhou');
    }
  },
  onDataChannel: (channel) => {
    if (channel.label === 'input-move') {
      inputController.setMoveChannel(channel);
      channel.onclose = () => inputController.setMoveChannel(null);
      return;
    }
    inputController.setDataChannel(channel);
    channel.onopen = () => updateInputUi(inputController.isEnabled);
    channel.onclose = () => {
      inputController.setDataChannel(null);
      updateInputUi(inputController.isEnabled);
    };
  }
});

stateMachine.onChange((newState, _prev, reason) => {
  els.stateBadge.textContent = ROTULOS_ESTADO[newState] || newState;
  els.stateBadge.dataset.state = newState;
  els.stateBadge.title = reason || '';
  atualizarLatencia();
  if (newState === SessionStates.Revoked) {
    showError('O PC encerrou o acesso deste aparelho. Digite um novo PIN para parear.');
  }
  if (els.offlineBanner) {
    els.offlineBanner.hidden = newState !== SessionStates.Recovering;
  }
  if (newState !== SessionStates.Connected && fase === 'streaming') {
    mostrarBarra(); // estado instável: a barra aparece e fica até estabilizar
  }
});

// Resposta ao PIN. (A chave salva entra pela recuperação, mais abaixo.)
signaling.on('auth_response', (msg) => {
  if (!msg.success) {
    if (els.pinInput) els.pinInput.value = '';
    fase = 'pairing';
    aplicarLayout();
    stateMachine.transitionTo(SessionStates.Disconnected, msg.message);
    showError(mensagemDeAuth(msg));
    if (els.pinInput) els.pinInput.focus();
    return;
  }

  showError('');
  aplicarSessao(msg);
  abrirConfiguracao();
});

/// O que o PC informa ao parear e ao retomar: token, rede e monitores.
function aplicarSessao(msg) {
  sessionToken = msg.sessionToken;
  iceServers = msg.iceServers || [];
  iceTransportPolicy = msg.iceTransportPolicy || 'all';

  if (msg.pairedToken) {
    savePairedToken(msg.pairedToken);
  }

  if (typeof msg.inputEnabled === 'boolean') {
    inputController.setEnabled(msg.inputEnabled, false);
  }

  // Estender (monitor virtual) x duplicar um monitor que já existe no PC.
  estenderDisponivel = Boolean(msg.virtualDisplaySupported);
  monitoresDoPc = Array.isArray(msg.displays) ? msg.displays : [];
  preencherMonitores();

  // Um seletor de resolução por modo (ver preencherResolucoes).
  preencherResolucoes();
}

function abrirConfiguracao() {
  if (fase !== 'setup') {
    if (els.fpsSelect) els.fpsSelect.value = '60';
    sincronizarFps();
    sincronizarPosicao();
  }
  setStreamingUi(false);
  fase = 'setup';
  aplicarLayout();
  // Mantém o modo que a pessoa escolheu (reconexão); o padrão é estender.
  definirModo(modoPreferido);
  stateMachine.transitionTo(SessionStates.Authorized, 'Session authorized');
}

// ---------- Modo: abas "Estender tela" / "Duplicar tela" ----------
// Cada modo mostra só os campos dele, sempre em duas colunas:
// - Estender: Posição em relação ao PC | Resolução do novo monitor + FPS.
// - Duplicar: Monitor do PC            | Resolução da transmissão + FPS.
let modoTela = 'extend';        // modo mostrado agora
let modoPreferido = 'extend';   // último escolhido pela pessoa nas abas
let estenderDisponivel = true;
let monitoresDoPc = [];

const DICAS_MODO = {
  extend: 'Esta tela vira um monitor a mais, ao lado do PC.',
  duplicate: 'Esta tela mostra a mesma imagem de um monitor do PC.'
};

function definirModo(modo, { focar = false } = {}) {
  const alvo = modo === 'extend' && estenderDisponivel ? 'extend' : 'duplicate';
  modoTela = alvo;
  els.modeTabs.forEach((aba) => {
    const ativa = aba.dataset.mode === alvo;
    aba.setAttribute('aria-selected', String(ativa));
    aba.tabIndex = ativa ? 0 : -1;
    if (aba.dataset.mode === 'extend') {
      aba.disabled = !estenderDisponivel;
      aba.title = estenderDisponivel ? '' : 'O driver de monitor virtual não está instalado no PC.';
    }
    if (ativa && focar) aba.focus();
  });
  if (els.configGroup) {
    els.configGroup.dataset.mode = alvo;
    els.configGroup.setAttribute('aria-labelledby', `mode-tab-${alvo}`);
  }
  if (els.modeHint) {
    els.modeHint.textContent = !estenderDisponivel
      ? `${DICAS_MODO.duplicate} Para estender, instale o driver de monitor virtual no PC.`
      : DICAS_MODO[alvo];
  }
  updatePlacementVisibility();
}

els.modeTabs.forEach((aba) => {
  aba.addEventListener('click', () => {
    modoPreferido = aba.dataset.mode;
    definirModo(modoPreferido);
  });
  aba.addEventListener('keydown', (ev) => {
    const teclas = ['ArrowLeft', 'ArrowRight', 'Home', 'End'];
    if (!teclas.includes(ev.key)) return;
    ev.preventDefault();
    ev.stopPropagation(); // setas trocam de aba; não vão para o PC
    const abas = [...els.modeTabs].filter((t) => !t.disabled);
    if (abas.length === 0) return;
    const i = Math.max(0, abas.indexOf(aba));
    const proxima = ev.key === 'Home' ? abas[0]
      : ev.key === 'End' ? abas[abas.length - 1]
      : abas[(i + (ev.key === 'ArrowRight' ? 1 : abas.length - 1)) % abas.length];
    modoPreferido = proxima.dataset.mode;
    definirModo(modoPreferido, { focar: true });
  });
});

// "Monitor do PC" (só ao duplicar): os monitores que o agente informou.
function preencherMonitores() {
  if (!els.sourceSelect) return;
  const anterior = els.sourceSelect.value;
  els.sourceSelect.innerHTML = '';
  for (const d of monitoresDoPc) {
    const opt = document.createElement('option');
    opt.value = String(d.index);
    const nome = String(d.name || `Monitor ${d.index + 1}`).replace(/^\\\\\.\\/, '');
    opt.textContent = `${nome} · ${d.width} × ${d.height}${d.isPrimary ? ' · principal' : ''}`;
    opt.title = opt.textContent;
    els.sourceSelect.appendChild(opt);
  }
  const principal = monitoresDoPc.find((d) => d.isPrimary) || monitoresDoPc[0];
  const manter = monitoresDoPc.some((d) => String(d.index) === anterior);
  els.sourceSelect.value = manter ? anterior : (principal ? String(principal.index) : '');
}

function monitorEscolhido() {
  const valor = els.sourceSelect ? els.sourceSelect.value : '';
  return monitoresDoPc.find((d) => String(d.index) === valor) || null;
}

// Resolução: um seletor para cada modo, só o do modo ativo aparece.
// - Estender: tamanho do monitor que o Windows cria (modos do driver).
//   Vem 1366 x 768, o mais estável no Chromebook.
// - Duplicar: tamanho da transmissão (o agente reduz a captura). Vem o
//   tamanho que melhor cabe na tela deste aparelho.
const RESOLUCAO_PADRAO_MONITOR_VIRTUAL = '1366x768';

function telaDesteAparelho() {
  const scr = window.screen || {};
  return physicalScreenSize(scr.width, scr.height, window.devicePixelRatio || 1);
}

function preencherSeletor(select, { options, selected }) {
  if (!select) return;
  select.innerHTML = '';
  for (const o of options) {
    const opt = document.createElement('option');
    opt.value = o.value;
    opt.textContent = o.text;
    select.appendChild(opt);
  }
  select.value = selected;
}

function preencherResolucaoDaTransmissao() {
  const tela = telaDesteAparelho();
  const monitor = monitorEscolhido();
  const escolhas = buildResolutionChoices({
    mode: 'duplicate',
    screenWidth: tela.width,
    screenHeight: tela.height,
    source: monitor,
    current: els.resolutionSelect ? els.resolutionSelect.value : null
  });
  preencherSeletor(els.resolutionSelect, escolhas);
  if (els.resolutionHint) {
    els.resolutionHint.textContent = monitor
      ? `Esta tela: ${tela.width} × ${tela.height}. A imagem segue a proporção do monitor do PC.`
      : `Esta tela: ${tela.width} × ${tela.height}.`;
  }
}

function preencherResolucoes() {
  const tela = telaDesteAparelho();
  preencherSeletor(els.virtualResolutionSelect, buildResolutionChoices({
    mode: 'extend',
    screenWidth: tela.width,
    screenHeight: tela.height,
    defaultValue: RESOLUCAO_PADRAO_MONITOR_VIRTUAL,
    current: els.virtualResolutionSelect ? els.virtualResolutionSelect.value : null
  }));
  preencherResolucaoDaTransmissao();
}

function resolucaoPedida() {
  if (modoTela === 'extend') {
    return els.virtualResolutionSelect?.value || RESOLUCAO_PADRAO_MONITOR_VIRTUAL;
  }
  return els.resolutionSelect?.value || '1280x720';
}

function updatePlacementVisibility() {
  // Cada modo mostra só os controles dele, nas mesmas duas colunas.
  const estender = modoTela === 'extend';
  if (els.placementField) {
    els.placementField.hidden = !estender;
  }
  if (els.sourceField) {
    els.sourceField.hidden = estender;
  }
  if (els.virtualResolutionField) {
    els.virtualResolutionField.hidden = !estender;
  }
  if (els.resolutionField) {
    els.resolutionField.hidden = estender;
  }
}

if (els.sourceSelect) {
  // Outro monitor = outra resolução nativa: refaz a lista da transmissão.
  els.sourceSelect.addEventListener('change', preencherResolucaoDaTransmissao);
}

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
      // Monitor virtual subiu limpo: some qualquer aviso anterior. Se a pessoa
      // pediu um monitor do PC, ele está desligado e o agente explica a troca.
      mostrarAviso(modoPedido === 'virtual' || isRestart ? '' : msg.virtualDisplayStatusMessage, { tom: 'info' });
      if (els.mInput) {
        els.mInput.title = `Monitor Virtual Estendido Ativo: Display #${msg.activeDisplayIndex}`;
      }
    } else if (modoPedido === 'virtual' && msg.virtualDisplayStatusMessage) {
      // Pediu "estender" e o PC caiu para um monitor físico: vale avisar, mas
      // como toast — a tela funciona, só não é a que foi pedida.
      mostrarAviso(msg.virtualDisplayStatusMessage, { tom: 'alerta' });
    } else if (!isRestart) {
      // Escolheu um monitor físico (ex.: o principal): o agente responde
      // "Usando monitor físico selecionado." — é a própria escolha da pessoa,
      // não há o que avisar. Antes isso virava uma faixa de erro fixa no topo.
      mostrarAviso('');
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
    console.warn('[WebRTC] oferta recusada:', err?.message || err);
    perdeuOVideo('o navegador recusou a oferta de vídeo');
  }
});

signaling.on('quality_changed', (msg) => {
  if (els.mTransport && msg.profileName) {
    els.mTransport.title = `Qualidade Adaptativa: ${msg.profileName} (${msg.targetBitrateKbps} kbps, ${msg.targetFps} FPS) — ${msg.reason || ''}`;
  }
});

// Monitor do PC desligado durante a transmissão. Sem monitor o Windows desenha
// a tela ~11 vezes por segundo: o agente passa a imagem para o monitor virtual.
signaling.on('pc_monitor', (msg) => {
  if (msg.state === 'covered') {
    mostrarAviso('O monitor do PC foi desligado. A imagem passou para o monitor virtual, para continuar fluida.', { tom: 'info' });
  } else if (msg.state === 'not_covered') {
    mostrarAviso('O monitor do PC está desligado e o Windows está desenhando a tela devagar. Ligue o monitor para a imagem voltar a ser fluida.', { tom: 'alerta', duracaoMs: 20000 });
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
  quadroDoPcMs = (m.captureDurationMs ?? 0) + (m.encodeDurationMs ?? 0);
  atualizarLatencia(m.rttMs);
  els.mCapture.textContent = `${m.captureDurationMs?.toFixed(2) ?? '–'} ms · ${m.width} × ${m.height}`;
  els.mEncode.textContent = typeof m.changedFps === 'number'
    ? `${m.encodeDurationMs?.toFixed(2) ?? '–'} ms · ${m.encodedFps ?? 0} fps (${m.changedFps} com imagem nova)`
    : `${m.encodeDurationMs?.toFixed(2) ?? '–'} ms · ${m.encodedFps ?? 0} fps`;
  els.mTransport.textContent = `RTT ${m.rttMs ?? '–'} ms · jitter ${m.jitterMs ?? '–'} ms · perdas ${m.packetsLost ?? 0} · ${m.bitrateKbps ?? 0} kbps`;
  els.mDecode.textContent = `${m.avgDecodeTimeMs ?? '–'} ms/quadro · ${m.framesDecoded ?? 0} quadros`;
  const espera = typeof m.jitterBufferMs === 'number'
    ? ` · espera ${m.jitterBufferMs} ms (${m.latencyMode === 'stable' ? 'estável' : 'mínimo'})`
    : '';
  els.mRender.textContent = `${m.renderedFps ?? '–'} fps decodificados · ${m.presentedFps ?? '–'} exibidos · ${m.framesDropped ?? 0} descartados${espera}`;
  els.mAgent.textContent = `CPU ${m.agentCpuPercent ?? 0}% · ${m.agentMemoryMb ?? 0} MB`;
});

const SESSAO_PERDIDA = new Set([
  SessionStates.Disconnected, SessionStates.Failed, SessionStates.Expired, SessionStates.Revoked
]);

signaling.on('session_state', (msg) => {
  const estado = SessionStates[msg.state];
  if (!estado || recuperacao.active) return;
  if (SESSAO_PERDIDA.has(estado)) {
    if (pedidoAtivo) perdeuOVideo('o PC encerrou a transmissão');
    return;
  }
  stateMachine.transitionTo(estado);
});

signaling.on('error', (msg) => {
  switch (msg.errorCode) {
    case 'SESSION_REPLACED':
      concluirEsperaDoVideo('replaced');
      if (!recuperacao.active) pararRecuperacao('replaced');
      return;
    // A transmissão caiu, ou o PC não conhece mais esta sessão (reiniciou).
    // Nenhum dos dois é "acesso revogado": quem decide isso é a chave salva.
    case 'SESSION_SUSPENDED':
    case 'UNAUTHORIZED':
      concluirEsperaDoVideo('failed');
      recuperacao.begin(msg.errorCode);
      return;
    default:
      showError(msg.message || 'O PC recusou o comando.');
  }
});

signaling.on('close', () => {
  if (sessionToken) {
    concluirEsperaDoVideo('failed');
    recuperacao.begin('a conexão com o PC fechou');
  } else if (stateMachine.state === SessionStates.Authenticating && !recuperacao.active) {
    stateMachine.transitionTo(SessionStates.Disconnected, 'Signaling connection closed');
    showError(PC_FORA_DO_AR);
  }
});

// ---------- Recuperação automática (ver session-recovery.js) ----------
const PC_FORA_DO_AR = 'Não foi possível falar com o PC. Confira se o Second Monitor está aberto no Windows e se os dois aparelhos estão na mesma rede.';
const SEM_RESPOSTA_MS = 10000;
const VIDEO_PARADO_TICKS = 8;
const ABRIR_VIDEO_MS = 25000;

const recuperacao = new SessionRecovery({
  connect: async () => {
    // Durante a transmissão o PC responde a cada segundo. Muito tempo calado é
    // conexão morta que o navegador ainda não percebeu: abre outra.
    if (signaling.isOpen && signaling.msSinceLastMessage < SEM_RESPOSTA_MS) return;
    await signaling.connect(enderecoDaSinalizacao());
  },
  resume: async () => {
    if (!sessionToken) return null;
    const msg = await signaling.request({ type: 'resume_session', sessionToken }, (m) =>
      m.type === 'session_resumed'
      || (m.type === 'error' && (m.errorCode === 'UNAUTHORIZED' || m.errorCode === 'SESSION_REPLACED')));
    if (msg.type === 'session_resumed') aplicarSessao(msg);
    else if (msg.errorCode === 'UNAUTHORIZED') sessionToken = null;
    return msg;
  },
  authenticate: async () => {
    const pairedToken = loadPairedToken();
    if (!pairedToken) return null;
    const pedido = buildAuthPayload({ pairedToken, rememberDevice: true, clientName: nomeDesteAparelho() });
    const msg = await signaling.request(pedido, (m) => m.type === 'auth_response', 15000);
    if (msg.success) aplicarSessao(msg);
    return msg;
  },
  wantsStream: () => Boolean(pedidoAtivo),
  videoIsArriving: videoEstaChegando,
  startStream: () => new Promise((resolve) => {
    pcAnterior = receiver.peerConnection;
    const prazo = setTimeout(() => concluirEsperaDoVideo('failed'), ABRIR_VIDEO_MS);
    esperaVideo = (resultado) => {
      clearTimeout(prazo);
      esperaVideo = null;
      resolve(resultado === 'failed' && !jaConectou ? 'no-path' : resultado);
    };
    enviarPedido();
  })
}, {
  onStart: (motivo) => {
    console.info(`[sessão] recuperando: ${motivo}`);
    inputController.sendReleaseAll();
    esconderAvisoRtc();
    avisoStallExibido = false;
    linkStallTicks = 0;
    // Abrindo a página ainda não é uma queda: só vira uma se a primeira falhar.
    stateMachine.transitionTo(fase === 'pairing' ? SessionStates.Authenticating : SessionStates.Recovering, motivo);
  },
  onRetry: (motivo) => {
    console.info(`[sessão] ainda não voltou (${motivo}); tentando de novo`);
    stateMachine.transitionTo(SessionStates.Recovering, motivo);
  },
  onRecovered: () => {
    console.info('[sessão] recuperada');
    showError('');
    linkStallTicks = 0;
    if (pedidoAtivo) stateMachine.transitionTo(SessionStates.Connected, 'Recuperada');
    else abrirConfiguracao();
  },
  onStopped: pararRecuperacao
});

window.addEventListener('online', () => recuperacao.retryNow());
document.addEventListener('visibilitychange', () => {
  if (document.visibilityState === 'visible') recuperacao.retryNow();
});

function pararRecuperacao(motivo) {
  switch (motivo) {
    case 'no-path':
      desistirDoVideo();
      return;
    case 'revoked':
      clearPairedToken();
      teardownClient(SessionStates.Revoked, 'O PC recusou a chave deste aparelho');
      return;
    case 'replaced':
      teardownClient(SessionStates.Disconnected, 'Outro cliente assumiu a sessão');
      showError(`Outro aparelho ou outra aba assumiu a conexão com o PC.${loadPairedToken() ? ' Clique em Reconectar para trazer a imagem de volta para cá.' : ''}`);
      return;
    default: // 'pin-needed'
      teardownClient(SessionStates.Disconnected, 'Sessão encerrada');
      showError('A conexão com o PC terminou. Digite o PIN para conectar de novo; com “Lembrar este Chromebook” marcado, a volta é automática.');
  }
}

function concluirEsperaDoVideo(resultado) {
  esperaVideo?.(resultado);
}

function perdeuOVideo(motivo) {
  if (esperaVideo) concluirEsperaDoVideo('failed');
  else if (jaConectou) recuperacao.begin(motivo);
  else if (!recuperacao.active) desistirDoVideo();
}

/// Nunca houve vídeo: volta à configuração com a explicação. Antes a tela
/// ficava preta, sem sinal de vida.
function desistirDoVideo() {
  pedidoAtivo = null;
  saveStreamRequest(globalThis.sessionStorage, null);
  stopMetricsReporting();
  receiver.close();
  setStreamingUi(false);
  stateMachine.transitionTo(SessionStates.Failed, 'WebRTC connection failed');
  mostrarAvisoRtc(
    'O vídeo não encontrou caminho direto entre este aparelho e o PC pela internet. ' +
    'No PC, abra o painel do Second Monitor › Internet › Relay de vídeo (TURN), configure e conecte de novo.',
    'erro'
  );
}

/// O vídeo desta página ainda anda? Só o WebSocket pode ter caído: nesse caso
/// recomeçar a transmissão piscaria a tela à toa.
async function videoEstaChegando() {
  const quadros = async () => {
    const pc = receiver.peerConnection;
    if (!pc || pc.connectionState !== 'connected') return null;
    let decodificados = null;
    (await pc.getStats()).forEach((r) => {
      if (r.type === 'inbound-rtp' && r.kind === 'video') decodificados = r.framesDecoded ?? 0;
    });
    return decodificados;
  };
  const antes = await quadros();
  if (antes === null) return false;
  await new Promise((resolve) => setTimeout(resolve, 1500));
  const depois = await quadros();
  return depois !== null && depois > antes;
}

// O <video> esta a mostra (nao some atras do painel de pareamento nem com display:none).
function videoVisivel() {
  const v = els.video;
  if (!v || !v.isConnected) return false;
  if (v.getClientRects().length === 0) return false;
  return getComputedStyle(v).visibility !== 'hidden';
}

// Decoder anda e a tela nao: o elemento <video> parou de pintar (visto como
// "imagem congelada" com 60 fps decodificados). Reanexa o mesmo stream — nao
// derruba a conexao — e pede um keyframe para o primeiro quadro sair inteiro.
function recuperarExibicaoDoVideo(msSemPintar) {
  const v = els.video;
  if (!v) return;
  presentationRecoveries += 1;
  lastPresentationRecoveryAt = performance.now();
  console.warn(`[video] decodificando mas sem pintar ha ${Math.round(msSemPintar)} ms; reanexando o stream (${presentationRecoveries}x)`);
  const stream = v.srcObject;
  if (stream && !v.paused) {
    v.srcObject = null;
    v.srcObject = stream;
  }
  v.play().catch(() => {});
  presentationMonitor?.restart();
  if (sessionToken) {
    signaling.send({ type: 'request_keyframe', sessionToken });
  }
}

function startMetricsReporting() {
  stopMetricsReporting();
  prevStatsSample = null;
  presentationRecoveries = 0;
  lastPresentationRecoveryAt = 0;
  presentationMonitor ??= els.video ? new VideoPresentationMonitor(els.video) : null;
  presentationMonitor?.restart();
  consecutiveStallTicks = 0;
  linkStallTicks = 0;
  avisoStallExibido = false;
  statsTimer = setInterval(async () => {
    const pc = receiver.peerConnection;
    if (!pc || !sessionToken || recuperacao.active) return;
    if (signaling.msSinceLastMessage > SEM_RESPOSTA_MS) {
      recuperacao.begin('o PC parou de responder');
      return;
    }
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
        const { packetsAreMoving, decoderStuck } = classifyStreamHealth(payload, prevStatsSample);

        // Recuperacao de congelamento — cobre as duas patologias:
        // (a) link morto: pacotes param de chegar; (b) decoder morto: pacotes
        // chegam mas nada decodifica (18 drops em producao congelaram 9 min).
        // Nivel 1 (~5s): banner explicativo. Nivel 2 (~8s): recomeca a
        // transmissao na propria pagina, com conexao e decoder novos (antes
        // recarregava a pagina aos 15 s, e a pessoa tinha de iniciar de novo).
        // Modo 'auto' do atraso: rede instável por alguns segundos passa a
        // segurar o vídeo (estável); rede limpa por bastante tempo volta ao mínimo.
        if (preferenciaLatencia === 'auto') {
          const passo = stepAutoLatency(latenciaAuto, {
            jitterMs: payload.jitterMs,
            packetsLost: payload.packetsLost,
            packetsReceived: payload.packetsReceived,
            stalled: decoderStuck && packetsAreMoving,
            pcFrameMs: quadroDoPcMs
          });
          latenciaAuto = passo.state;
          if (passo.changed) {
            console.info(`[WebRTC] atraso do vídeo (auto): ${latenciaAuto.mode}`);
            enviarModoLatencia();
          }
        }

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
              'O vídeo parou de chegar. Tentando recuperar…',
              'erro'
            );
          }

          if (linkStallTicks >= VIDEO_PARADO_TICKS) {
            recuperacao.begin('o vídeo parou de chegar');
            return;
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

      const presentedFps = presentationMonitor?.sample() ?? null;
      if (typeof presentedFps === 'number') {
        payload.presentedFps = presentedFps;
      }
      payload.presentationRecoveries = presentationRecoveries;
      payload.latencyMode = modoLatenciaAtual();

      if (streamLive && prevStatsSample && presentationMonitor?.running) {
        const agora = performance.now();
        const msSemPintar = presentationMonitor.msSinceLastPresented(agora);
        if (shouldRecoverPresentation({
          decodedDelta: (payload.framesDecoded ?? 0) - (prevStatsSample.framesDecoded ?? 0),
          msSinceLastPresented: msSemPintar,
          pageVisible: document.visibilityState === 'visible',
          videoShown: videoVisivel(),
          msSinceLastRecovery: lastPresentationRecoveryAt ? agora - lastPresentationRecoveryAt : Infinity
        })) {
          recuperarExibicaoDoVideo(msSemPintar);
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
  presentationMonitor?.stop();
  if (statsTimer) {
    clearInterval(statsTimer);
    statsTimer = null;
  }
}

function teardownClient(targetState, reason) {
  recuperacao.cancel();
  concluirEsperaDoVideo('failed');
  pedidoAtivo = null;
  jaConectou = false;
  saveStreamRequest(globalThis.sessionStorage, null);
  esconderAvisoRtc();
  inputController.setGameMode(false);
  atualizarModoJogo();
  setStreamingUi(false);
  inputController.sendReleaseAll();
  inputController.setDataChannel(null);
  inputController.setMoveChannel(null);
  stopMetricsReporting();
  receiver.close();
  signaling.close();
  sessionToken = null;
  fase = 'pairing';
  ajustesAbertos = false;
  aplicarLayout();
  barra.hide();
  stateMachine.transitionTo(targetState, reason);
}

function enderecoDaSinalizacao() {
  const proto = window.location.protocol === 'https:' ? 'wss:' : 'ws:';
  return `${proto}//${window.location.host}/ws/signaling`;
}

function nomeDesteAparelho() {
  return navigator.userAgent.includes('CrOS') ? 'Chromebook-CrOS' : 'Browser-Client';
}

async function parearComPin(pin, rememberDevice) {
  recuperacao.cancel();
  try {
    showError('');
    sessionToken = null;
    stateMachine.transitionTo(SessionStates.Authenticating, 'Connecting to Windows Agent');
    await signaling.connect(enderecoDaSinalizacao());
    signaling.send(buildAuthPayload({ pin, rememberDevice, clientName: nomeDesteAparelho() }));
  } catch {
    stateMachine.transitionTo(SessionStates.Disconnected, 'Failed to open WebSocket');
    showError(PC_FORA_DO_AR);
  }
}

/// Com a chave salva, a tela do PIN também reconecta sem ele (depois de
/// "Encerrar", ou quando outro aparelho assumiu).
function atualizarBotaoParear() {
  if (!els.connectBtn) return;
  const semPin = Boolean(loadPairedToken()) && !els.pinInput?.value;
  els.connectBtn.textContent = semPin ? 'Reconectar' : 'Parear';
  if (els.pinInput) els.pinInput.placeholder = semPin ? '······' : '000000';
}

els.connectBtn.addEventListener('click', async () => {
  const pin = els.pinInput.value.trim();
  if (!pin && loadPairedToken()) {
    showError('');
    recuperacao.begin('reconexão pedida');
    return;
  }
  if (!/^\d{6}$/.test(pin)) {
    showError('O PIN tem 6 dígitos. Ele aparece no painel do Second Monitor, no PC.');
    if (els.pinInput) els.pinInput.focus();
    return;
  }
  const remember = els.rememberCheckbox ? els.rememberCheckbox.checked : false;
  await parearComPin(pin, remember);
});

// Modo escolhido no último "Iniciar/Aplicar": 'virtual' ou o índice do monitor.
let modoPedido = null;

els.startStreamBtn.addEventListener('click', () => {
  if (!sessionToken) return;

  // Estender = monitor virtual; duplicar = índice do monitor escolhido.
  pedidoAtivo = {
    selectedDisplay: modoTela === 'extend' ? 'virtual' : (els.sourceSelect?.value || '0'),
    displayName: modoTela === 'extend' ? null : (monitorEscolhido()?.name ?? null),
    resolution: resolucaoPedida(),
    fps: Number(els.fpsSelect.value) || 30,
    placement: els.placementSelect ? els.placementSelect.value : 'Right'
  };
  latenciaAuto = createAutoLatencyState(); // sessão nova começa no mínimo
  quadroDoPcMs = 0;

  if (recuperacao.active || !signaling.isOpen) {
    recuperacao.cancel();
    recuperacao.begin('transmissão pedida');
  } else {
    enviarPedido();
  }
});

function enviarPedido() {
  const pedido = resolveSourceDisplay(pedidoAtivo, monitoresDoPc);
  if (!pedido) return;
  modoPedido = pedido.selectedDisplay;
  setStreamingUi(true);
  signaling.send(buildStartSessionPayload({
    sessionToken,
    selectedDisplay: pedido.selectedDisplay,
    resolution: pedido.resolution,
    fps: pedido.fps,
    placement: pedido.placement,
    fallbackDisplayIndex: 0,
    latencyMode: modoLatenciaAtual(),
    audioEnabled: somLigado
  }));
}

if (els.settingsToggleBtn) {
  els.settingsToggleBtn.addEventListener('click', () => {
    ajustesAbertos = !ajustesAbertos;
    aplicarLayout();
    if (!ajustesAbertos) mostrarBarra();
  });
}

if (els.configCancelBtn) {
  els.configCancelBtn.addEventListener('click', () => {
    ajustesAbertos = false;
    aplicarLayout();
    mostrarBarra();
    if (tecladoNaBarra.isActive) els.settingsToggleBtn?.focus();
  });
}

// O Enter no campo do PIN dispara o clique do botão Parear; o envio do
// formulário em si nunca deve recarregar a página.
if (els.pairingForm) {
  els.pairingForm.addEventListener('submit', (ev) => ev.preventDefault());
}
if (els.pinInput) {
  els.pinInput.addEventListener('input', () => {
    const digitos = els.pinInput.value.replace(/\D/g, '').slice(0, 6);
    if (digitos !== els.pinInput.value) els.pinInput.value = digitos;
    atualizarBotaoParear();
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

// ---------- Atalhos do sistema só para o PC (Keyboard Lock) ----------
// Em tela cheia o Chrome deixa a página capturar até os atalhos do próprio
// Chromebook (Alt+Tab, tecla de busca, Alt+[ ]...): eles passam a agir só no
// PC. A API só existe em conexão segura (https, ou localhost); no endereço
// http da rede local o Chromebook continua com os atalhos dele e o controlador
// de entrada evita que o pedaço que sobra (o Alt sozinho) chegue ao PC.
const keyboardLockDisponivel = Boolean(navigator.keyboard && typeof navigator.keyboard.lock === 'function');
let avisoSemLockMostrado = false;

async function atualizarCapturaDeAtalhos() {
  const emTelaCheia = Boolean(document.fullscreenElement);
  if (!emTelaCheia || fase !== 'streaming') {
    if (keyboardLockDisponivel) {
      try { navigator.keyboard.unlock(); } catch {}
    }
    inputController.setKeyboardLocked(false);
    return;
  }

  if (!keyboardLockDisponivel) {
    if (!avisoSemLockMostrado) {
      avisoSemLockMostrado = true;
      mostrarAviso(
        'Neste endereço (http) o Chromebook não deixa a página capturar Alt+Tab: ele continua trocando as janelas do Chromebook. Abra pelo endereço https do painel (túnel) para mandar esses atalhos ao PC.',
        { tom: 'info', duracaoMs: 10000 }
      );
    }
    return;
  }

  try {
    // Sem lista = todas as teclas, inclusive Alt+Tab e a tecla de busca.
    await navigator.keyboard.lock();
    const travado = Boolean(document.fullscreenElement) && fase === 'streaming';
    const acabouDeTravar = travado && !inputController.isKeyboardLocked;
    inputController.setKeyboardLocked(travado);
    if (acabouDeTravar) {
      mostrarAviso('Atalhos como Alt+Tab agora vão só para o PC. Segure Esc para sair da tela cheia.', { tom: 'info', duracaoMs: 5000 });
    }
  } catch {
    inputController.setKeyboardLocked(false);
  }
}

document.addEventListener('fullscreenchange', () => {
  const emTelaCheia = Boolean(document.fullscreenElement);
  els.fullscreenBtn.setAttribute('aria-pressed', String(emTelaCheia));
  els.fullscreenBtn.dataset.tip = emTelaCheia ? 'Sair da tela cheia (F4)' : 'Tela cheia (F4)';
  atualizarCapturaDeAtalhos();
});

function toggleFullscreen() {
  // Tela cheia na página inteira (não só no <video>): a barra de controles
  // continua acessível pelo topo.
  if (!document.fullscreenElement) {
    if (document.documentElement.requestFullscreen) {
      document.documentElement.requestFullscreen().catch(() => {});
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
    if (els.closeShortcutsBtn) els.closeShortcutsBtn.focus();
  }
}

function closeShortcutsModal() {
  if (els.shortcutsModal) {
    if (tecladoNaBarra.isActive) els.shortcutsBtn?.focus();
    els.shortcutsModal.hidden = true;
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
  } else if (e.key === 'Escape' && els.shortcutsModal && !els.shortcutsModal.hidden) {
    closeShortcutsModal();
  }
});

// Com a chave deste aparelho salva, entra sozinho. Se a aba foi recarregada no
// meio de uma transmissão (F5, falta de memória), ela volta também.
aplicarLayout();
if (loadPairedToken()) {
  pedidoAtivo = loadStreamRequest(globalThis.sessionStorage);
  jaConectou = Boolean(pedidoAtivo);
  if (pedidoAtivo) modoPreferido = pedidoAtivo.selectedDisplay === 'virtual' ? 'extend' : 'duplicate';
  recuperacao.begin('abrindo a página');
} else if (els.pinInput) {
  els.pinInput.focus();
}
