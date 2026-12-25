import test from 'node:test';
import assert from 'node:assert/strict';
import { ClientStateMachine, SessionStates } from '../src/state-machine.js';
import { PendingIceQueue } from '../src/ice-queue.js';
import { classifyStreamHealth, parseWebRtcStatsReport } from '../src/metrics-collector.js';
import { computeNormalizedVideoCoordinates } from '../src/input-coordinates.js';
import { RemoteInputController, computeWheelDelta } from '../src/input-controller.js';
import { normalizeIceCandidate, applyZeroPlayoutDelay } from '../src/webrtc-receiver.js';
import { buildStartSessionPayload, chooseRecommendedResolution, physicalScreenSize, RESOLUTION_OPTIONS, buildResolutionChoices, fitToSource } from '../src/session-builder.js';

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
      packetsReceived: 2400,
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
  assert.equal(payload.packetsReceived, 2400);
  assert.equal(payload.bitrateKbps, 1000); // (125000 bytes * 8) / 1000 ms = 1000 kbps
  assert.equal(payload.framesDecoded, 100);
  assert.equal(payload.avgDecodeTimeMs, 4);
  assert.equal(payload.renderedFps, 30);
  assert.equal(payload.framesDropped, 0);
  assert.equal('oneWayLatencyMs' in payload, false);
});

test('computeNormalizedVideoCoordinates discounts letterbox and pillarbox black bars under object-fit contain', () => {
  // Container is 1600x900 (16:9), video is 1280x720 (16:9) -> fills container
  const exactRect = { left: 100, top: 50, width: 1600, height: 900 };
  const center = computeNormalizedVideoCoordinates(900, 500, exactRect, 1280, 720);
  assert.equal(center.normX, 0.5);
  assert.equal(center.normY, 0.5);
  assert.equal(center.insideContent, true);

  // Container is 1600x1200 (4:3), video is 1600x900 (16:9) -> letterbox bars top/bottom (150px each)
  const letterboxRect = { left: 0, top: 0, width: 1600, height: 1200 };
  const topEdgeOfVideo = computeNormalizedVideoCoordinates(800, 150, letterboxRect, 1600, 900);
  assert.equal(topEdgeOfVideo.normX, 0.5);
  assert.equal(topEdgeOfVideo.normY, 0);
  assert.equal(topEdgeOfVideo.insideContent, true);

  // Click in top black bar (y = 20) -> clamped to normY = 0, insideContent = false
  const inBlackBar = computeNormalizedVideoCoordinates(800, 20, letterboxRect, 1600, 900);
  assert.equal(inBlackBar.normX, 0.5);
  assert.equal(inBlackBar.normY, 0);
  assert.equal(inBlackBar.insideContent, false);
});

test('RemoteInputController uses DataChannel when open, falls back to WebSocket, and sends release_all on blur', () => {
  const dcMessages = [];
  const wsMessages = [];

  const fakeDataChannel = {
    readyState: 'open',
    send(payload) {
      dcMessages.push(JSON.parse(payload));
    }
  };

  const fakeSignaling = {
    send(payload) {
      wsMessages.push(payload);
    }
  };

  const controller = new RemoteInputController({
    getSessionToken: () => 'tok-123',
    isSessionConnected: () => true,
    signaling: fakeSignaling
  });

  controller.setDataChannel(fakeDataChannel);

  // 1. Sends via open DataChannel
  const sentDc = controller.sendInputAction('key_down', { code: 'KeyW' }, 1000);
  assert.equal(sentDc, true);
  assert.equal(dcMessages.length, 1);
  assert.equal(dcMessages[0].action, 'key_down');
  assert.equal(dcMessages[0].code, 'KeyW');
  assert.equal(wsMessages.length, 0);

  // 2. When DataChannel closes, falls back automatically to WebSocket
  fakeDataChannel.readyState = 'closed';
  const sentWs = controller.sendInputAction('key_up', { code: 'KeyW' }, 1020);
  assert.equal(sentWs, true);
  assert.equal(wsMessages.length, 1);
  assert.equal(wsMessages[0].action, 'key_up');
  assert.equal(wsMessages[0].sessionToken, 'tok-123');

  // 3. Focus loss (blur / visibilitychange) emits release_all even if local input toggle is disabled
  controller.setEnabled(false);
  assert.equal(wsMessages.length, 2);
  assert.equal(wsMessages[1].action, 'release_all');

  // Normal input blocked while disabled
  assert.equal(controller.sendInputAction('mouse_move', { normX: 0.5, normY: 0.5 }, 1030), false);

  // Explicit focus loss still sends release_all
  controller.handleFocusLoss(1040);
  assert.equal(wsMessages.length, 3);
  assert.equal(wsMessages[2].action, 'release_all');

  // 4. Input ACK calculates RTT
  const ackStats = controller.handleInputAck({
    seq: 1,
    success: true,
    statusCode: 'OK',
    clientTimestampMs: 1000,
    inputProcessDurationMs: 0.42
  }, 1008);
  assert.equal(ackStats.rttMs, 8);
  assert.equal(ackStats.processDurationMs, 0.42);
});

test('buildStartSessionPayload formats virtual display requests with placement, resolution and fallback cleanly', async () => {
  const { buildStartSessionPayload } = await import('../src/session-builder.js');

  // Virtual display request
  const vddPayload = buildStartSessionPayload({
    sessionToken: 'token-abc',
    selectedDisplay: 'virtual',
    resolution: '1920x1080',
    fps: 60,
    placement: 'Left',
    fallbackDisplayIndex: 0
  });

  assert.equal(vddPayload.type, 'start_session');
  assert.equal(vddPayload.sessionToken, 'token-abc');
  assert.equal(vddPayload.useVirtualDisplay, true);
  assert.equal(vddPayload.virtualDisplayPlacement, 'Left');
  assert.equal(vddPayload.width, 1920);
  assert.equal(vddPayload.height, 1080);
  assert.equal(vddPayload.fps, 60);
  assert.equal(vddPayload.displayIndex, 0);

  const abovePayload = buildStartSessionPayload({
    sessionToken: 'token-abc',
    selectedDisplay: 'virtual',
    placement: 'Above'
  });
  assert.equal(abovePayload.virtualDisplayPlacement, 'Above');

  const belowPayload = buildStartSessionPayload({
    sessionToken: 'token-abc',
    selectedDisplay: 'virtual',
    placement: 'Below'
  });
  assert.equal(belowPayload.virtualDisplayPlacement, 'Below');

  // Physical monitor request
  const physPayload = buildStartSessionPayload({
    sessionToken: 'token-abc',
    selectedDisplay: '1',
    resolution: '1280x720',
    fps: 30
  });

  assert.equal(physPayload.useVirtualDisplay, false);
  assert.equal(physPayload.displayIndex, 1);
  assert.equal(physPayload.width, 1280);
  assert.equal(physPayload.height, 720);
  assert.equal(physPayload.fps, 30);
});

