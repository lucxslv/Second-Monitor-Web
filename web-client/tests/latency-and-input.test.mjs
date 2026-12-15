import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import {
  AUTO_BAD_WINDOWS,
  AUTO_CLEAN_WINDOWS,
  createAutoLatencyState,
  normalizeLatencyPreference,
  readLatencyPreference,
  resolveLatencyMode,
  stepAutoLatency,
  writeLatencyPreference
} from '../src/latency-mode.js';
import { parseWebRtcStatsReport } from '../src/metrics-collector.js';
import { RemoteInputController } from '../src/input-controller.js';
import { buildClientMetricsPayload, buildStartSessionPayload } from '../src/session-builder.js';

function feed(state, samples) {
  let s = state;
  const changes = [];
  for (const sample of samples) {
    const r = stepAutoLatency(s, sample);
    s = r.state;
    if (r.changed) changes.push(s.mode);
  }
  return { state: s, changes };
}

function cleanSamples(n, startReceived = 1000) {
  return Array.from({ length: n }, (_, i) => ({ jitterMs: 4, packetsLost: 0, packetsReceived: startReceived + (i + 1) * 500 }));
}

test('auto latency starts at the minimum and holds it on a clean link', () => {
  const state = createAutoLatencyState();
  assert.equal(state.mode, 'low');
  const { state: after, changes } = feed(state, cleanSamples(60));
  assert.deepEqual(changes, []);
  assert.equal(after.mode, 'low');
});

test('auto latency switches to stable only after sustained jitter, not on one spike', () => {
  let { state, changes } = feed(createAutoLatencyState(), [
    { jitterMs: 4, packetsLost: 0, packetsReceived: 500 },
    { jitterMs: 80, packetsLost: 0, packetsReceived: 1000 }, // uma rajada
    { jitterMs: 4, packetsLost: 0, packetsReceived: 1500 }
  ]);
  assert.deepEqual(changes, []);

  const bad = Array.from({ length: AUTO_BAD_WINDOWS }, (_, i) => ({ jitterMs: 45, packetsLost: 0, packetsReceived: 2000 + i * 500 }));
  ({ state, changes } = feed(state, bad));
  assert.deepEqual(changes, ['stable']);
  assert.equal(resolveLatencyMode('auto', state), 'stable');
});

test('auto latency treats packet loss and a stalled decoder as instability', () => {
  const lossy = feed(createAutoLatencyState(), [
    { jitterMs: 5, packetsLost: 0, packetsReceived: 1000 },
    { jitterMs: 5, packetsLost: 50, packetsReceived: 1950 },
    { jitterMs: 5, packetsLost: 100, packetsReceived: 2900 },
    { jitterMs: 5, packetsLost: 150, packetsReceived: 3850 }
  ]);
  assert.deepEqual(lossy.changes, ['stable']);

  const stalled = feed(createAutoLatencyState(), Array.from({ length: AUTO_BAD_WINDOWS }, (_, i) => ({
    jitterMs: 3, packetsLost: 0, packetsReceived: 100 * (i + 1), stalled: true
  })));
  assert.deepEqual(stalled.changes, ['stable']);
});

test('auto latency returns to the minimum only after a long clean period', () => {
  const stable = createAutoLatencyState('stable');
  const almost = feed(stable, cleanSamples(AUTO_CLEAN_WINDOWS - 1));
  assert.deepEqual(almost.changes, []);
  // Uma janela ruim zera a contagem.
  const interrupted = feed(almost.state, [{ jitterMs: 45, packetsLost: 0, packetsReceived: 99999 }]);
  assert.equal(interrupted.state.cleanStreak, 0);
  const back = feed(interrupted.state, cleanSamples(AUTO_CLEAN_WINDOWS, 100000));
  assert.deepEqual(back.changes, ['low']);
});

test('auto latency: a window that is neither clean nor bad only pauses the way back', () => {
  // Medido: jitter de 5 a 10 ms com uma janela de 16 a 25 ms a cada ~5 s.
  // Zerando a contagem nela, o atraso extra ficou quase 3 minutos.
  const samples = Array.from({ length: 60 }, (_, i) => ({
    jitterMs: i % 5 === 4 ? 20 : 7, packetsLost: 0, packetsReceived: 1000 + i * 500
  }));
  const { state, changes } = feed(createAutoLatencyState('stable'), samples);
  assert.deepEqual(changes, ['low']);
  assert.equal(state.mode, 'low');

  // Só janelas intermediárias: não há prova de rede limpa, continua estável.
  const middling = feed(createAutoLatencyState('stable'), samples.map((s) => ({ ...s, jitterMs: 22 })));
  assert.deepEqual(middling.changes, []);
});

test('auto latency does not blame the network for the jitter of a slow PC', () => {
  const jittery = (pcFrameMs) => Array.from({ length: AUTO_BAD_WINDOWS * 3 }, (_, i) => ({
    jitterMs: 70, packetsLost: 0, packetsReceived: 1000 + i * 500, pcFrameMs
  }));
  assert.deepEqual(feed(createAutoLatencyState(), jittery(68)).changes, []);
  assert.deepEqual(feed(createAutoLatencyState(), jittery(7)).changes, ['stable']);
  assert.deepEqual(feed(createAutoLatencyState(), jittery(undefined)).changes, ['stable']);

  // Perda de pacotes continua valendo mesmo com o PC lento.
  const lossy = jittery(68).map((s, i) => ({ ...s, packetsLost: i * 50 }));
  assert.deepEqual(feed(createAutoLatencyState(), lossy).changes, ['stable']);
});

