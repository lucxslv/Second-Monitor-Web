import { PendingIceQueue } from './ice-queue.js';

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
    for (const cand of queued) {
      await pc.addIceCandidate(cand);
    }

    const answer = await pc.createAnswer();
    await pc.setLocalDescription(answer);
    return answer.sdp;
  }

  async addServerIceCandidate(candidateDto) {
    const result = this.#iceQueue.enqueueOrReady(candidateDto);
    if (result.ready && this.#pc) {
      await this.#pc.addIceCandidate(result.candidate);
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