test('buildClientMetricsPayload and ICE restart helpers format M5 messages cleanly', async () => {
  const { buildClientMetricsPayload, shouldPerformIceRestart, determineIceTransportPolicy } = await import('../src/session-builder.js');

  const stats = {
    rttMs: 25.5,
    jitterMs: 3.2,
    packetsLost: 2,
    packetsReceived: 1500,
    framesDecoded: 1450,
    framesDropped: 1,
    renderedFps: 30,
    avgDecodeTimeMs: 3.5
  };

  const payload = buildClientMetricsPayload('tok-xyz', stats);
  assert.equal(payload.type, 'client_metrics');
  assert.equal(payload.sessionToken, 'tok-xyz');
  assert.equal(payload.rttMs, 25.5);
  assert.equal(payload.jitterMs, 3.2);
  assert.equal(payload.packetsLost, 2);
  assert.equal(payload.packetsReceived, 1500);

  // ICE restart helper checks
  assert.equal(shouldPerformIceRestart({ iceRestart: true }), true);
  assert.equal(shouldPerformIceRestart({ iceRestart: false }), false);
  assert.equal(shouldPerformIceRestart({}), false);

  // Policy escalation
  assert.equal(determineIceTransportPolicy({ forceRelay: true }, 'all'), 'relay');
  assert.equal(determineIceTransportPolicy({ forceRelay: false }, 'all'), 'all');
  assert.equal(determineIceTransportPolicy({}, 'relay'), 'relay');
});

test('buildAuthPayload and pairedToken storage helpers handle persistent pairing flow cleanly', async () => {
  const {
    buildAuthPayload,
    savePairedToken,
    loadPairedToken,
    clearPairedToken,
    PAIRED_TOKEN_STORAGE_KEY
  } = await import('../src/session-builder.js');

  // 1. PIN payload with rememberDevice
  const pinPayload = buildAuthPayload({ pin: ' 123456 ', rememberDevice: true, clientName: 'Acer Chromebook' });
  assert.equal(pinPayload.type, 'auth_request');
  assert.equal(pinPayload.pin, '123456');
  assert.equal(pinPayload.rememberDevice, true);
  assert.equal(pinPayload.clientName, 'Acer Chromebook');
  assert.equal('pairedToken' in pinPayload, false);

  // 2. PairedToken payload without PIN
  const tokenPayload = buildAuthPayload({ pairedToken: 'token-secret-xyz' });
  assert.equal(tokenPayload.type, 'auth_request');
  assert.equal(tokenPayload.pairedToken, 'token-secret-xyz');
  assert.equal(tokenPayload.rememberDevice, false);
  assert.equal(tokenPayload.clientName, 'Chromebook');
  assert.equal('pin' in tokenPayload, false);

  // 3. Storage mock testing
  const mockStorage = new Map();
  const fakeStorage = {
    getItem: (k) => mockStorage.get(k) ?? null,
    setItem: (k, v) => mockStorage.set(k, String(v)),
    removeItem: (k) => mockStorage.delete(k)
  };

  savePairedToken('saved-token-123', fakeStorage);
  assert.equal(mockStorage.get(PAIRED_TOKEN_STORAGE_KEY), 'saved-token-123');
  assert.equal(loadPairedToken(fakeStorage), 'saved-token-123');

  clearPairedToken(fakeStorage);
  assert.equal(mockStorage.has(PAIRED_TOKEN_STORAGE_KEY), false);
  assert.equal(loadPairedToken(fakeStorage), null);
});

test('a chave salva com o nome antigo do app continua valendo e é apagada junto', async () => {
  const { savePairedToken, loadPairedToken, clearPairedToken, LEGACY_PAIRED_TOKEN_STORAGE_KEY } =
    await import('../src/session-builder.js');
  const dados = new Map([[LEGACY_PAIRED_TOKEN_STORAGE_KEY, 'chave-antiga']]);
  const storage = {
    getItem: (k) => dados.get(k) ?? null,
    setItem: (k, v) => dados.set(k, String(v)),
    removeItem: (k) => dados.delete(k)
  };

  assert.equal(LEGACY_PAIRED_TOKEN_STORAGE_KEY, 'second_monitor_paired_token');
  assert.equal(loadPairedToken(storage), 'chave-antiga');

  savePairedToken('chave-nova', storage);
  assert.equal(loadPairedToken(storage), 'chave-nova');
  assert.equal(dados.has(LEGACY_PAIRED_TOKEN_STORAGE_KEY), false);

  dados.set(LEGACY_PAIRED_TOKEN_STORAGE_KEY, 'chave-antiga');
  clearPairedToken(storage);
  assert.equal(loadPairedToken(storage), null);
});

test('normalizeIceCandidate adds candidate: prefix if missing and preserves W3C fields', () => {
  assert.equal(normalizeIceCandidate(null), null);
  assert.equal(normalizeIceCandidate({ candidate: '' }), null);

  const raw1 = { candidate: '934185722 1 udp 2113940223 192.168.0.190 51966 typ host', sdpMid: '0', sdpMLineIndex: 0 };
  const norm1 = normalizeIceCandidate(raw1);
  assert.equal(norm1.candidate, 'candidate:934185722 1 udp 2113940223 192.168.0.190 51966 typ host');
  assert.equal(norm1.sdpMid, '0');
  assert.equal(norm1.sdpMLineIndex, 0);

  const raw2 = { candidate: 'candidate:12345 1 udp 127.0.0.1 5000 typ host', sdpMid: 'video', sdpMLineIndex: 1 };
  const norm2 = normalizeIceCandidate(raw2);
  assert.equal(norm2.candidate, 'candidate:12345 1 udp 127.0.0.1 5000 typ host');
  assert.equal(norm2.sdpMid, 'video');
  assert.equal(norm2.sdpMLineIndex, 1);
});

test('applyZeroPlayoutDelay sets playoutDelayHint to 0 on RTCRtpReceiver', () => {
  const receiverWithHint = { playoutDelayHint: 0.5 };
  const applied = applyZeroPlayoutDelay(receiverWithHint);
  assert.equal(applied, true);
  assert.equal(receiverWithHint.playoutDelayHint, 0);

  const receiverWithoutHint = {};
  const notApplied = applyZeroPlayoutDelay(receiverWithoutHint);
  assert.equal(notApplied, false);
});