test('latency preference is persisted and sanitized', () => {
  const store = new Map();
  const storage = { getItem: (k) => store.get(k) ?? null, setItem: (k, v) => store.set(k, String(v)) };
  assert.equal(readLatencyPreference(storage), 'auto');
  writeLatencyPreference(storage, 'stable');
  assert.equal(readLatencyPreference(storage), 'stable');
  assert.equal(normalizeLatencyPreference('LOW'), 'low');
  assert.equal(normalizeLatencyPreference('turbo'), 'auto');
  assert.equal(readLatencyPreference({ getItem: () => { throw new Error('blocked'); } }), 'auto');
  assert.equal(resolveLatencyMode('low', createAutoLatencyState('stable')), 'low');
  assert.equal(resolveLatencyMode('stable'), 'stable');
});

test('start payload carries the latency mode only when it is valid', () => {
  const withMode = buildStartSessionPayload({ sessionToken: 't', selectedDisplay: 'virtual', latencyMode: 'low' });
  assert.equal(withMode.latencyMode, 'low');
  const physical = buildStartSessionPayload({ sessionToken: 't', selectedDisplay: '0', latencyMode: 'stable' });
  assert.equal(physical.latencyMode, 'stable');
  const invalid = buildStartSessionPayload({ sessionToken: 't', selectedDisplay: '0', latencyMode: 'auto' });
  assert.equal('latencyMode' in invalid, false);
});

test('client metrics report the jitter buffer wait per frame from getStats deltas', () => {
  const inbound = (delay, emitted) => [{
    type: 'inbound-rtp',
    kind: 'video',
    jitterBufferDelay: delay,
    jitterBufferEmittedCount: emitted,
    framesDecoded: emitted,
    totalDecodeTime: emitted * 0.002
  }];
  const first = parseWebRtcStatsReport(inbound(1.0, 100), null, 1000);
  assert.equal(first.payload.jitterBufferMs, null);
  const second = parseWebRtcStatsReport(inbound(1.6, 160), first.nextSample, 2000);
  assert.equal(second.payload.jitterBufferMs, 10);

  const payload = buildClientMetricsPayload('t', { ...second.payload, latencyMode: 'low' });
  assert.equal(payload.jitterBufferMs, 10);
  assert.equal(payload.latencyMode, 'low');
  assert.equal('jitterBufferMs' in buildClientMetricsPayload('t', {}), false);
});

test('mouse_move goes through the unordered move channel; clicks and keys stay on control', () => {
  const control = [];
  const moves = [];
  const controller = new RemoteInputController({
    getSessionToken: () => 'tok',
    isSessionConnected: () => true,
    signaling: { send() { throw new Error('should not fall back to WebSocket'); } }
  });
  controller.setDataChannel({ readyState: 'open', send: (p) => control.push(JSON.parse(p)) });
  const moveChannel = { readyState: 'open', send: (p) => moves.push(JSON.parse(p)) };
  controller.setMoveChannel(moveChannel);

  controller.sendInputAction('mouse_move', { normX: 0.1, normY: 0.2 }, 1000, false);
  controller.sendInputAction('mouse_down', { button: 'left', normX: 0.1, normY: 0.2 }, 1001);
  controller.sendInputAction('key_down', { code: 'KeyA' }, 1002);

  assert.deepEqual(moves.map((m) => m.action), ['mouse_move']);
  assert.deepEqual(control.map((m) => m.action), ['mouse_down', 'key_down']);
  // Uma sequência só nos dois canais: o agente descarta movimento atrasado por ela.
  assert.ok(moves[0].seq < control[0].seq);

  // Canal de movimento fechado: volta para o 'control'.
  moveChannel.readyState = 'closed';
  controller.sendInputAction('mouse_move', { normX: 0.3, normY: 0.3 }, 1003, false);
  assert.equal(control.at(-1).action, 'mouse_move');
});

test('acks arriving on the move channel are handled like the control ones', () => {
  const acks = [];
  const controller = new RemoteInputController({
    getSessionToken: () => 'tok',
    isSessionConnected: () => true,
    signaling: { send() {} },
    onAckStats: (s) => acks.push(s)
  });
  const moveChannel = { readyState: 'open', send() {} };
  controller.setMoveChannel(moveChannel);
  moveChannel.onmessage({ data: JSON.stringify({ type: 'input_ack', seq: 1, success: true, clientTimestampMs: Date.now() - 5 }) });
  assert.equal(acks.length, 1);
});

test('the config panel offers Auto / Mínimo / Estável and the fps control ignores them', () => {
  const html = fs.readFileSync(new URL('../public/index.html', import.meta.url), 'utf8');
  assert.match(html, /data-latency="auto"[^>]*>Auto</);
  assert.match(html, /data-latency="low"[^>]*>Mínimo</);
  assert.match(html, /data-latency="stable"[^>]*>Estável</);
  assert.match(html, /id="latency-hint"/);

  const src = fs.readFileSync(new URL('../src/app.js', import.meta.url), 'utf8');
  assert.match(src, /fpsSegs: document\.querySelectorAll\('\.segmented \.seg\[data-fps\]'\)/);
  assert.match(src, /type: 'set_latency_mode'/);
  assert.match(src, /latencyMode: modoLatenciaAtual\(\)/);
});

test('auto: jitter ausente não conta como rede limpa', () => {
  let state = createAutoLatencyState('stable');
  for (let i = 0; i < AUTO_CLEAN_WINDOWS * 2; i++) {
    const r = stepAutoLatency(state, { jitterMs: i % 2 ? null : undefined, packetsLost: 0, packetsReceived: 100 * (i + 1) });
    state = r.state;
    assert.equal(r.changed, false);
  }
  assert.equal(state.mode, 'stable');
  assert.equal(state.cleanStreak, 0);
});
