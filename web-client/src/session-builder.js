/**
 * Constrói o envelope de mensagem 'start_session' para o Agente Windows.
 * Trata alternância entre Monitor Virtual Estendido e monitores físicos existentes.
 */
export function buildStartSessionPayload({
  sessionToken,
  selectedDisplay = '0',
  resolution = '1280x720',
  fps = 30,
  placement = 'Right',
  fallbackDisplayIndex = 0,
  latencyMode = null,
  audioEnabled = null
}) {
  const [width, height] = (resolution || '1280x720').split('x').map(Number);
  const parsedFps = Number(fps) || 30;
  const isVirtual = String(selectedDisplay).toLowerCase() === 'virtual';

  // Atraso de exibicao pedido ao agente ('low' | 'stable'); sem ele, o padrao do agente.
  const latency = latencyMode === 'low' || latencyMode === 'stable' ? { latencyMode } : {};
  // Som do PC ligado/desligado; sem ele, o agente manda som.
  if (typeof audioEnabled === 'boolean') latency.audioEnabled = audioEnabled;

  const validPlacements = ['Left', 'Right', 'Above', 'Below'];
  const resolvedPlacement = validPlacements.includes(placement) ? placement : 'Right';

  if (isVirtual) {
    return {
      type: 'start_session',
      sessionToken,
      useVirtualDisplay: true,
      virtualDisplayPlacement: resolvedPlacement,
      displayIndex: Number(fallbackDisplayIndex) || 0,
      width: width || 1280,
      height: height || 720,
      fps: parsedFps,
      ...latency
    };
  }

  return {
    type: 'start_session',
    sessionToken,
    useVirtualDisplay: false,
    displayIndex: Number(selectedDisplay) || 0,
    width: width || 1280,
    height: height || 720,
    fps: parsedFps,
    ...latency
  };
}

/**
 * Constrói envelope de telemetria 'client_metrics' para o Agente Windows.
 */
export function buildClientMetricsPayload(sessionToken, stats = {}) {
  return {
    type: 'client_metrics',
    sessionToken,
    rttMs: stats.rttMs ?? 0,
    jitterMs: stats.jitterMs ?? 0,
    packetsLost: stats.packetsLost ?? 0,
    packetsReceived: stats.packetsReceived ?? 0,
    framesDecoded: stats.framesDecoded ?? 0,
    framesDropped: stats.framesDropped ?? 0,
    renderedFps: stats.renderedFps ?? 0,
    avgDecodeTimeMs: stats.avgDecodeTimeMs ?? 0,
    bitrateKbps: stats.bitrateKbps ?? 0,
    // Quadros PINTADOS pelo <video> (so quando o navegador mede); o agente
    // grava no JSONL ao lado de renderedFps, que e o que o decoder entrega.
    ...(typeof stats.presentedFps === 'number' ? { presentedFps: stats.presentedFps } : {}),
    presentationRecoveries: stats.presentationRecoveries ?? 0,
    ...(typeof stats.jitterBufferMs === 'number' ? { jitterBufferMs: stats.jitterBufferMs } : {}),
    ...(stats.latencyMode === 'low' || stats.latencyMode === 'stable' ? { latencyMode: stats.latencyMode } : {})
  };
}

/**
 * Avalia se a oferta recebida instrui reinício de candidatos ICE.
 */
export function shouldPerformIceRestart(offerMsg = {}) {
  return offerMsg.iceRestart === true;
}

/**
 * Determina a política de transporte ICE a partir do envelope do agente.
 */
export function determineIceTransportPolicy(offerMsg = {}, basePolicy = 'all') {
  if (offerMsg.forceRelay === true) {
    return 'relay';
  }
  return basePolicy || 'all';
}

export const PAIRED_TOKEN_STORAGE_KEY = 'dualweb_paired_token';
// Nome usado até a 1.0.11: ainda é lido para o aparelho já pareado não pedir PIN.
export const LEGACY_PAIRED_TOKEN_STORAGE_KEY = 'second_monitor_paired_token';

/**
 * Constrói payload de autenticação suportando tanto PIN de uso único quanto pairedToken persistente.
 */
export function buildAuthPayload({ pin, pairedToken, rememberDevice = false, clientName = 'Chromebook' } = {}) {
  const payload = {
    type: 'auth_request',
    rememberDevice: Boolean(rememberDevice),
    clientName: clientName || 'Chromebook'
  };

  if (typeof pairedToken === 'string' && pairedToken.trim().length > 0) {
    payload.pairedToken = pairedToken.trim();
  } else {
    payload.pin = typeof pin === 'string' ? pin.trim() : '';
  }

  return payload;
}

function getSafeStorage(storage) {
  if (storage) return storage;
  if (typeof localStorage !== 'undefined') return localStorage;
  return null;
}

/**
 * Salva a chave de pareamento persistente no armazenamento do navegador.
 */