test('buildStartSessionPayload produces 1920x1080 at 60 FPS cleanly', () => {
  const payload = buildStartSessionPayload({
    sessionToken: 'test-token',
    selectedDisplay: 'virtual',
    resolution: '1920x1080',
    fps: 60,
    placement: 'Right',
    fallbackDisplayIndex: 0
  });

  assert.equal(payload.type, 'start_session');
  assert.equal(payload.width, 1920);
  assert.equal(payload.height, 1080);
  assert.equal(payload.fps, 60);
  assert.equal(payload.useVirtualDisplay, true);
  assert.equal(payload.virtualDisplayPlacement, 'Right');
});

test('RemoteInputController touch gestures: tap produces clean click, drag releases left button, 2 fingers scroll', async () => {
  const sent = [];
  const signaling = {
    send: (msg) => sent.push(msg)
  };

  const controller = new RemoteInputController({
    getSessionToken: () => 'token-test',
    isSessionConnected: () => true,
    signaling
  });

  const listeners = {};
  const fakeVideo = {
    getBoundingClientRect: () => ({ left: 0, top: 0, width: 1000, height: 1000 }),
    videoWidth: 1000,
    videoHeight: 1000,
    addEventListener: (event, handler) => { listeners[event] = handler; },
    focus: () => {}
  };

  const fakeWin = {
    addEventListener: (event, handler) => { listeners['win_' + event] = handler; }
  };
  const fakeDoc = {
    addEventListener: (event, handler) => { listeners['doc_' + event] = handler; }
  };

  controller.attachToDom(fakeVideo, fakeWin, fakeDoc);

  // 1. Single Tap (touch down + touch up quickly without move)
  listeners.pointerdown({
    preventDefault: () => {},
    pointerId: 1,
    pointerType: 'touch',
    clientX: 500,
    clientY: 500
  });

  listeners.pointerup({
    preventDefault: () => {},
    pointerId: 1,
    pointerType: 'touch',
    clientX: 500,
    clientY: 500
  });

  // Wait for click completion (35ms)
  await new Promise(r => setTimeout(r, 60));

  const actions = sent.map(s => s.action);
  assert.ok(actions.includes('mouse_move'));
  assert.ok(actions.includes('mouse_down'));
  assert.ok(actions.includes('mouse_up'));
  assert.equal(sent.find(s => s.action === 'mouse_down').button, 'left');
  assert.equal(sent.find(s => s.action === 'mouse_up').button, 'left');

  sent.length = 0;

  // 2. Drag (touch down + move > 10px + lift)
  listeners.pointerdown({
    preventDefault: () => {},
    pointerId: 2,
    pointerType: 'touch',
    clientX: 200,
    clientY: 200
  });

  listeners.pointermove({
    preventDefault: () => {},
    pointerId: 2,
    pointerType: 'touch',
    clientX: 250,
    clientY: 250
  });

  listeners.pointerup({
    preventDefault: () => {},
    pointerId: 2,
    pointerType: 'touch',
    clientX: 250,
    clientY: 250
  });

  await new Promise(r => setTimeout(r, 20));

  const dragActions = sent.map(s => s.action);
  assert.ok(dragActions.includes('mouse_down'));
  assert.ok(dragActions.includes('mouse_move'));
  assert.ok(dragActions.includes('mouse_up'));

  sent.length = 0;

  // 3. Two-finger scroll
  listeners.pointerdown({
    preventDefault: () => {},
    pointerId: 10,
    pointerType: 'touch',
    clientX: 300,
    clientY: 300
  });
  listeners.pointerdown({
    preventDefault: () => {},
    pointerId: 11,
    pointerType: 'touch',
    clientX: 350,
    clientY: 300
  });

  listeners.pointermove({
    preventDefault: () => {},
    pointerId: 10,
    pointerType: 'touch',
    clientX: 300,
    clientY: 350
  });

  const wheelAction = sent.find(s => s.action === 'mouse_wheel');
  assert.ok(wheelAction, 'Two finger move sends mouse_wheel');
  assert.ok(wheelAction.deltaY !== 0);
});




test('classifyStreamHealth flags a stuck decoder even when Chrome omits framesPerSecond', () => {
  // Chrome drops framesPerSecond from inbound-rtp when nothing decoded in the
  // last second; the stats parser then reports renderedFps = null.
  const stats = [{ type: 'inbound-rtp', kind: 'video', packetsReceived: 3000, framesDecoded: 599, bytesReceived: 9e6 }];
  const prev = { timestampMs: 1000, bytesReceived: 8e6, packetsReceived: 2900, framesDecoded: 599, totalDecodeTime: 1 };
  const { payload, nextSample } = parseWebRtcStatsReport(stats, prev, 2000);

  assert.equal(payload.renderedFps, null);
  assert.equal(nextSample.packetsReceived, 3000);
  assert.deepEqual(classifyStreamHealth(payload, prev), { packetsAreMoving: true, decoderStuck: true });
});

test('classifyStreamHealth detects a dead link once packetsReceived is carried between samples', () => {
  const prev = { packetsReceived: 2900, framesDecoded: 599 };
  assert.deepEqual(
    classifyStreamHealth({ packetsReceived: 2900, framesDecoded: 599 }, prev),
    { packetsAreMoving: false, decoderStuck: true }
  );
  assert.deepEqual(
    classifyStreamHealth({ packetsReceived: 2960, framesDecoded: 659 }, prev),
    { packetsAreMoving: true, decoderStuck: false }
  );
});

// ---------------------------------------------------------------------------
// Toque e teclado: harness com video de 1000x1000 (coordenada normalizada = px/1000)
function createTouchHarness() {
  const sent = [];
  const controller = new RemoteInputController({
    getSessionToken: () => 'token-test',
    isSessionConnected: () => true,
    signaling: { send: (msg) => sent.push(msg) }
  });
  const listeners = {};
  const video = {
    getBoundingClientRect: () => ({ left: 0, top: 0, width: 1000, height: 1000 }),
    videoWidth: 1000,
    videoHeight: 1000,
    addEventListener: (event, handler) => { listeners[event] = handler; },
    focus: () => {}
  };
  const win = { addEventListener: (event, handler) => { listeners['win_' + event] = handler; } };
  const doc = { addEventListener: (event, handler) => { listeners['doc_' + event] = handler; } };
  controller.attachToDom(video, win, doc);
  const touch = (type, pointerId, clientX, clientY) =>
    listeners[type]({ preventDefault: () => {}, pointerId, pointerType: 'touch', clientX, clientY, target: video });
  const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
  return { sent, listeners, video, touch, sleep, controller };
}

test('touch drag presses the button where the finger landed, not where the slop ended', () => {
  const { sent, touch } = createTouchHarness();
  touch('pointerdown', 1, 200, 200);
  touch('pointermove', 1, 260, 230);
  touch('pointerup', 1, 260, 230);

  const down = sent.find((m) => m.action === 'mouse_down');
  assert.equal(down.button, 'left');
  assert.equal(down.normX, 0.2);
  assert.equal(down.normY, 0.2);
  const moveAfterDown = sent.slice(sent.indexOf(down)).find((m) => m.action === 'mouse_move');
  assert.equal(moveAfterDown.normX, 0.26);
  const up = sent.find((m) => m.action === 'mouse_up');
  assert.equal(up.normX, 0.26);
});

