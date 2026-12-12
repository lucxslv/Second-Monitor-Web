import test from 'node:test';
import assert from 'node:assert/strict';
import { VideoPresentationMonitor, shouldRecoverPresentation } from '../src/video-presentation-monitor.js';

// <video> falso: guarda o callback do requestVideoFrameCallback para o teste
// "pintar" quadros quando quiser.
function fakeVideo() {
  let next = 1;
  const pending = new Map();
  return {
    requestVideoFrameCallback(cb) { const id = next++; pending.set(id, cb); return id; },
    cancelVideoFrameCallback(id) { pending.delete(id); },
    paint(now, presentedFrames) {
      const callbacks = [...pending.values()];
      pending.clear();
      for (const cb of callbacks) cb(now, { presentedFrames });
    },
    get pendingCount() { return pending.size; }
  };
}

test('presentation monitor counts painted frames per second', () => {
  const video = fakeVideo();
  let clock = 1000;
  const monitor = new VideoPresentationMonitor(video, () => clock);
  monitor.start();
  assert.equal(monitor.sample(1000), null, 'first sample only sets the baseline');
  for (let i = 1; i <= 60; i++) video.paint(1000 + i * 16, i);
  assert.equal(monitor.sample(2000), 60);
  assert.equal(video.pendingCount, 1, 'keeps listening after each frame');
});

test('presentation monitor reports how long the video has not painted', () => {
  const video = fakeVideo();
  let clock = 0;
  const monitor = new VideoPresentationMonitor(video, () => clock);
  monitor.start();
  video.paint(500, 1);
  assert.equal(monitor.msSinceLastPresented(2500), 2000);
  monitor.stop();
  assert.equal(monitor.msSinceLastPresented(9000), 0, 'stopped monitor never reports a stall');
  assert.equal(video.pendingCount, 0);
});

test('presentation monitor is a no-op without requestVideoFrameCallback', () => {
  const monitor = new VideoPresentationMonitor({});
  monitor.start();
  assert.equal(monitor.running, false);
  assert.equal(monitor.sample(), null);
});

test('recovers only when decoding goes on and nothing is painted', () => {
  const base = { decodedDelta: 60, msSinceLastPresented: 2000, pageVisible: true, videoShown: true, msSinceLastRecovery: Infinity };
  assert.equal(shouldRecoverPresentation(base), true);
  assert.equal(shouldRecoverPresentation({ ...base, decodedDelta: 0 }), false, 'decoder stuck is a different problem (keyframe)');
  assert.equal(shouldRecoverPresentation({ ...base, msSinceLastPresented: 900 }), false);
  assert.equal(shouldRecoverPresentation({ ...base, pageVisible: false }), false, 'hidden tab does not paint by design');
  assert.equal(shouldRecoverPresentation({ ...base, videoShown: false }), false);
  assert.equal(shouldRecoverPresentation({ ...base, msSinceLastRecovery: 1000 }), false, 'rate limited');
});
