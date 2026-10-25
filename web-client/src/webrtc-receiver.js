import { PendingIceQueue } from './ice-queue.js';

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

export function applyZeroPlayoutDelay(receiver) {
  let applied = false;
  if (receiver) {
    if ('playoutDelayHint' in receiver) {
      try {
        receiver.playoutDelayHint = 0;
        applied = true;
      } catch {
        // Ignore
      }
    }
    if ('jitterBufferTarget' in receiver) {
      try {
        receiver.jitterBufferTarget = 0;
        applied = true;
      } catch {
        // Ignore
      }
    }
  }
  return applied;
}

export class WebRtcReceiver {
  #pc = null;
  #iceQueue = new PendingIceQueue(64);
  #videoElement;
  #onLocalCandidate;
  #onConnectionState;
  #onDataChannel;

  constructor(videoElement, { onLocalCandidate, onConnectionState, onDataChannel = null }) {
    this.#videoElement = videoElement;
    this.#onLocalCandidate = onLocalCandidate;
    this.#onConnectionState = onConnectionState;
    this.#onDataChannel = onDataChannel;
  }

  get peerConnection() {
    return this.#pc;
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
        if (channel && channel.label === 'control' && this.#onDataChannel) {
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
            if (event?.receiver) {
              const isChromebook = navigator.userAgent.includes('CrOS');
              if (!isChromebook) {
                applyZeroPlayoutDelay(event.receiver);
              }
            }

            if (this.#videoElement) {
          if (event.streams && event.streams[0]) {
            this.#videoElement.srcObject = event.streams[0];
          } else {
            const stream = new MediaStream([event.track]);
            this.#videoElement.srcObject = stream;
          }
          this.#videoElement.play().catch(() => {});
        }
      };
    }

    await pc.setRemoteDescription({ type: 'offer', sdp: sdpOffer });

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
    await pc.setLocalDescription(answer);
    return answer.sdp;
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
  }
}