test('a second tap close to the first reuses its exact position so Windows sees a double click', async () => {
  const { sent, touch, sleep } = createTouchHarness();
  touch('pointerdown', 1, 500, 500);
  touch('pointerup', 1, 501, 502);
  await sleep(40);
  touch('pointerdown', 2, 511, 507);
  touch('pointerup', 2, 512, 508);
  await sleep(40);

  const downs = sent.filter((m) => m.action === 'mouse_down');
  assert.equal(downs.length, 2);
  assert.deepEqual([downs[1].normX, downs[1].normY], [downs[0].normX, downs[0].normY]);
  assert.deepEqual([downs[0].normX, downs[0].normY], [0.5, 0.5]);
});

test('a tap sends exactly one mouse_up even though the release bubbles to the window', async () => {
  const { sent, touch, listeners, video, sleep } = createTouchHarness();
  touch('pointerdown', 1, 400, 400);
  touch('pointerup', 1, 400, 400);
  listeners.win_pointerup({ pointerId: 1, target: video });
  listeners.win_touchend({ target: video });
  await sleep(50);
  assert.equal(sent.filter((m) => m.action === 'mouse_up').length, 1);
});

test('held keys keep repeating because Windows never auto-repeats injected keys', () => {
  const { sent, listeners } = createTouchHarness();
  const key = (repeat) => listeners.win_keydown({ code: 'Backspace', repeat, preventDefault: () => {}, target: {} });
  key(false);
  key(true);
  key(true);
  assert.equal(sent.filter((m) => m.action === 'key_down' && m.code === 'Backspace').length, 3);
});

test('pinch zooms with Ctrl+wheel anchored at the pinch center and always releases Ctrl', () => {
  const { sent, touch } = createTouchHarness();
  touch('pointerdown', 1, 400, 500);
  touch('pointerdown', 2, 600, 500);
  touch('pointermove', 1, 340, 500); // dedos se afastam: 200 -> 260 px, centro parado
  touch('pointermove', 2, 680, 500);
  touch('pointerup', 2, 680, 500);
  touch('pointerup', 1, 340, 500);

  const ctrlDown = sent.findIndex((m) => m.action === 'key_down' && m.code === 'ControlLeft');
  const ctrlUp = sent.findIndex((m) => m.action === 'key_up' && m.code === 'ControlLeft');
  assert.ok(ctrlDown >= 0 && ctrlUp > ctrlDown, 'Ctrl pressionado e solto');
  const anchor = sent[ctrlDown - 1];
  assert.equal(anchor.action, 'mouse_move');
  assert.equal(anchor.normX, 0.5);
  const zoom = sent.slice(ctrlDown, ctrlUp).filter((m) => m.action === 'mouse_wheel');
  assert.ok(zoom.length > 0 && zoom.every((m) => m.deltaY > 0), 'afastar os dedos = zoom in');
  assert.equal(sent.filter((m) => m.action === 'mouse_down').length, 0);
});

test('the finger left on screen after a two-finger scroll never turns into a drag', async () => {
  const { sent, touch, sleep } = createTouchHarness();
  touch('pointerdown', 1, 300, 300);
  touch('pointerdown', 2, 360, 300);
  touch('pointermove', 1, 300, 360);
  touch('pointerup', 2, 360, 300);
  await sleep(20);
  touch('pointermove', 1, 300, 500);
  await sleep(20);
  touch('pointermove', 1, 300, 600);
  touch('pointerup', 1, 300, 600);

  assert.ok(sent.some((m) => m.action === 'mouse_wheel'));
  assert.equal(sent.filter((m) => m.action === 'mouse_down' || m.action === 'mouse_up').length, 0);
});

test('a fast two-finger swipe keeps scrolling by inertia after the fingers lift, and a new touch stops it', async () => {
  const { sent, touch, sleep } = createTouchHarness();
  touch('pointerdown', 1, 300, 600);
  touch('pointerdown', 2, 360, 600);
  for (let i = 1; i <= 4; i++) {
    await sleep(17);
    touch('pointermove', 1, 300, 600 - i * 30);
    touch('pointermove', 2, 360, 600 - i * 30);
  }
  touch('pointerup', 1, 300, 480);
  touch('pointerup', 2, 360, 480);
  const wheelsAtLift = sent.filter((m) => m.action === 'mouse_wheel').length;

  await sleep(120);
  const wheelsAfter = sent.filter((m) => m.action === 'mouse_wheel');
  assert.ok(wheelsAfter.length > wheelsAtLift + 2, 'rolagem continua sozinha');
  assert.ok(wheelsAfter.slice(wheelsAtLift).every((m) => m.deltaY < 0), 'mesma direcao do gesto');

  touch('pointerdown', 3, 100, 100);
  const stoppedAt = sent.filter((m) => m.action === 'mouse_wheel').length;
  await sleep(80);
  assert.equal(sent.filter((m) => m.action === 'mouse_wheel').length, stoppedAt);
});

test('mouse moves inside the pacing window are not lost: the last position is sent at the end of it', async () => {
  const { sent, listeners, video, sleep } = createTouchHarness();
  const move = (x) => listeners.pointermove({ preventDefault: () => {}, pointerId: 9, pointerType: 'mouse', clientX: x, clientY: 100, target: video });
  move(100);
  move(110);
  move(120);
  assert.equal(sent.filter((m) => m.action === 'mouse_move').length, 1);
  await sleep(30);
  const moves = sent.filter((m) => m.action === 'mouse_move');
  assert.equal(moves.length, 2);
  assert.equal(moves[1].normX, 0.12);
});

async function swipeTwoFingersUp(touch, sleep) {
  touch('pointerdown', 1, 300, 600);
  touch('pointerdown', 2, 360, 600);
  for (let i = 1; i <= 4; i++) {
    await sleep(17);
    touch('pointermove', 1, 300, 600 - i * 30);
    touch('pointermove', 2, 360, 600 - i * 30);
  }
}

test('the fling waits for the last finger: a finger still resting on the screen never scrolls by itself', async () => {
  const { sent, touch, sleep } = createTouchHarness();
  const wheels = () => sent.filter((m) => m.action === 'mouse_wheel').length;
  await swipeTwoFingersUp(touch, sleep);
  touch('pointerup', 1, 300, 480);
  const atFirstLift = wheels();

  await sleep(120);
  assert.equal(wheels(), atFirstLift, 'nada rola com o dedo 2 apoiado');

  touch('pointermove', 2, 362, 482);
  touch('pointerup', 2, 362, 482);
  await sleep(80);
  assert.equal(wheels(), atFirstLift, 'dedo que ficou parado e depois saiu: sem inercia');
});