export function savePairedToken(token, storage = null) {
  const s = getSafeStorage(storage);
  if (!s || !token) return false;
  try {
    s.setItem(PAIRED_TOKEN_STORAGE_KEY, String(token).trim());
    s.removeItem(LEGACY_PAIRED_TOKEN_STORAGE_KEY);
    return true;
  } catch {
    return false;
  }
}

/**
 * Carrega a chave de pareamento persistente do armazenamento do navegador.
 */
export function loadPairedToken(storage = null) {
  const s = getSafeStorage(storage);
  if (!s) return null;
  try {
    return s.getItem(PAIRED_TOKEN_STORAGE_KEY) || s.getItem(LEGACY_PAIRED_TOKEN_STORAGE_KEY) || null;
  } catch {
    return null;
  }
}

/**
 * Remove a chave de pareamento persistente (ex: ao receber UNAUTHORIZED ou ao desconectar).
 */
export function clearPairedToken(storage = null) {
  const s = getSafeStorage(storage);
  if (!s) return false;
  try {
    s.removeItem(PAIRED_TOKEN_STORAGE_KEY);
    s.removeItem(LEGACY_PAIRED_TOKEN_STORAGE_KEY);
    return true;
  } catch {
    return false;
  }
}



/**
 * Resoluções dos dois seletores (um por modo, ver app.js). São os modos do
 * driver de monitor virtual (virtual-display/driver/Driver.h, SupportedModes):
 * no modo "novo monitor" um tamanho fora da lista faria o Windows trocar de
 * modo no início da transmissão. No modo "duplicar" o agente reduz a captura.
 */
export const RESOLUTION_OPTIONS = Object.freeze([
  { width: 1280, height: 720, label: 'texto maior' },
  { width: 1366, height: 768, label: 'Chromebook HD' },
  { width: 1600, height: 900, label: 'mais espaço' },
  { width: 1920, height: 1080, label: 'Full HD, mais nitidez' },
  { width: 1920, height: 1200, label: 'telas 16:10' }
]);

/**
 * Tamanho físico da tela deste aparelho (CSS x devicePixelRatio), sem limite.
 */
export function physicalScreenSize(cssWidth, cssHeight, devicePixelRatio = 1) {
  const dpr = Number(devicePixelRatio) > 0 ? Number(devicePixelRatio) : 1;
  const width = Math.round(Number(cssWidth) * dpr);
  const height = Math.round(Number(cssHeight) * dpr);
  return width > 0 && height > 0 ? { width, height } : { width: 1366, height: 768 };
}

/**
 * Modo da lista para uma tela de screenWidth x screenHeight pixels físicos.
 *
 * 1. Só modos que cabem na tela (largura E altura). Um modo maior vira uma
 *    área de trabalho encolhida no Chromebook: texto minúsculo.
 * 2. Entre eles, a proporção mais próxima (menos faixa preta).
 * 3. Empate: o maior (mais nítido).
 * Se nenhum cabe (tela menor que 1280 x 720), o menor da proporção mais próxima.
 */
export function chooseRecommendedResolution(screenWidth, screenHeight, options = RESOLUTION_OPTIONS) {
  const usable = (options || []).filter((o) => o.width > 0 && o.height > 0);
  if (usable.length === 0) return null;
  if (!(screenWidth > 0) || !(screenHeight > 0)) {
    return usable.find((o) => o.width === 1366 && o.height === 768) || usable[0];
  }

  const wanted = screenWidth / screenHeight;
  const aspectDistance = (o) => Math.round(Math.abs(Math.log(o.width / o.height / wanted)) * 100) / 100;
  // 1% de folga: com zoom no ChromeOS, pixels CSS x devicePixelRatio dá 1365
  // numa tela de 1366, e 1366 x 768 deixava de "caber".
  const fitting = usable.filter((o) => o.width <= screenWidth * 1.01 && o.height <= screenHeight * 1.01);
  const pool = fitting.length > 0 ? fitting : usable;
  const preferLarger = fitting.length > 0;
  return [...pool].sort((x, y) => {
    const dx = aspectDistance(x);
    const dy = aspectDistance(y);
    if (dx !== dy) return dx - dy;
    const areaDiff = x.width * x.height - y.width * y.height;
    return preferLarger ? -areaDiff : areaDiff;
  })[0];
}

// ---------- Listas dos seletores de resolução ----------
// Presets que o painel oferece nos dois modos, do maior para o menor.
const PRESETS_PADRAO = Object.freeze([
  { width: 1920, height: 1080 },
  { width: 1600, height: 900 },
  { width: 1366, height: 768 },
  { width: 1280, height: 720 }
]);

// Acima disto o VP8 em software não segura 60 quadros por segundo: a
// resolução nativa de um monitor 1440p/4K não entra na lista.
const AREA_MAXIMA_TRANSMISSAO = 1920 * 1200;

