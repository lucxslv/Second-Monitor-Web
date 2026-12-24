import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import {
  RETRY_DELAYS_MS, SessionRecovery, attemptRecovery, loadStreamRequest, resolveSourceDisplay, saveStreamRequest
} from '../src/session-recovery.js';
import { SignalingClient } from '../src/signaling-client.js';

// Agente de mentira: cada campo é a resposta daquele passo (ou uma função).
function fakeLink(overrides = {}) {
  const calls = [];
  const answers = {
    connect: undefined,
    resume: { type: 'session_resumed', state: 'Authorized' },
    authenticate: { success: true },
    wantsStream: true,
    videoIsArriving: false,
    startStream: 'connected',
    ...overrides
  };
  const link = { calls };
  for (const name of Object.keys(answers)) {
    link[name] = (...args) => {
      calls.push(name);
      const answer = answers[name];
      return typeof answer === 'function' ? answer(...args) : answer;
    };
  }
  return link;
}

const steps = (link) => link.calls.filter((c) => c !== 'wantsStream');

test('stream lost: resumes with the session token and streams again, no key and no PIN', async () => {
  const link = fakeLink();
  assert.deepEqual(await attemptRecovery(link), { outcome: 'recovered' });
  assert.deepEqual(steps(link), ['connect', 'resume', 'startStream']);
});

test('only the WebSocket dropped: the running video is left alone', async () => {
  const link = fakeLink({ resume: { type: 'session_resumed', state: 'Connected' }, videoIsArriving: true });
  assert.deepEqual(await attemptRecovery(link), { outcome: 'recovered' });
  assert.deepEqual(steps(link), ['connect', 'resume', 'videoIsArriving']);
});

test('the PC thinks it is connected but the video is dead: starts a new stream', async () => {
  const link = fakeLink({ resume: { type: 'session_resumed', state: 'Connected' } });
  assert.deepEqual(await attemptRecovery(link), { outcome: 'recovered' });
  assert.deepEqual(steps(link), ['connect', 'resume', 'videoIsArriving', 'startStream']);
});

test('the PC app restarted: an unknown session token falls back to the saved key', async () => {
  const link = fakeLink({ resume: { type: 'error', errorCode: 'UNAUTHORIZED' } });
  assert.deepEqual(await attemptRecovery(link), { outcome: 'recovered' });
  assert.deepEqual(steps(link), ['connect', 'resume', 'authenticate', 'startStream']);
});

test('nothing was streaming: only the session comes back', async () => {
  const link = fakeLink({ wantsStream: false });
  assert.deepEqual(await attemptRecovery(link), { outcome: 'recovered' });
  assert.ok(!link.calls.includes('startStream'));
});

test('stops only for a real reason: replaced, key refused, no key, no path', async () => {
  const refused = { type: 'error', errorCode: 'UNAUTHORIZED' };
  const cases = [
    [{ resume: { type: 'error', errorCode: 'SESSION_REPLACED' } }, 'replaced'],
    [{ resume: refused, authenticate: { success: false, errorCode: 'UNAUTHORIZED' } }, 'revoked'],
    [{ resume: null, authenticate: null }, 'pin-needed'],
    [{ startStream: 'replaced' }, 'replaced'],
    [{ startStream: 'no-path' }, 'no-path']
  ];
  for (const [overrides, reason] of cases) {
    assert.deepEqual(await attemptRecovery(fakeLink(overrides)), { outcome: 'stopped', reason });
  }
  // Quem perdeu o lugar não pode usar a chave: os dois ficariam se derrubando.
  const replaced = fakeLink(cases[0][0]);
  await attemptRecovery(replaced);
  assert.ok(!replaced.calls.includes('authenticate'));
});

test('everything else is retried: PC off, timeouts, rate limit, failed stream', async () => {
  const fails = () => { throw new Error('timeout'); };
  assert.equal((await attemptRecovery(fakeLink({ connect: fails }))).outcome, 'retry');
  assert.equal((await attemptRecovery(fakeLink({ resume: fails }))).outcome, 'retry');
  assert.equal((await attemptRecovery(fakeLink({ startStream: 'failed' }))).outcome, 'retry');
  assert.deepEqual(
    await attemptRecovery(fakeLink({
      resume: null, authenticate: { success: false, errorCode: 'RATE_LIMITED', retryAfterSeconds: 7 }
    })),
    { outcome: 'retry', reason: 'RATE_LIMITED', retryInMs: 7000 }
  );
});