test('lifting both fingers a few ms apart still starts the fling', async () => {
  const { sent, touch, sleep } = createTouchHarness();
  const wheels = () => sent.filter((m) => m.action === 'mouse_wheel').length;
  await swipeTwoFingersUp(touch, sleep);
  touch('pointerup', 1, 300, 480);
  await sleep(20);
  touch('pointerup', 2, 360, 480);
  const atLastLift = wheels();
  await sleep(100);
  assert.ok(wheels() > atLastLift + 2, 'inercia comeca quando o ultimo dedo sai');
});

test('a mouse click never turns into a micro-drag: a paced move still queued is dropped before mouse_down', async () => {
  const { sent, listeners, video, sleep } = createTouchHarness();
  const mouse = (type, x, extra = {}) =>
    listeners[type]({ preventDefault: () => {}, pointerId: 1, pointerType: 'mouse', button: -1, buttons: 0, clientX: x, clientY: 100, target: video, ...extra });
  mouse('pointermove', 100);
  mouse('pointermove', 110); // fica na fila de cadencia
  mouse('pointerdown', 120, { button: 0, buttons: 1 });
  await sleep(30);
  const afterDown = sent.slice(sent.findIndex((m) => m.action === 'mouse_down') + 1);
  assert.equal(afterDown.filter((m) => m.action === 'mouse_move').length, 0,
    'nenhum mouse_move antigo sai depois do botao descer');
});

test('pressing a second mouse button while one is held (chorded) is sent, and released cleanly', () => {
  const { sent, listeners, video } = createTouchHarness();
  const mouse = (type, extra) =>
    listeners[type]({ preventDefault: () => {}, pointerId: 1, pointerType: 'mouse', clientX: 500, clientY: 500, target: video, ...extra });
  mouse('pointerdown', { button: 0, buttons: 1 });
  // Direito apertado com o esquerdo ainda seguro: chega como pointermove.
  mouse('pointermove', { button: 2, buttons: 3 });
  mouse('pointermove', { button: 2, buttons: 1 });
  mouse('pointerup', { button: 0, buttons: 0 });

  const clicks = sent.filter((m) => m.action === 'mouse_down' || m.action === 'mouse_up')
    .map((m) => `${m.action}:${m.button}`);
  assert.deepEqual(clicks, ['mouse_down:left', 'mouse_down:right', 'mouse_up:right', 'mouse_up:left']);
});

test('computeWheelDelta sends one Windows notch per mouse-wheel notch instead of ~3', () => {
  // Chrome: dente de roda = deltaY 100 px e wheelDeltaY -120 (rolar para baixo).
  assert.deepEqual(computeWheelDelta({ deltaMode: 0, deltaX: 0, deltaY: 100, wheelDeltaX: 0, wheelDeltaY: -120 }),
    { deltaX: 0, deltaY: -120 });
  assert.deepEqual(computeWheelDelta({ deltaMode: 0, deltaX: 0, deltaY: -100, wheelDeltaX: 0, wheelDeltaY: 120 }),
    { deltaX: 0, deltaY: 120 });
  // Horizontal: rolar para a direita = positivo no Windows.
  assert.deepEqual(computeWheelDelta({ deltaMode: 0, deltaX: 100, deltaY: 0, wheelDeltaX: -120, wheelDeltaY: 0 }),
    { deltaX: 120, deltaY: 0 });
  // Touchpad (sem dente inteiro) mantem o ganho em pixels.
  assert.deepEqual(computeWheelDelta({ deltaMode: 0, deltaX: 0, deltaY: 10, wheelDeltaX: 0, wheelDeltaY: -12 }),
    { deltaX: 0, deltaY: -35 });
  // Linhas (Firefox): 3 linhas = 3 dentes.
  assert.deepEqual(computeWheelDelta({ deltaMode: 1, deltaX: 0, deltaY: 3 }), { deltaX: 0, deltaY: -360 });
});

