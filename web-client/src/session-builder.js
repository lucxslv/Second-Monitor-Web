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



// Acima disso o encoder VP8 em CPU do PC nao segura 60 fps (≈ 1920 x 1200).
export const MAX_STREAM_PIXELS = 1920 * 1200;

/**
 * Resolução que preenche a tela deste aparelho: pixels reais (CSS x
 * devicePixelRatio), na proporção exata da tela. Telas muito densas
 * (ex.: 2400 x 1600) descem na MESMA proporção até MAX_STREAM_PIXELS: o
 * navegador amplia sem faixas pretas, só com um pouco menos de nitidez.
 */
export function computeNativeResolution(cssWidth, cssHeight, devicePixelRatio = 1, maxPixels = MAX_STREAM_PIXELS) {
  const dpr = Number(devicePixelRatio) > 0 ? Number(devicePixelRatio) : 1;
  let width = Math.round(Number(cssWidth) * dpr);
  let height = Math.round(Number(cssHeight) * dpr);
  if (!(width > 0) || !(height > 0)) {
    return { width: 1366, height: 768 };
  }

  const area = width * height;
  if (area > maxPixels) {
    const scale = Math.sqrt(maxPixels / area);
    width = Math.floor(width * scale);
    height = Math.floor(height * scale);
  }

  // Par: o croma do VP8 (4:2:0) anda de 2 em 2 pixels.
  return { width: width - (width % 2), height: height - (height % 2) };
}
