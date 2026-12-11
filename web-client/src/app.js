import { ClientStateMachine, SessionStates } from './state-machine.js';
import { SignalingClient } from './signaling-client.js';
import { WebRtcReceiver } from './webrtc-receiver.js';
import { classifyStreamHealth, parseWebRtcStatsReport } from './metrics-collector.js';
import { RemoteInputController } from './input-controller.js';
import { computeVideoLayout } from './input-coordinates.js';
import {
  buildStartSessionPayload,
  chooseRecommendedResolution,
  physicalScreenSize,
  RESOLUTION_OPTIONS,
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
  gameModeBtn: document.getElementById('game-mode-btn'),
  endSessionBtn: document.getElementById('end-session-btn'),
  fullscreenBtn: document.getElementById('fullscreen-btn'),
  displaySelect: document.getElementById('display-select'),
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
  placementField: document.getElementById('placement-field'),
  placementHint: document.getElementById('placement-hint'),
  resolutionHint: document.getElementById('resolution-hint'),
  resolutionField: document.getElementById('resolution-field'),
  placementSlots: document.querySelectorAll('.arrangement .slot'),
  fpsSegs: document.querySelectorAll('.segmented .seg')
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
  if (els.configPanel) {
    els.configPanel.hidden = !(fase === 'setup' || (fase === 'streaming' && ajustesAbertos));
  }
  if (els.settingsToggleBtn) {
    els.settingsToggleBtn.setAttribute('aria-expanded', String(ajustesAbertos));
  }
  if (els.startStreamBtn) {
    els.startStreamBtn.textContent = fase === 'streaming' ? 'Aplicar' : 'Iniciar transmissão';
  }
  if (els.metricsHud) {
    els.metricsHud.hidden = !(fase === 'streaming' && metricasVisiveis && !ajustesAbertos);
  }
}

// ---------- Barra recolhível durante a transmissão ----------
let barraTimer = null;
let mouseNaBarra = false;

function mostrarBarra(ms = 2500) {
  document.body.classList.add('toolbar-visible');
  clearTimeout(barraTimer);
  barraTimer = setTimeout(recolherBarra, ms);
}

function recolherBarra() {
  if (fase !== 'streaming') return;
  // Fica visível enquanto o mouse está nela, os ajustes estão abertos ou a
  // conexão ainda não estabilizou (o estado precisa ficar à vista).
  if (mouseNaBarra || ajustesAbertos || stateMachine.state !== SessionStates.Connected) {
    barraTimer = setTimeout(recolherBarra, 1000);
    return;
  }
  document.body.classList.remove('toolbar-visible');
}

// A barra só aparece quando o mouse ENCOSTA na borda de cima e para ali um
// instante. Antes qualquer movimento nos 56 px do topo a abria: ela cobria
// abas, barras de título e menus do PC justo quando o usuário ia clicar neles.
const BORDA_TOPO_PX = 3;
const ESPERA_BORDA_MS = 250;
let bordaTimer = null;

function cancelarEsperaBorda() {
  if (bordaTimer) clearTimeout(bordaTimer);
  bordaTimer = null;
}