test('app.js never declares the same function twice (the last one would silently win)', async () => {
  // Uma segunda `function showError` mais abaixo anulava o toast novo: os
  // avisos voltavam a ficar fixos e perdiam o botao de fechar.
  const { readFile } = await import('node:fs/promises');
  const source = await readFile(new URL('../src/app.js', import.meta.url), 'utf8');
  const names = [...source.matchAll(/^\s*(?:async\s+)?function\s+([A-Za-z_$][\w$]*)\s*\(/gm)].map((m) => m[1]);
  const duplicates = names.filter((name, i) => names.indexOf(name) !== i);
  assert.deepEqual(duplicates, []);
});

function createKeyboardHarness() {
  const { sent, listeners, video, controller } = createTouchHarness();
  const key = (type, code, mods = {}) => listeners['win_' + type]({
    preventDefault: () => {}, code, repeat: false, target: null,
    altKey: false, metaKey: false, ctrlKey: false, shiftKey: false, ...mods
  });
  const keys = () => sent.filter((m) => m.action === 'key_down' || m.action === 'key_up')
    .map((m) => `${m.action === 'key_down' ? '+' : '-'}${m.code}`);
  return { sent, listeners, video, controller, key, keys };
}

test('Alt+Tab handled by the Chromebook never reaches the PC: the lone Alt is dropped when focus leaves', () => {
  const { listeners, key, keys } = createKeyboardHarness();
  key('keydown', 'AltLeft', { altKey: true });
  // O ChromeOS fica com o Tab e tira o foco da pagina.
  listeners.win_blur();
  assert.deepEqual(keys(), [], 'nenhuma tecla chega ao PC');
});

test('Alt+F4 typed inside the page still goes to the PC with Alt pressed first', () => {
  const { key, keys } = createKeyboardHarness();
  key('keydown', 'AltLeft', { altKey: true });
  key('keydown', 'F4', { altKey: true });
  key('keyup', 'F4', { altKey: true });
  key('keyup', 'AltLeft');
  assert.deepEqual(keys(), ['+AltLeft', '+F4', '-F4', '-AltLeft']);
});

test('a lone Alt tap inside the page is delivered whole (menu of the PC app)', () => {
  const { key, keys } = createKeyboardHarness();
  key('keydown', 'AltLeft', { altKey: true });
  key('keyup', 'AltLeft');
  assert.deepEqual(keys(), ['+AltLeft', '-AltLeft']);
});

test('a held Alt that the system already released is not resurrected by the next key', () => {
  const { key, keys } = createKeyboardHarness();
  // Busca (Meta) abriu o inicializador do Chromebook e engoliu o keyup.
  key('keydown', 'MetaLeft', { metaKey: true });
  key('keydown', 'KeyA'); // metaKey false: o Meta ja nao esta apertado
  assert.deepEqual(keys(), ['+KeyA']);
});

test('with Keyboard Lock active (fullscreen) Alt goes to the PC immediately, as before', () => {
  const { controller, key, keys } = createKeyboardHarness();
  controller.setKeyboardLocked(true);
  key('keydown', 'AltLeft', { altKey: true });
  assert.deepEqual(keys(), ['+AltLeft']);
});

test('Alt+click sends Alt before the mouse button', () => {
  const { sent, listeners, video, key } = createKeyboardHarness();
  key('keydown', 'AltLeft', { altKey: true });
  listeners.pointerdown({ preventDefault: () => {}, pointerId: 1, pointerType: 'mouse', button: 0, buttons: 1, altKey: true, clientX: 10, clientY: 10, target: video });
  const order = sent.filter((m) => m.action === 'key_down' || m.action === 'mouse_down').map((m) => m.action);
  assert.deepEqual(order, ['key_down', 'mouse_down']);
});

// ---------- Resoluções do monitor virtual ----------

const rec = (w, h) => {
  const r = chooseRecommendedResolution(w, h);
  return `${r.width}x${r.height}`;
};

test('resolution list keeps several modes, 1080p included', () => {
  const valores = RESOLUTION_OPTIONS.map((o) => `${o.width}x${o.height}`);
  for (const v of ['1280x720', '1366x768', '1600x900', '1920x1080']) assert.ok(valores.includes(v), v);
  // Larguras que o driver e o encoder aceitam sem sobra.
  assert.ok(RESOLUTION_OPTIONS.every((o) => o.width % 2 === 0 && o.height % 2 === 0));
});

test('recommended mode is the screen itself when the list has it', () => {
  assert.equal(rec(1366, 768), '1366x768');
  assert.equal(rec(1920, 1080), '1920x1080');
  assert.equal(rec(1920, 1200), '1920x1200');
});

test('every offered mode exists in the virtual display driver (no mode switching fallback)', async () => {
  const fsMod = await import('node:fs');
  const driver = fsMod.readFileSync(new URL('../../virtual-display/driver/Driver.h', import.meta.url), 'utf8');
  for (const o of RESOLUTION_OPTIONS) {
    assert.match(driver, new RegExp(`\\{\\s*${o.width},\\s*${o.height},`), `${o.width}x${o.height} fora do driver`);
  }
});

test('recommended mode never asks the virtual display for an odd size the driver lacks', () => {
  // Chromebook HD com zoom de 125%: 1707 x 960 não existe em driver nenhum.
  const { width, height } = physicalScreenSize(1366, 768, 1.25);
  assert.equal(rec(width, height), '1600x900');
  // 1536 x 864 sem zoom: o maior 16:9 que cabe.
  assert.equal(rec(1536, 864), '1366x768');
});

test('recommended mode for 3:2 and 16:10 screens picks the closest aspect, not 16:9', () => {
  assert.equal(rec(2256, 1504), '1920x1200');
  assert.equal(rec(2560, 1600), '1920x1200');
});

test('recommended mode never makes the PC desktop bigger than the screen (tiny text)', () => {
  // 16:10 pequeno: 1920 x 1200 caberia na proporção, mas encolheria tudo.
  assert.equal(rec(1280, 800), '1280x720');
  assert.equal(rec(1440, 900), '1366x768');
});

test('recommended mode tolerates the rounding of CSS pixels x zoom (1365 x 767 is a 1366 x 768 screen)', () => {
  assert.equal(rec(1365, 767), '1366x768');
  assert.equal(rec(1279, 719), '1280x720');
});

test('recommended mode for a tiny screen is the smallest of the closest aspect', () => {
  assert.equal(rec(1024, 576), '1280x720');
});

test('physical screen size multiplies CSS pixels by devicePixelRatio and survives missing data', () => {
  assert.deepEqual(physicalScreenSize(1536, 864, 1.25), { width: 1920, height: 1080 });
  assert.deepEqual(physicalScreenSize(undefined, undefined, undefined), { width: 1366, height: 768 });
});

test('the start payload carries the chosen resolution for both modes', () => {
  const virtual = buildStartSessionPayload({ sessionToken: 't', selectedDisplay: 'virtual', resolution: '1920x1080', fps: 60 });
  assert.equal(virtual.width, 1920);
  assert.equal(virtual.height, 1080);
  assert.equal(virtual.useVirtualDisplay, true);
  const duplicar = buildStartSessionPayload({ sessionToken: 't', selectedDisplay: '0', resolution: '1366x768', fps: 60 });
  assert.equal(duplicar.useVirtualDisplay, false);
  assert.equal(duplicar.width, 1366);
});

test('app.js shows one resolution selector per mode', async () => {
  const fsMod = await import('node:fs');
  const src = fsMod.readFileSync(new URL('../src/app.js', import.meta.url), 'utf8');
  // Duplicar: só o seletor da transmissão. Novo monitor: só o dele (e a posição).
  assert.match(src, /els\.resolutionField\.hidden = estender;/);
  assert.match(src, /els\.virtualResolutionField\.hidden = !estender;/);
  assert.match(src, /els\.placementField\.hidden = !estender;/);
  assert.match(src, /RESOLUCAO_PADRAO_MONITOR_VIRTUAL = '1366x768'/);
  assert.match(src, /resolution: resolucaoPedida\(\)/);
  const html = fsMod.readFileSync(new URL('../public/index.html', import.meta.url), 'utf8');
  assert.match(html, /id="resolution-field"/);
  assert.match(html, /id="virtual-resolution-field"/);
  assert.match(html, /id="virtual-resolution-select"/);
});

// ---------- Modo jogo (Pointer Lock) ----------

function createGameHarness() {
  const h = createTouchHarness();
  const doc = { pointerLockElement: null };
  let lockRequests = 0;
  h.video.requestPointerLock = () => { lockRequests += 1; return Promise.resolve(); };
  // Recria o controlador com um document que sabe de Pointer Lock.
  const sent = [];
  const listeners = {};
  const controller = new RemoteInputController({
    getSessionToken: () => 'token-test',
    isSessionConnected: () => true,
    signaling: { send: (msg) => sent.push(msg) }
  });
  const video = { ...h.video, addEventListener: (e, fn) => { listeners[e] = fn; } };
  doc.addEventListener = (e, fn) => { listeners['doc_' + e] = fn; };
  doc.exitPointerLock = () => { doc.pointerLockElement = null; listeners.doc_pointerlockchange(); };
  controller.attachToDom(video, { addEventListener: (e, fn) => { listeners['win_' + e] = fn; } }, doc);
  const lock = () => { doc.pointerLockElement = video; listeners.doc_pointerlockchange(); };
  const mouse = (type, fields = {}) => listeners[type]({
    preventDefault: () => {}, pointerId: 1, pointerType: 'mouse', button: -1, buttons: 0,
    clientX: 500, clientY: 500, movementX: 0, movementY: 0, target: video, ...fields
  });
  const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
  return { sent, controller, lock, mouse, sleep, doc, lockRequests: () => lockRequests };
}

test('game mode: the click that locks the cursor is not sent to the PC (no accidental shot)', () => {
  const { sent, controller, mouse, lockRequests } = createGameHarness();
  controller.setGameMode(true);
  mouse('pointerdown', { button: 0, buttons: 1 });
  assert.equal(lockRequests(), 1);
  assert.equal(sent.filter((m) => m.action === 'mouse_down').length, 0);
});

test('game mode: with the cursor locked the mouse sends movement deltas, summed and never lost', async () => {
  const { sent, controller, lock, mouse, sleep } = createGameHarness();
  controller.setGameMode(true);
  lock();
  mouse('pointermove', { movementX: 3, movementY: -2 });
  mouse('pointermove', { movementX: 4, movementY: -1 });
  mouse('pointermove', { movementX: 0.5, movementY: 0 });
  await sleep(20);
  const rel = sent.filter((m) => m.action === 'mouse_move_relative');
  const total = rel.reduce((a, m) => ({ x: a.x + m.deltaX, y: a.y + m.deltaY }), { x: 0, y: 0 });
  assert.deepEqual(total, { x: 7, y: -3 });
  assert.equal(sent.filter((m) => m.action === 'mouse_move').length, 0, 'nenhuma posição absoluta');
});

test('game mode: clicks while locked carry no position and movement before the click goes first', () => {
  const { sent, controller, lock, mouse } = createGameHarness();
  controller.setGameMode(true);
  lock();
  mouse('pointermove', { movementX: 10, movementY: 0 });
  mouse('pointerdown', { button: 0, buttons: 1 });
  mouse('pointerup', { button: 0, buttons: 0 });
  const actions = sent.map((m) => m.action);
  assert.deepEqual(actions, ['mouse_move_relative', 'mouse_down', 'mouse_up']);
  const down = sent.find((m) => m.action === 'mouse_down');
  assert.equal(down.normX, undefined);
  assert.equal(down.button, 'left');
});

test('game mode: losing the lock (Esc) releases a held button on the PC', () => {
  const { sent, controller, lock, mouse, doc } = createGameHarness();
  controller.setGameMode(true);
  lock();
  mouse('pointerdown', { button: 0, buttons: 1 });
  doc.exitPointerLock();
  assert.deepEqual(sent.filter((m) => m.action.startsWith('mouse_')).map((m) => m.action), ['mouse_down', 'mouse_up']);
  assert.equal(controller.isPointerLocked, false);
});

test('without game mode the mouse keeps sending absolute positions as before', () => {
  const { sent, mouse } = createGameHarness();
  mouse('pointerdown', { button: 0, buttons: 1, clientX: 250, clientY: 750 });
  const down = sent.find((m) => m.action === 'mouse_down');
  assert.equal(down.normX, 0.25);
  assert.equal(down.normY, 0.75);
});

// ---------- Painel "Como usar esta tela": abas, colunas e listas ----------

const valoresDe = (escolhas) => escolhas.options.map((o) => o.value);
const textoDe = (escolhas, valor) => escolhas.options.find((o) => o.value === valor)?.text;

test('fitToSource mirrors the agent (never upscales, keeps the monitor aspect)', () => {
  assert.deepEqual(fitToSource(1366, 768, 1920, 1080), { width: 1366, height: 768 });
  assert.deepEqual(fitToSource(1920, 1200, 1920, 1080), { width: 1920, height: 1080 });
  assert.deepEqual(fitToSource(1600, 900, 1920, 1200), { width: 1440, height: 900 });
  assert.deepEqual(fitToSource(2560, 1440, 1366, 768), { width: 1366, height: 768 });
});

test('extend list: driver modes with the standard presets, 1366 x 768 by default', () => {
  const escolhas = buildResolutionChoices({ mode: 'extend', screenWidth: 1920, screenHeight: 1080, defaultValue: '1366x768' });
  const valores = valoresDe(escolhas);
  for (const v of ['1920x1080', '1600x900', '1366x768', '1280x720', '1920x1200']) assert.ok(valores.includes(v), v);
  assert.equal(escolhas.selected, '1366x768');
  assert.equal(textoDe(escolhas, '1366x768'), '1366 × 768 · estável');
  assert.equal(textoDe(escolhas, '1920x1080'), '1920 × 1080 · esta tela');
  // Do maior para o menor.
  assert.deepEqual(valores, ['1920x1200', '1920x1080', '1600x900', '1366x768', '1280x720']);
});

test('extend list keeps the choice the user already made when it is rebuilt', () => {
  const escolhas = buildResolutionChoices({ mode: 'extend', screenWidth: 1366, screenHeight: 768, current: '1600x900' });
  assert.equal(escolhas.selected, '1600x900');
});

test('duplicate list of a 1080p monitor: the four presets, native and recommended marked', () => {
  const escolhas = buildResolutionChoices({ mode: 'duplicate', screenWidth: 1366, screenHeight: 768, source: { width: 1920, height: 1080 } });
  assert.deepEqual(valoresDe(escolhas), ['1920x1080', '1600x900', '1366x768', '1280x720']);
  assert.equal(escolhas.selected, '1366x768');
  assert.equal(textoDe(escolhas, '1920x1080'), '1920 × 1080 · nativa');
  assert.equal(textoDe(escolhas, '1366x768'), '1366 × 768 · recomendado');
});

test('duplicate list shows the size actually sent and never repeats one', () => {
  // 1440p: a nativa pesa demais para VP8 em software e fica de fora.
  const grande = buildResolutionChoices({ mode: 'duplicate', screenWidth: 1366, screenHeight: 768, source: { width: 2560, height: 1440 } });
  assert.ok(!valoresDe(grande).includes('2560x1440'));
  const textos = grande.options.map((o) => o.text.split(' · ')[0]);
  assert.equal(new Set(textos).size, textos.length);
  // 16:10: o preset 1920 x 1080 vira 1728 x 1080 (proporção do monitor).
  const dezDez = buildResolutionChoices({ mode: 'duplicate', screenWidth: 1366, screenHeight: 768, source: { width: 1920, height: 1200 } });
  assert.equal(textoDe(dezDez, '1920x1080'), '1728 × 1080');
  assert.equal(textoDe(dezDez, '1920x1200'), '1920 × 1200 · nativa');
  // Monitor pequeno: maiores que ele dariam a mesma imagem e somem.
  const pequeno = buildResolutionChoices({ mode: 'duplicate', screenWidth: 1366, screenHeight: 768, source: { width: 1366, height: 768 } });
  assert.deepEqual(valoresDe(pequeno), ['1366x768', '1280x720']);
});

test('resolution labels stay short', () => {
  const todas = [
    buildResolutionChoices({ mode: 'extend', screenWidth: 1920, screenHeight: 1080 }),
    buildResolutionChoices({ mode: 'duplicate', screenWidth: 1366, screenHeight: 768, source: { width: 1920, height: 1080 } })
  ].flatMap((e) => e.options);
  for (const o of todas) assert.ok(o.text.length <= 26, o.text);
});

test('config panel: mode tabs on top, two columns per mode, no hybrid "Modo" dropdown', async () => {
  const fsMod = await import('node:fs');
  const html = fsMod.readFileSync(new URL('../public/index.html', import.meta.url), 'utf8');
  assert.doesNotMatch(html, /id="display-select"/);
  assert.match(html, /role="tablist"/);
  assert.match(html, /data-mode="extend"[^>]*>Estender tela</);
  assert.match(html, /data-mode="duplicate"[^>]*>Duplicar tela</);
  // Coluna 1: posição (estender) e monitor do PC (duplicar).
  const col1 = html.split('<div class="config-col">')[1];
  assert.match(col1, /id="placement-field"/);
  assert.match(col1, /id="source-select"/);
  assert.match(col1, />Monitor do PC</);
  // Coluna 2: as duas resoluções e os quadros por segundo.
  const col2 = html.split('<div class="config-col">')[2];
  assert.match(col2, />Resolução do novo monitor</);
  assert.match(col2, />Resolução da transmissão</);
  assert.match(col2, /data-fps="30"/);
  assert.match(col2, /data-fps="60"/);

  const src = fsMod.readFileSync(new URL('../src/app.js', import.meta.url), 'utf8');
  assert.match(src, /els\.sourceField\.hidden = estender;/);
  assert.match(src, /modoTela === 'extend' \? 'virtual' : \(els\.sourceSelect\?\.value \|\| '0'\)/);
});

test('selects truncate long text before the arrow', async () => {
  const fsMod = await import('node:fs');
  const css = fsMod.readFileSync(new URL('../public/styles.css', import.meta.url), 'utf8');
  const regra = css.slice(css.indexOf('.select {'), css.indexOf('}', css.indexOf('.select {')));
  assert.match(regra, /overflow: hidden;/);
  assert.match(regra, /text-overflow: ellipsis;/);
  assert.match(regra, /white-space: nowrap;/);
  assert.match(regra, /padding: 0 2rem 0 12px;/);
});

test('topbar groups: modes, utilities, and Encerrar isolated as a destructive action', async () => {
  const fsMod = await import('node:fs');
  const html = fsMod.readFileSync(new URL('../public/index.html', import.meta.url), 'utf8');
  const grupo = (nome) => {
    const inicio = html.indexOf(`aria-label="${nome}"`);
    return html.slice(inicio, html.indexOf('</div>', inicio));
  };
  assert.match(grupo('Modos'), /id="toggle-input-btn"/);
  assert.match(grupo('Modos'), /id="audio-btn"/);
  assert.match(grupo('Modos'), /id="game-mode-btn"/);
  assert.match(grupo('Modos'), /id="game-mode-badge"/);
  assert.match(grupo('Utilitários'), /id="shortcuts-btn"/);
  assert.match(grupo('Utilitários'), /Marcador de latência/);
  for (const id of ['metrics-btn', 'fullscreen-btn', 'pin-bar-btn']) {
    assert.match(grupo('Utilitários'), new RegExp(`id="${id}"`));
  }
  assert.doesNotMatch(grupo('Modos'), /end-session-btn/);
  assert.doesNotMatch(grupo('Utilitários'), /end-session-btn/);
  assert.match(html, /id="end-session-btn" type="button" class="tool tool-danger"/);
});

test('app.js explains the switch when the PC monitor is turned off', async () => {
  const fsMod = await import('node:fs');
  const src = fsMod.readFileSync(new URL('../src/app.js', import.meta.url), 'utf8');
  const handler = src.slice(src.indexOf("signaling.on('pc_monitor'"), src.indexOf("signaling.on('ice_candidate'"));
  assert.match(handler, /msg\.state === 'covered'[^}]*tom: 'info'/);
  assert.match(handler, /msg\.state === 'not_covered'[^}]*Ligue o monitor[^}]*tom: 'alerta'/);
  // Duplicar com a TV já desligada: o motivo da troca vem do agente. Estender segue sem aviso.
  assert.match(src, /mostrarAviso\(modoPedido === 'virtual' \|\| isRestart \? '' : msg\.virtualDisplayStatusMessage, \{ tom: 'info' \}\)/);
});

