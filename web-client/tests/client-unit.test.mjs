import test from 'node:test';
import assert from 'node:assert/strict';
import { ClientStateMachine, SessionStates } from '../src/state-machine.js';
import { PendingIceQueue } from '../src/ice-queue.js';
import { parseWebRtcStatsReport } from '../src/metrics-collector.js';

test('PendingIceQueue buffers candidates before remote SDP and drains FIFO when set', () => {
  const queue = new PendingIceQueue(64);
  assert.equal(queue.isRemoteDescriptionSet, false);

  const r1 = queue.enqueueOrReady({ candidate: 'cand:1', sdpMid: '0', sdpMLineIndex: 0 });
  const r2 = queue.enqueueOrReady({ candidate: 'cand:2', sdpMid: '0', sdpMLineIndex: 0 });
  assert.equal(r1.ready, false);
  assert.equal(r2.ready, false);
  assert.equal(queue.count, 2);

  const drained = queue.markRemoteDescriptionSetAndDrain();
  assert.equal(queue.isRemoteDescriptionSet, true);
  assert.equal(drained.length, 2);
  assert.equal(drained[0].candidate, 'cand:1');
  assert.equal(drained[1].candidate, 'cand:2');
  assert.equal(queue.count, 0);

  const r3 = queue.enqueueOrReady({ candidate: 'cand:3', sdpMid: '0', sdpMLineIndex: 0 });
  assert.equal(r3.ready, true);
  assert.equal(r3.candidate.candidate, 'cand:3');
});

test('ClientStateMachine enforces deterministic state transitions including Recovering', () => {
  const sm = new ClientStateMachine();
  assert.equal(sm.state, SessionStates.Disconnected);

  sm.transitionTo(SessionStates.Authenticating);
  assert.equal(sm.state, SessionStates.Authenticating);

  sm.transitionTo(SessionStates.Authorized);
  assert.equal(sm.state, SessionStates.Authorized);

  sm.transitionTo(SessionStates.Negotiating);
  assert.equal(sm.state, SessionStates.Negotiating);

  sm.transitionTo(SessionStates.Connected);
  assert.equal(sm.state, SessionStates.Connected);

  sm.transitionTo(SessionStates.Recovering);
  assert.equal(sm.state, SessionStates.Recovering);

  sm.transitionTo(SessionStates.Connected);
  assert.equal(sm.state, SessionStates.Connected);

  sm.transitionTo(SessionStates.Revoked);
  assert.equal(sm.state, SessionStates.Revoked);

  sm.reset();
  assert.equal(sm.state, SessionStates.Disconnected);
});

test('parseWebRtcStatsReport separates transport, decode, and render stages without 1/2 RTT assumption', () => {
  const fakeStats = [
    {
      type: 'candidate-pair',
      state: 'succeeded',
      nominated: true,
      currentRoundTripTime: 0.018 // 18 ms
    },
    {
      type: 'inbound-rtp',
      kind: 'video',
      jitter: 0.0025, // 2.5 ms
      packetsLost: 1,
      bytesReceived: 250000,
      framesDecoded: 100,
      totalDecodeTime: 0.32, // 320 ms total
      framesPerSecond: 30,
      framesDropped: 0
    }
  ];

  const prevSample = {
    timestampMs: 1000,
    bytesReceived: 125000,
    framesDecoded: 70,
    totalDecodeTime: 0.20 // delta = 120ms over 30 frames = 4.0ms/frame
  };

  const { payload } = parseWebRtcStatsReport(fakeStats, prevSample, 2000);
  assert.equal(payload.rttMs, 18);
  assert.equal(payload.jitterMs, 2.5);
  assert.equal(payload.packetsLost, 1);
  assert.equal(payload.bitrateKbps, 1000); // (125000 bytes * 8) / 1000 ms = 1000 kbps
  assert.equal(payload.framesDecoded, 100);
  assert.equal(payload.avgDecodeTimeMs, 4);
  assert.equal(payload.renderedFps, 30);
  assert.equal(payload.framesDropped, 0);
  assert.equal('oneWayLatencyMs' in payload, false);
});