function harness(overrides) {
  const timers = [];
  const events = [];
  const link = fakeLink(overrides);
  const recovery = new SessionRecovery(link, {
    onStart: (r) => events.push(`start:${r}`),
    onRetry: () => events.push('retry'),
    onRecovered: () => events.push('recovered'),
    onStopped: (r) => events.push(`stopped:${r}`),
    setTimer: (fn, ms) => { timers.push({ fn, ms, live: true }); return timers.length - 1; },
    clearTimer: (id) => { if (timers[id]) timers[id].live = false; }
  });
  const settle = () => new Promise((resolve) => setImmediate(resolve));
  const fire = async () => {
    const timer = timers.find((t) => t.live);
    timer.live = false;
    timer.fn();
    await settle();
  };
  return { link, recovery, timers, events, settle, fire, live: () => timers.filter((t) => t.live) };
}

test('keeps trying with growing pauses until the PC is back', async () => {
  let failures = 7;
  const h = harness({ connect: () => { if (failures-- > 0) throw new Error('closed'); } });
  h.recovery.begin('queda');
  h.recovery.begin('outro sinal da mesma queda');
  await h.settle();
  for (let i = 0; i < 7; i++) await h.fire();

  assert.deepEqual(h.timers.map((t) => t.ms), [...RETRY_DELAYS_MS, 5000, 5000]);
  assert.deepEqual(h.events, ['start:queda', ...Array(7).fill('retry'), 'recovered']);
  assert.equal(h.recovery.active, false);
  assert.equal(h.live().length, 0);
});

test('network back: tries at once, and never runs two attempts together', async () => {
  let up = false;
  const h = harness({ connect: () => { if (!up) throw new Error('closed'); } });
  h.recovery.begin('queda');
  h.recovery.retryNow(); // tentativa em andamento: não começa outra
  await h.settle();
  assert.equal(h.link.calls.filter((c) => c === 'connect').length, 1);

  up = true;
  h.recovery.retryNow();
  await h.settle();
  assert.equal(h.events.at(-1), 'recovered');
  assert.equal(h.live().length, 0);
});

test('ended by the user in the middle of an attempt: nothing else is sent', async () => {
  let release;
  const h = harness({ resume: () => new Promise((resolve) => { release = resolve; }) });
  h.recovery.begin('queda');
  await h.settle();
  h.recovery.cancel();
  release({ type: 'session_resumed', state: 'Authorized' });
  await h.settle();

  assert.deepEqual(h.events, ['start:queda']);
  assert.ok(!h.link.calls.includes('startStream'));
  assert.equal(h.live().length, 0);
});

// ---------- pedido guardado ----------

test('duplicate mode follows the monitor by name when indexes change', () => {
  const request = { selectedDisplay: '1', displayName: '\\\\.\\DISPLAY2', resolution: '1366x768' };
  const a = { index: 0, name: '\\\\.\\DISPLAY1', isPrimary: true };
  const b = { index: 1, name: '\\\\.\\DISPLAY2', isPrimary: false };
  assert.equal(resolveSourceDisplay(request, [a, b]).selectedDisplay, '1');
  assert.equal(resolveSourceDisplay(request, [{ ...b, index: 0 }, { ...a, index: 1 }]).selectedDisplay, '0');
  assert.equal(resolveSourceDisplay(request, [a]).selectedDisplay, '0');
  assert.equal(resolveSourceDisplay(request, []), request);
  const virtual = { selectedDisplay: 'virtual', resolution: '1366x768' };
  assert.equal(resolveSourceDisplay(virtual, [a, b]), virtual);
});

