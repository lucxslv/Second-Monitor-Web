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
  fallbackDisplayIndex = 0
}) {
  const [width, height] = (resolution || '1280x720').split('x').map(Number);
  const parsedFps = Number(fps) || 30;
  const isVirtual = String(selectedDisplay).toLowerCase() === 'virtual';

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
      fps: parsedFps
    };
  }

  return {
    type: 'start_session',
    sessionToken,
    useVirtualDisplay: false,
    displayIndex: Number(selectedDisplay) || 0,
    width: width || 1280,
    height: height || 720,
    fps: parsedFps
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
    bitrateKbps: stats.bitrateKbps ?? 0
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

export const PAIRED_TOKEN_STORAGE_KEY = 'second_monitor_paired_token';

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
    return s.getItem(PAIRED_TOKEN_STORAGE_KEY) || null;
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
