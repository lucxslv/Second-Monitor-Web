import { PendingIceQueue } from './ice-queue.js';
import { enableOpusStereo, tagMediaStreams } from './audio-output.js';

export function normalizeIceCandidate(candidateDto) {
  if (!candidateDto || !candidateDto.candidate) return null;
  let cand = String(candidateDto.candidate).trim();
  if (!cand) return null;
  if (!cand.startsWith('candidate:')) {
    cand = 'candidate:' + cand;
  }
  return {
    candidate: cand,
    sdpMid: candidateDto.sdpMid != null ? String(candidateDto.sdpMid) : '0',
    sdpMLineIndex: candidateDto.sdpMLineIndex != null ? Number(candidateDto.sdpMLineIndex) : 0
  };
}

export function applyZeroPlayoutDelay(receiver, targetSeconds = 0) {
  let applied = false;
  if (receiver) {
    const target = Math.max(0, Number(targetSeconds) || 0);
    if ('playoutDelayHint' in receiver) {
      try {
        receiver.playoutDelayHint = target;
        applied = true;
      } catch {
        // Ignore
      }
    }
    if ('jitterBufferTarget' in receiver) {
      try {
        receiver.jitterBufferTarget = target;
        applied = true;
      } catch {
        // Ignore
      }
    }
  }
  return applied;
}

// Alvo de playout (em segundos) para o receiver:
//   0     -> latência mínima (desktop / rede estável)
//   0.03  -> ~30ms: buffer mínimo que absorve reordenação/micro-jitter do Wi-Fi
//            sem causar os stalls de decoder que o zero provocava no ChromeOS
//   null  -> jitter buffer adaptativo padrão do navegador (mais suave, mais atraso)
//
// Sobrescrita em runtime via URL: ?playout=<ms> ou ?playout=auto
// (ex.: http://192.168.0.190:5000/?playout=0 testa a latência mínima no CrOS).
export function resolvePlayoutTarget() {
  const param = new URLSearchParams(window.location.search).get('playout');
  if (param !== null) {
    if (param.trim().toLowerCase() === 'auto') return null;
    const ms = Number(param);
    if (Number.isFinite(ms) && ms >= 0) return ms / 1000;
  }

  // PADRAO: AUTO (null) — o jitter buffer adaptativo do Chrome gerencia sozinho.
  //
  // Historico: o padrao anterior forçava playoutDelayHint ~0 (desktop) / 0.03
  // (Chromebook) — buffer quase sem folga. Em rede perfeita (loopback/cabo)
  // rendia latencia minima; em Wi-Fi real, TODO soluço de RTT virava flush de
  // quadros (metricas de producao: RTT 449ms -> drop:18) e o pipeline de
  // decodificacao travava PERMANENTEMENTE — recebendo keyframes inteiros
  // (bursts de kbps 5000) sem nunca mais decodificar. Toda sessao morria em
  // 2-7 segundos no Chromebook por Wi-Fi.
  //
  // Para afinar latencia manualmente: ?playout=40 (ms) na URL; ?playout=auto
  // e explicito. Sem o parametro, o Chrome adaptativo e a melhor relacao
  // confiabilidade/latencia para um monitor secundario.
  return null;
}

export class WebRtcReceiver {
  #pc = null;
  #iceQueue = new PendingIceQueue(64);
  #videoElement;
  #audioElement;
  #onLocalCandidate;
  #onConnectionState;
  #onDataChannel;
  #onAudioTrack;

  constructor(videoElement, { onLocalCandidate, onConnectionState, onDataChannel = null, audioElement = null, onAudioTrack = null }) {
    this.#videoElement = videoElement;
    this.#audioElement = audioElement;
    this.#onLocalCandidate = onLocalCandidate;
    this.#onConnectionState = onConnectionState;
    this.#onDataChannel = onDataChannel;
    this.#onAudioTrack = onAudioTrack;
  }

  get peerConnection() {
    return this.#pc;
  }

  /// Tipo do candidato selecionado ('relay' quando o video chega via TURN,
  /// 'srflx'/'host' em P2P direto). Null antes de conectar ou em falha.
  async getSelectedCandidateType() {
    const pc = this.#pc;
    if (!pc) return null;
    try {
      const stats = await pc.getStats();
      let selectedPair = null;
      stats.forEach((report) => {
        if (report.type === 'candidate-pair' && (report.selected || report.nominated) && report.state === 'succeeded') {
          selectedPair = report;
        }
      });
      if (!selectedPair) return null;
      const local = stats.get(selectedPair.localCandidateId);
      return local ? local.candidateType ?? null : null;
    } catch {
      return null;
    }
  }