test('remote video is resized with interpolation, never nearest-neighbor', async () => {
  const fsMod = await import('node:fs');
  const css = fsMod.readFileSync(new URL('../public/styles.css', import.meta.url), 'utf8');
  const inicio = css.indexOf('#remote-video {');
  const regra = css.slice(inicio, css.indexOf('}', inicio));
  assert.match(regra, /image-rendering: auto;/);
  assert.doesNotMatch(regra, /image-rendering: (crisp-edges|pixelated|-webkit-optimize-contrast)/);
});

test('pixelExactBox shows 1:1 when the stage nearly matches the video', async () => {
  const { pixelExactBox } = await import('../src/video-fit.js');
  assert.deepEqual(pixelExactBox(1366, 768, 1366, 768), { left: 0, top: 0, width: 1366, height: 768 });
  // Sobra de poucos pixels: centralizado, sem esticar.
  assert.deepEqual(pixelExactBox(1366, 768, 1360, 768), { left: 3, top: 0, width: 1360, height: 768 });
  // Tela densa: medidas CSS são metade dos pixels.
  assert.deepEqual(pixelExactBox(960, 540, 1920, 1080, 2), { left: 0, top: 0, width: 960, height: 540 });
  // 1 px a menos de tela por arredondamento do zoom: corta esse pixel em vez de borrar tudo.
  assert.deepEqual(pixelExactBox(1365, 768, 1366, 768), { left: -1, top: 0, width: 1366, height: 768 });
});

test('pixelExactBox leaves real resizes to the browser', async () => {
  const { pixelExactBox } = await import('../src/video-fit.js');
  assert.equal(pixelExactBox(1366, 640, 1366, 768), null); // janela com as barras do navegador
  assert.equal(pixelExactBox(1366, 760, 1366, 768), null); // cortaria a barra de tarefas
  assert.equal(pixelExactBox(1920, 1080, 1366, 768), null);
  assert.equal(pixelExactBox(1366, 768, 0, 0), null); // vídeo ainda sem tamanho
});