const ehPar = (v, minimo) => Math.max(minimo, Math.floor(v / 2) * 2);

/**
 * Tamanho que o agente realmente transmite ao duplicar um monitor: o mesmo
 * cálculo de VideoFrameGeometry.FitToSource. Nunca amplia a captura e mantém
 * a proporção do monitor (a não ser que a diferença seja < 1%).
 */
export function fitToSource(requestedWidth, requestedHeight, sourceWidth, sourceHeight) {
  const boxW = Math.min(3840, Math.max(320, Number(requestedWidth) || 0));
  const boxH = Math.min(2400, Math.max(240, Number(requestedHeight) || 0));
  if (!(sourceWidth > 0) || !(sourceHeight > 0)) {
    return { width: ehPar(boxW, 320), height: ehPar(boxH, 240) };
  }
  const diferenca = (sourceWidth / sourceHeight) / (boxW / boxH);
  if (Math.abs(diferenca - 1) < 0.01) {
    return boxW >= sourceWidth && boxH >= sourceHeight
      ? { width: ehPar(sourceWidth, 320), height: ehPar(sourceHeight, 240) }
      : { width: ehPar(boxW, 320), height: ehPar(boxH, 240) };
  }
  const escala = Math.min(1, boxW / sourceWidth, boxH / sourceHeight);
  return {
    width: ehPar(Math.round(sourceWidth * escala), 320),
    height: ehPar(Math.round(sourceHeight * escala), 240)
  };
}

const chave = (o) => `${o.width}x${o.height}`;
const rotulo = (o, marca) => `${o.width} × ${o.height}${marca ? ` · ${marca}` : ''}`;

/**
 * Opções de um seletor de resolução, já com rótulos curtos e a escolhida.
 *
 * - mode 'extend' (Resolução do novo monitor): os modos que o driver do
 *   monitor virtual tem (RESOLUTION_OPTIONS). Vem marcado o padrão estável
 *   e o modo que coincide com a tela deste aparelho.
 * - mode 'duplicate' (Resolução da transmissão): os presets mais a resolução
 *   nativa do monitor escolhido. Cada opção mostra o tamanho que de fato vai
 *   na transmissão; tamanhos que dariam a mesma imagem aparecem uma vez só.
 *
 * Retorna { options: [{ value, text, width, height }], selected }.
 */
export function buildResolutionChoices({
  mode,
  screenWidth,
  screenHeight,
  source = null,
  defaultValue = '1366x768',
  current = null
} = {}) {
  if (mode === 'extend') {
    const modos = [...RESOLUTION_OPTIONS].sort((a, b) => b.width * b.height - a.width * a.height);
    const daTela = chooseRecommendedResolution(screenWidth, screenHeight, modos);
    const padrao = modos.some((o) => chave(o) === defaultValue) ? defaultValue : chave(modos[0]);
    const options = modos.map((o) => {
      const valor = chave(o);
      let marca = '';
      if (valor === padrao) marca = 'estável';
      else if (daTela && valor === chave(daTela)) marca = 'esta tela';
      else if (o.width * 10 === o.height * 16) marca = '16:10';
      return { value: valor, text: rotulo(o, marca), width: o.width, height: o.height };
    });
    const selected = options.some((o) => o.value === current) ? current : padrao;
    return { options, selected };
  }

  // Duplicar: caixas pedidas ao agente -> tamanho transmitido (sem repetir).
  const sw = Number(source?.width) || 0;
  const sh = Number(source?.height) || 0;
  const caixas = [...PRESETS_PADRAO];
  if (sw > 0 && sh > 0 && sw * sh <= AREA_MAXIMA_TRANSMISSAO) {
    caixas.unshift({ width: sw, height: sh, nativa: true });
  }
  const vistos = new Set();
  const candidatas = [];
  for (const caixa of caixas) {
    const saida = fitToSource(caixa.width, caixa.height, sw, sh);
    const k = chave(saida);
    if (vistos.has(k)) continue;
    vistos.add(k);
    candidatas.push({
      value: chave(caixa),
      width: saida.width,
      height: saida.height,
      nativa: Boolean(caixa.nativa) || (saida.width === ehPar(sw, 320) && saida.height === ehPar(sh, 240))
    });
  }
  candidatas.sort((a, b) => b.width * b.height - a.width * a.height);

  const recomendada = chooseRecommendedResolution(screenWidth, screenHeight, candidatas);
  const options = candidatas.map((o) => {
    let marca = '';
    if (recomendada && o.value === recomendada.value) marca = 'recomendado';
    else if (o.nativa) marca = 'nativa';
    return { value: o.value, text: rotulo(o, marca), width: o.width, height: o.height };
  });
  const selected = options.some((o) => o.value === current)
    ? current
    : (recomendada ? recomendada.value : options[0]?.value);
  return { options, selected };
}