  async handleOfferAndCreateAnswer(sdpOffer, iceServers, iceTransportPolicy = 'all', isIceRestart = false) {
    let pc = this.#pc;

    if (isIceRestart && pc && pc.signalingState !== 'closed') {
      if (typeof pc.setConfiguration === 'function') {
        try {
          pc.setConfiguration({
            iceServers: iceServers || [{ urls: ['stun:stun.l.google.com:19302'] }],
            iceTransportPolicy: iceTransportPolicy === 'relay' ? 'relay' : 'all'
          });
        } catch {
          // Fallback if browser environment restricts setConfiguration
        }
      }
      this.#iceQueue.reset();
    } else {
      this.close();

      const config = {
        iceServers: iceServers || [{ urls: ['stun:stun.l.google.com:19302'] }],
        iceTransportPolicy: iceTransportPolicy === 'relay' ? 'relay' : 'all'
      };

      pc = new RTCPeerConnection(config);
      this.#pc = pc;

      pc.ondatachannel = (event) => {
        const channel = event.channel;
        // 'control': cliques, teclas e o resto, em ordem. 'input-move': so o
        // movimento do mouse, sem ordem (um pacote perdido nao segura os seguintes).
        if (channel && (channel.label === 'control' || channel.label === 'input-move') && this.#onDataChannel) {
          this.#onDataChannel(channel);
        }
      };

      pc.onicecandidate = (event) => {
        if (event.candidate && this.#onLocalCandidate) {
          this.#onLocalCandidate({
            candidate: event.candidate.candidate,
            sdpMid: event.candidate.sdpMid ?? '0',
            sdpMLineIndex: event.candidate.sdpMLineIndex ?? 0
          });
        }
      };

      pc.onconnectionstatechange = () => {
        if (this.#onConnectionState) {
          this.#onConnectionState(pc.connectionState);
        }
      };

      pc.ontrack = (event) => {
        // Som do PC: elemento <audio> próprio; nunca troca a imagem do <video>.
        if (event?.track?.kind === 'audio') {
          if (this.#audioElement) {
            this.#audioElement.srcObject = new MediaStream([event.track]);
            if (this.#onAudioTrack) this.#onAudioTrack(this.#audioElement);
          }
          return;
        }

        if (event?.receiver) {
          const target = resolvePlayoutTarget();
          if (target !== null) {
            applyZeroPlayoutDelay(event.receiver, target);
          }
        }

        if (this.#videoElement) {
          this.#videoElement.srcObject = new MediaStream([event.track]);
          this.#videoElement.play().catch(() => {});
        }
      };
    }

    await pc.setRemoteDescription({ type: 'offer', sdp: tagMediaStreams(sdpOffer) });

    const queued = this.#iceQueue.markRemoteDescriptionSetAndDrain();
    for (const rawCand of queued) {
      const cand = normalizeIceCandidate(rawCand);
      if (cand) {
        try {
          await pc.addIceCandidate(cand);
        } catch (err) {
          console.warn('[WebRTC] Ignored ICE candidate error during drain:', err?.message || err);
        }
      }
    }

    const answer = await pc.createAnswer();
    const sdp = enableOpusStereo(answer.sdp);
    await pc.setLocalDescription({ type: 'answer', sdp });
    return sdp;
  }

  async addServerIceCandidate(candidateDto) {
    const cand = normalizeIceCandidate(candidateDto);
    if (!cand) return;

    const result = this.#iceQueue.enqueueOrReady(cand);
    if (result.ready && this.#pc && this.#pc.remoteDescription) {
      try {
        await this.#pc.addIceCandidate(result.candidate);
      } catch (err) {
        console.warn('[WebRTC] Ignored ICE candidate error:', err?.message || err);
      }
    }
  }

  close() {
    this.#iceQueue.reset();
    if (this.#pc) {
      try {
        this.#pc.close();
      } catch {
        // Ignore close errors
      }
      this.#pc = null;
    }
    if (this.#videoElement) {
      this.#videoElement.srcObject = null;
    }
    if (this.#audioElement) {
      this.#audioElement.srcObject = null;
    }
  }
}
