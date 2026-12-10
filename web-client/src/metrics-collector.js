/// Saude do stream entre duas amostras de getStats (1 s).
///
/// Decoder travado = nenhum quadro novo decodificado. NAO usa framesPerSecond:
/// o Chrome OMITE esse campo quando nada decodifica no ultimo segundo, entao o
/// antigo teste `renderedFps === 0` via `null` e nunca disparava — a tela ficava
/// congelada sem pedido de keyframe, sem aviso e sem o reinicio automatico.
export function classifyStreamHealth(payload, previousSample) {
  if (!payload || !previousSample) {
    return { packetsAreMoving: true, decoderStuck: false };
  }
  const packetsAreMoving = (payload.packetsReceived ?? 0) > (previousSample.packetsReceived ?? 0);
  const decoderStuck = (payload.framesDecoded ?? 0) <= (previousSample.framesDecoded ?? 0);
  return { packetsAreMoving, decoderStuck };
}

export function parseWebRtcStatsReport(statsIterable, previousSample, nowMs = Date.now()) {
  let rttMs = null;
  let jitterMs = null;
  let packetsLost = null;
  let packetsReceived = null;
  let bitrateKbps = null;
  let framesDecoded = null;
  let avgDecodeTimeMs = null;
  let renderedFps = null;
  let framesDropped = null;

  let currentBytesReceived = null;
  let currentTotalDecodeTime = null;

  for (const stat of statsIterable) {
    if (stat.type === 'candidate-pair') {
      const isCandidateActive = stat.selected === true || (stat.nominated && stat.state === 'succeeded');
      if (isCandidateActive && typeof stat.currentRoundTripTime === 'number') {
        const measuredRtt = Number((stat.currentRoundTripTime * 1000).toFixed(2));
        if (stat.selected === true || rttMs === null || measuredRtt < rttMs) {
          rttMs = measuredRtt;
        }
      }
    }

    if (stat.type === 'inbound-rtp' && (stat.kind === 'video' || stat.mediaType === 'video')) {
      if (typeof stat.jitter === 'number') {
        jitterMs = Number((stat.jitter * 1000).toFixed(2));
      }
      if (typeof stat.packetsLost === 'number') {
        packetsLost = stat.packetsLost;
      }
      if (typeof stat.packetsReceived === 'number') {
        packetsReceived = stat.packetsReceived;
      }
      if (typeof stat.bytesReceived === 'number') {
        currentBytesReceived = stat.bytesReceived;
      }
      if (typeof stat.framesDecoded === 'number') {
        framesDecoded = stat.framesDecoded;
      }
      if (typeof stat.totalDecodeTime === 'number') {
        currentTotalDecodeTime = stat.totalDecodeTime;
      }
      if (typeof stat.framesPerSecond === 'number') {
        renderedFps = Number(stat.framesPerSecond.toFixed(1));
      }
      if (typeof stat.framesDropped === 'number') {
        framesDropped = stat.framesDropped;
      }
    }
  }

  if (previousSample && typeof previousSample.timestampMs === 'number') {
    const elapsedMs = nowMs - previousSample.timestampMs;
    if (
      elapsedMs > 0 &&
      currentBytesReceived !== null &&
      typeof previousSample.bytesReceived === 'number' &&
      currentBytesReceived >= previousSample.bytesReceived
    ) {
      const deltaBytes = currentBytesReceived - previousSample.bytesReceived;
      bitrateKbps = Number(((deltaBytes * 8) / elapsedMs).toFixed(1));
    }

    if (
      framesDecoded !== null &&
      typeof previousSample.framesDecoded === 'number' &&
      currentTotalDecodeTime !== null &&
      typeof previousSample.totalDecodeTime === 'number'
    ) {
      const deltaFrames = framesDecoded - previousSample.framesDecoded;
      const deltaDecodeSec = currentTotalDecodeTime - previousSample.totalDecodeTime;
      if (deltaFrames > 0 && deltaDecodeSec >= 0) {
        avgDecodeTimeMs = Number(((deltaDecodeSec * 1000) / deltaFrames).toFixed(2));
      }
    }
  }

  const nextSample = {
    timestampMs: nowMs,
    bytesReceived: currentBytesReceived ?? 0,
    packetsReceived: packetsReceived ?? 0,
    framesDecoded: framesDecoded ?? 0,
    framesDropped: framesDropped ?? 0,
    totalDecodeTime: currentTotalDecodeTime ?? 0
  };

  return {
    payload: {
      rttMs,
      jitterMs,
      packetsLost,
      packetsReceived,
      bitrateKbps,
      framesDecoded,
      avgDecodeTimeMs,
      renderedFps,
      framesDropped
    },
    nextSample
  };
}