window.addEventListener('pointermove', (ev) => {
  if (ev.pointerType !== 'mouse' || fase !== 'streaming' || document.pointerLockElement) return;
  // Botão pressionado = arrasto no PC (ex.: janela levada ao topo): não abre.
  if (ev.clientY <= BORDA_TOPO_PX && ev.buttons === 0) {
    if (!bordaTimer && !document.body.classList.contains('toolbar-visible')) {
      bordaTimer = setTimeout(() => {
        bordaTimer = null;
        if (fase === 'streaming') mostrarBarra();
      }, ESPERA_BORDA_MS);
    }
  } else {
    cancelarEsperaBorda();
  }
});
if (els.topbar) {
  els.topbar.addEventListener('mouseenter', () => { mouseNaBarra = true; });
  els.topbar.addEventListener('mouseleave', () => { mouseNaBarra = false; });
}
if (els.topbarHandle) {
  els.topbarHandle.addEventListener('pointerdown', (ev) => {
    ev.stopPropagation();
    mostrarBarra(4000);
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

sincronizarPosicao();
sincronizarFps();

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
let iceServers = [];
let iceTransportPolicy = 'all';
let statsTimer = null;
let prevStatsSample = null;
let consecutiveStallTicks = 0;
let linkStallTicks = 0;
let avisoStallExibido = false;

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
    els.toggleInputBtn.textContent = enabled ? 'Controle ligado' : 'Só visualizar';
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
    els.gameModeBtn.textContent = ligado ? (locked ? 'Mouse travado' : 'Modo jogo: clique no vídeo') : 'Modo jogo';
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
              mostrarAvisoRtc('O vídeo está passando pelo relay TURN da Cloudflare. Funciona, com um pouco mais de atraso que a conexão direta.', 'ok', 8000);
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
        'O vídeo não encontrou caminho direto entre este aparelho e o PC pela internet. ' +
        'No PC, abra o painel do Second Monitor › Internet › Relay de vídeo (TURN), configure e conecte de novo.',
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
  els.stateBadge.textContent = ROTULOS_ESTADO[newState] || newState;
  els.stateBadge.dataset.state = newState;
  els.stateBadge.title = reason || '';
  if (newState === SessionStates.Failed) {
    showError('A conexão com o PC caiu. Encerre e conecte de novo.');
  } else if (newState === SessionStates.Revoked) {
    showError('O PC encerrou o acesso deste aparelho. Digite um novo PIN para parear.');
  }
  if (els.offlineBanner) {
    els.offlineBanner.hidden = newState !== SessionStates.Recovering;
  }
  if (newState !== SessionStates.Connected && fase === 'streaming') {
    mostrarBarra(); // estado instável: a barra aparece e fica até estabilizar
  }
});

signaling.on('auth_response', (msg) => {
  if (!msg.success) {
    if (msg.errorCode === 'UNAUTHORIZED' || msg.errorCode === 'INVALID_PIN') {
      clearPairedToken();
      if (els.pinInput) {
        els.pinInput.value = '';
        els.pinInput.placeholder = '000000';
      }
      fase = 'pairing';
      aplicarLayout();
    }
    stateMachine.transitionTo(SessionStates.Disconnected, msg.message);
    showError(mensagemDeAuth(msg));
    if (els.pinInput) els.pinInput.focus();
    return;
  }

  showError('');
  sessionToken = msg.sessionToken;
  iceServers = msg.iceServers || [];
  iceTransportPolicy = msg.iceTransportPolicy || 'all';

  if (msg.pairedToken) {
    savePairedToken(msg.pairedToken);
  }

  if (els.offlineBanner) {
    els.offlineBanner.hidden = true;
  }

  if (typeof msg.inputEnabled === 'boolean') {
    inputController.setEnabled(msg.inputEnabled, false);
  }

  // Estender (monitor virtual) x duplicar um monitor que já existe no PC.
  els.displaySelect.innerHTML = '';
  if (msg.virtualDisplaySupported) {
    const grupoEstender = document.createElement('optgroup');
    grupoEstender.label = 'Estender a área de trabalho';
    const vOpt = document.createElement('option');
    vOpt.value = 'virtual';
    vOpt.textContent = 'Novo monitor ao lado do PC';
    vOpt.title = `Driver: ${msg.virtualDisplayDriverName || 'IDD'}`;
    vOpt.selected = true;
    grupoEstender.appendChild(vOpt);
    els.displaySelect.appendChild(grupoEstender);
  }

  const grupoDuplicar = document.createElement('optgroup');
  grupoDuplicar.label = 'Duplicar um monitor do PC';
  for (const d of msg.displays || []) {
    const opt = document.createElement('option');
    opt.value = String(d.index);
    const nome = String(d.name || `Monitor ${d.index + 1}`).replace(/^\\\\\.\\/, '');
    opt.textContent = `${nome} · ${d.width} × ${d.height}${d.isPrimary ? ' · principal' : ''}`;
    if (!msg.virtualDisplaySupported && d.isPrimary) {
      opt.selected = true;
    }
    grupoDuplicar.appendChild(opt);
  }
  if (grupoDuplicar.children.length) {
    els.displaySelect.appendChild(grupoDuplicar);
  }

  // Padrão: a resolução real desta tela, na proporção dela. Antes todo
  // Chromebook recebia 1366x768 (16:9): em telas 3:2/16:10 sobravam faixas
  // pretas e em telas Full HD a imagem ficava borrada.
  if (els.resolutionSelect) {
    preencherResolucoes();
  }
  if (els.fpsSelect) {
    els.fpsSelect.value = '60';
  }
  sincronizarFps();
  sincronizarPosicao();

  fase = 'setup';
  setStreamingUi(false);
  updatePlacementVisibility();
  stateMachine.transitionTo(SessionStates.Authorized, 'Session authorized');
});

// Modo recomendado para esta tela (ver chooseRecommendedResolution): vem
// selecionado na lista do modo "duplicar".
let resolucaoRecomendada = '1366x768';

function preencherResolucoes() {
  const scr = window.screen || {};
  const tela = physicalScreenSize(scr.width, scr.height, window.devicePixelRatio || 1);
  const recomendada = chooseRecommendedResolution(tela.width, tela.height);
  resolucaoRecomendada = `${recomendada.width}x${recomendada.height}`;

  els.resolutionSelect.innerHTML = '';
  for (const o of RESOLUTION_OPTIONS) {
    const opt = document.createElement('option');
    opt.value = `${o.width}x${o.height}`;
    const recomendado = opt.value === resolucaoRecomendada;
    opt.textContent = `${o.width} × ${o.height} · ${o.label}${recomendado ? ' (recomendado)' : ''}`;
    els.resolutionSelect.appendChild(opt);
  }
  els.resolutionSelect.value = resolucaoRecomendada;

  if (els.resolutionHint) {
    const exata = recomendada.width === tela.width && recomendada.height === tela.height;
    els.resolutionHint.textContent = exata
      ? `Igual à tela deste aparelho (${tela.width} × ${tela.height}): preenche tudo em tela cheia (F4).`
      : `Tela deste aparelho: ${tela.width} × ${tela.height}. O recomendado é o modo mais próximo que cabe nela.`;
  }
}

// "Novo monitor ao lado do PC" (Chromebook como monitor principal) usa sempre
// 1366 x 768: a configuração testada no Chromebook. Tamanhos maiores no monitor
// virtual travavam o vídeo no primeiro quadro. A lista de resoluções vale só
// para "duplicar um monitor do PC", onde 1080p funciona normalmente.
const RESOLUCAO_MONITOR_VIRTUAL = '1366x768';

function resolucaoPedida() {
  return els.displaySelect.value === 'virtual' ? RESOLUCAO_MONITOR_VIRTUAL : els.resolutionSelect.value;
}

function updatePlacementVisibility() {
  // Monitor virtual: tem posição, mas a resolução é fixa (campo escondido).
  // Duplicar: não tem lado, mas a resolução da transmissão é escolhida aqui.
  const estender = els.displaySelect.value === 'virtual';
  if (els.placementField) {
    els.placementField.hidden = !estender;
  }
  if (els.resolutionField) {
    els.resolutionField.hidden = estender;
  }
}

els.displaySelect.addEventListener('change', updatePlacementVisibility);

// ---------- Encaixe do vídeo na tela ----------
// O quadro chega com a largura completada até múltiplo de 16 (1366 de tela em
// 1376); o agente diz qual é a parte útil. O vídeo é posicionado para que essa
// parte preencha a tela e a sobra fique fora dela.
let conteudoVideo = { width: 0, height: 0 };

function ajustarVideo() {
  const video = els.video;
  const palco = video?.parentElement;
  if (!video || !palco) return;
  const caixa = palco.getBoundingClientRect();
  const layout = computeVideoLayout(
    caixa.width, caixa.height,
    video.videoWidth, video.videoHeight,
    conteudoVideo.width, conteudoVideo.height
  );
  if (!layout) {
    // Sem quadro ainda: volta ao CSS padrão (contain).
    for (const prop of ['left', 'top', 'width', 'height', 'objectFit', 'inset']) video.style[prop] = '';
    return;
  }
  video.style.inset = 'auto';
  video.style.left = `${layout.left}px`;
  video.style.top = `${layout.top}px`;
  video.style.width = `${layout.width}px`;
  video.style.height = `${layout.height}px`;
  video.style.objectFit = 'fill';
}

if (els.video) {
  els.video.addEventListener('resize', ajustarVideo);          // tamanho do quadro mudou
  els.video.addEventListener('loadedmetadata', ajustarVideo);
}
window.addEventListener('resize', ajustarVideo);
document.addEventListener('fullscreenchange', ajustarVideo);
// O palco também muda de tamanho sem a janela mudar (painel de ajustes).
if (typeof ResizeObserver === 'function' && els.video?.parentElement) {
  new ResizeObserver(ajustarVideo).observe(els.video.parentElement);
}

signaling.on('webrtc_offer', async (msg) => {
  try {
    const isRestart = shouldPerformIceRestart(msg);
    if (Number(msg.videoContentWidth) > 0 && Number(msg.videoContentHeight) > 0) {
      conteudoVideo = { width: Number(msg.videoContentWidth), height: Number(msg.videoContentHeight) };
    } else if (!isRestart) {
      conteudoVideo = { width: 0, height: 0 }; // agente antigo: o quadro inteiro é útil
    }
    ajustarVideo();
    if (!isRestart) {
      setStreamingUi(true);
      stateMachine.transitionTo(SessionStates.Negotiating, 'Received SDP offer from Windows Agent');
    }
    if (typeof msg.inputEnabled === 'boolean') {
      inputController.setEnabled(msg.inputEnabled, false);
    }
    if (msg.virtualDisplayActive) {
      mostrarAviso(''); // monitor virtual subiu limpo: some qualquer aviso anterior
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
  els.mCapture.textContent = `${m.captureDurationMs?.toFixed(2) ?? '–'} ms · ${m.width} × ${m.height}`;
  els.mEncode.textContent = `${m.encodeDurationMs?.toFixed(2) ?? '–'} ms · ${m.encodedFps ?? 0} fps`;
  els.mTransport.textContent = `RTT ${m.rttMs ?? '–'} ms · jitter ${m.jitterMs ?? '–'} ms · perdas ${m.packetsLost ?? 0} · ${m.bitrateKbps ?? 0} kbps`;
  els.mDecode.textContent = `${m.avgDecodeTimeMs ?? '–'} ms/quadro · ${m.framesDecoded ?? 0} quadros`;
  els.mRender.textContent = `${m.renderedFps ?? '–'} fps · ${m.framesDropped ?? 0} descartados`;
  els.mAgent.textContent = `CPU ${m.agentCpuPercent ?? 0}% · ${m.agentMemoryMb ?? 0} MB`;
});

signaling.on('session_state', (msg) => {
  if (msg.state && SessionStates[msg.state]) {
    stateMachine.transitionTo(SessionStates[msg.state]);
  }
});

signaling.on('error', (msg) => {
  showError(msg.message || 'O PC recusou o comando.');
  if (msg.errorCode === 'UNAUTHORIZED') {
    clearPairedToken();
    if (els.pinInput) {
      els.pinInput.value = '';
      els.pinInput.placeholder = '000000';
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
        const { packetsAreMoving, decoderStuck } = classifyStreamHealth(payload, prevStatsSample);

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
              'O vídeo parou de chegar. O PC continua transmitindo; tentando recuperar…',
              'erro'
            );
          }

          if (linkStallTicks >= 15) {
            mostrarAvisoRtc(
              'Sem imagem há 15 segundos. Reiniciando a conexão…',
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
  inputController.setGameMode(false);
  atualizarModoJogo();
  setStreamingUi(false);
  inputController.sendReleaseAll();
  inputController.setDataChannel(null);
  stopMetricsReporting();
  receiver.close();
  signaling.close();
  sessionToken = null;
  fase = 'pairing';
  ajustesAbertos = false;
  aplicarLayout();
  document.body.classList.remove('toolbar-visible');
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
    showError('Não foi possível falar com o PC. Confira se o Second Monitor está aberto no Windows e se os dois aparelhos estão na mesma rede.');
  }
}

els.connectBtn.addEventListener('click', async () => {
  const pin = els.pinInput.value.trim();
  if (!/^\d{6}$/.test(pin)) {
    showError('O PIN tem 6 dígitos. Ele aparece no painel do Second Monitor, no PC.');
    if (els.pinInput) els.pinInput.focus();
    return;
  }
  const remember = els.rememberCheckbox ? els.rememberCheckbox.checked : false;
  await performAuthentication({ pin, rememberDevice: remember });
});

// Modo escolhido no último "Iniciar/Aplicar": 'virtual' ou o índice do monitor.
let modoPedido = null;

els.startStreamBtn.addEventListener('click', () => {
  if (!sessionToken) return;

  modoPedido = els.displaySelect.value;
  setStreamingUi(true);

  const payload = buildStartSessionPayload({
    sessionToken,
    selectedDisplay: els.displaySelect.value,
    resolution: resolucaoPedida(),
    fps: Number(els.fpsSelect.value) || 30,
    placement: els.placementSelect ? els.placementSelect.value : 'Right',
    fallbackDisplayIndex: 0
  });

  signaling.send(payload);
});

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

// Auto-reconnect with persistent pairedToken if present in browser storage
const savedToken = loadPairedToken();
if (savedToken) {
  if (els.pinInput) {
    els.pinInput.placeholder = '······';
  }
  performAuthentication({ pairedToken: savedToken, rememberDevice: true });
}

aplicarLayout();
if (!savedToken && els.pinInput) {
  els.pinInput.focus();
}