test('the request survives a page reload and is forgotten when the user ends it', () => {
  const data = new Map();
  const storage = {
    getItem: (k) => data.get(k) ?? null, setItem: (k, v) => data.set(k, v), removeItem: (k) => data.delete(k)
  };
  const request = { selectedDisplay: '0', displayName: 'X', resolution: '1366x768', fps: 60, placement: 'Right' };
  assert.equal(loadStreamRequest(storage), null);
  saveStreamRequest(storage, request);
  assert.deepEqual(loadStreamRequest(storage), request);
  saveStreamRequest(storage, null);
  assert.equal(loadStreamRequest(storage), null);
  data.set('sm.transmissao', '{"quebrado"');
  assert.equal(loadStreamRequest(storage), null);
  assert.equal(loadStreamRequest(undefined), null);
});

// ---------- conexão ----------

class FakeSocket extends EventTarget {
  static OPEN = 1;
  static all = [];
  readyState = 0;
  sent = [];
  constructor(url) { super(); this.url = url; FakeSocket.all.push(this); }
  send(text) { this.sent.push(JSON.parse(text)); }
  close() { this.readyState = 2; } // o evento 'close' chega depois, como no navegador
  open() { this.readyState = 1; this.dispatchEvent(new Event('open')); }
  closed() { this.readyState = 3; this.dispatchEvent(new Event('close')); }
  receive(msg) { this.dispatchEvent(Object.assign(new Event('message'), { data: JSON.stringify(msg) })); }
}

async function connected(client) {
  const connecting = client.connect('ws://pc/ws/signaling');
  const socket = FakeSocket.all.at(-1);
  socket.open();
  await connecting;
  return socket;
}

test.before(() => { globalThis.WebSocket = FakeSocket; });

test('the late close of the previous connection does not end the new one', async () => {
  const client = new SignalingClient();
  let closes = 0;
  client.on('close', () => { closes += 1; });
  const first = await connected(client);
  const second = await connected(client);
  first.closed();
  assert.equal(closes, 0);
  assert.equal(client.isOpen, true);
  second.closed();
  assert.equal(closes, 1);
  assert.equal(client.isOpen, false);
});

test('closing on purpose is silent, and an unanswered connect fails in time', async () => {
  const client = new SignalingClient();
  let closes = 0;
  client.on('close', () => { closes += 1; });
  const socket = await connected(client);
  client.close();
  socket.closed();
  assert.equal(closes, 0);
  await assert.rejects(client.connect('ws://pc-desligado', 10), /timeout/);
  assert.equal(closes, 0);
});

test('request takes only its own answer; the rest still reaches the handlers', async () => {
  const client = new SignalingClient();
  const seen = [];
  client.on('error', (m) => seen.push(m.errorCode));
  client.on('session_resumed', () => seen.push('handler'));
  const socket = await connected(client);

  const answer = client.request({ type: 'resume_session' }, (m) => m.type === 'session_resumed');
  assert.deepEqual(socket.sent, [{ type: 'resume_session' }]);
  socket.receive({ type: 'error', errorCode: 'SESSION_SUSPENDED' });
  socket.receive({ type: 'session_resumed', state: 'Authorized' });
  assert.equal((await answer).state, 'Authorized');
  assert.deepEqual(seen, ['SESSION_SUSPENDED']);

  await assert.rejects(client.request({ type: 'x' }, () => false, 10), /timeout/);
  const pending = client.request({ type: 'x' }, () => false);
  socket.closed();
  await assert.rejects(pending, /closed/);
  await assert.rejects(client.request({ type: 'x' }, () => true), /closed/);
});

// ---------- ligação no app.js ----------

test('app.js forgets the device key only when the PC refuses the key itself', () => {
  const src = readFileSync(new URL('../src/app.js', import.meta.url), 'utf8');
  const uses = [...src.matchAll(/clearPairedToken\(\)/g)];
  assert.equal(uses.length, 1);
  const stop = src.slice(src.indexOf('function pararRecuperacao'), src.indexOf('function concluirEsperaDoVideo'));
  assert.match(stop, /case 'revoked':\s+clearPairedToken\(\);/);
  assert.ok(!src.includes('location.reload('), 'recarregar a página perdia a transmissão');
});
