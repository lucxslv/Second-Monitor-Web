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

  if (isVirtual) {
    return {
      type: 'start_session',
      sessionToken,
      useVirtualDisplay: true,
      virtualDisplayPlacement: placement === 'Left' ? 'Left' : 'Right',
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

