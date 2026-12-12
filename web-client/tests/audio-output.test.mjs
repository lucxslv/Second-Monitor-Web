import test from 'node:test';
import assert from 'node:assert/strict';
import {
  AUDIO_STORAGE_KEY,
  enableOpusStereo,
  readAudioPreference,
  tagMediaStreams,
  writeAudioPreference
} from '../src/audio-output.js';
import { buildStartSessionPayload } from '../src/session-builder.js';

// Oferta como o SIPSorcery gera: áudio primeiro, sem a=msid.
const OFFER = [
  'v=0',
  'o=- 91250 0 IN IP4 127.0.0.1',
  's=sipsorcery',
  't=0 0',
  'a=group:BUNDLE 0 1',
  'm=audio 9 UDP/TLS/RTP/SAVP 111 101',
  'c=IN IP4 0.0.0.0',
  'a=mid:0',
  'a=rtpmap:111 OPUS/48000/2',
  'a=fmtp:111 minptime=10;useinbandfec=1;stereo=1;sprop-stereo=1',
  'a=sendonly',
  'm=video 9 UDP/TLS/RTP/SAVP 96',
  'c=IN IP4 0.0.0.0',
  'a=mid:1',
  'a=rtpmap:96 VP8/90000',
  'a=sendonly',
  ''
].join('\r\n');

function section(sdp, kind) {
  const start = sdp.indexOf(`m=${kind}`);
  const next = sdp.indexOf('\r\nm=', start + 1);
  return sdp.slice(start, next < 0 ? undefined : next);
}

test('tagMediaStreams: áudio e vídeo em streams separados, logo após o a=mid', () => {
  const tagged = tagMediaStreams(OFFER);
  assert.match(section(tagged, 'audio'), /a=mid:0\r\na=msid:sm-audio sm-audio-track\r\n/);
  assert.match(section(tagged, 'video'), /a=mid:1\r\na=msid:sm-video sm-video-track\r\n/);
  assert.ok(tagged.endsWith('\r\n'));
  // Sessão e resto das linhas intactos.
  assert.equal(tagged.replace(/a=msid:[^\r]*\r\n/g, ''), OFFER);
});

test('tagMediaStreams: não mexe em seção que já tem msid e é idempotente', () => {
  const once = tagMediaStreams(OFFER);
  assert.equal(tagMediaStreams(once), once);
  const withMsid = OFFER.replace('a=mid:1\r\n', 'a=mid:1\r\na=msid:outro faixa\r\n');
  assert.doesNotMatch(section(tagMediaStreams(withMsid), 'video'), /sm-video/);
});

test('tagMediaStreams: oferta só de vídeo e entradas vazias', () => {
  const videoOnly = 'v=0\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\na=mid:0\r\n';
  assert.equal(tagMediaStreams(videoOnly), 'v=0\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\na=mid:0\r\na=msid:sm-video sm-video-track\r\n');
  assert.equal(tagMediaStreams(''), '');
  assert.equal(tagMediaStreams(null), null);
});

// Resposta como o Chrome gera: Opus sem stereo=1.
const ANSWER = [
  'v=0',
  'm=audio 9 UDP/TLS/RTP/SAVPF 111',
  'a=mid:0',
  'a=rtpmap:111 opus/48000/2',
  'a=fmtp:111 minptime=10;useinbandfec=1',
  'a=recvonly',
  'm=video 9 UDP/TLS/RTP/SAVPF 96',
  'a=mid:1',
  'a=rtpmap:96 VP8/90000',
  'a=fmtp:96 x=1',
  ''
].join('\r\n');

test('enableOpusStereo: acrescenta stereo=1 ao fmtp do Opus e só a ele', () => {
  const out = enableOpusStereo(ANSWER);
  assert.match(out, /a=fmtp:111 minptime=10;useinbandfec=1;stereo=1\r\n/);
  assert.match(out, /a=fmtp:96 x=1\r\n/);
  assert.equal(enableOpusStereo(out), out);
});

test('enableOpusStereo: troca stereo=0 e cria o fmtp quando falta', () => {
  const zero = ANSWER.replace('minptime=10;useinbandfec=1', 'stereo=0; minptime=10');
  assert.match(enableOpusStereo(zero), /a=fmtp:111 minptime=10;stereo=1\r\n/);
  const noFmtp = ANSWER.replace('a=fmtp:111 minptime=10;useinbandfec=1\r\n', '');
  assert.match(enableOpusStereo(noFmtp), /a=rtpmap:111 opus\/48000\/2\r\na=fmtp:111 stereo=1\r\n/);
  const noAudio = 'v=0\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\na=rtpmap:96 VP8/90000\r\n';
  assert.equal(enableOpusStereo(noAudio), noAudio);
});

test('preferência de som: ligada por padrão, guarda on/off', () => {
  const store = new Map();
  const storage = { getItem: (k) => store.get(k) ?? null, setItem: (k, v) => store.set(k, v) };
  assert.equal(readAudioPreference(storage), true);
  writeAudioPreference(storage, false);
  assert.equal(store.get(AUDIO_STORAGE_KEY), 'off');
  assert.equal(readAudioPreference(storage), false);
  writeAudioPreference(storage, true);
  assert.equal(readAudioPreference(storage), true);
  const broken = { getItem: () => { throw new Error('bloqueado'); }, setItem: () => { throw new Error('bloqueado'); } };
  assert.equal(readAudioPreference(broken), true);
  assert.doesNotThrow(() => writeAudioPreference(broken, false));
});

test('start_session leva audioEnabled só quando informado', () => {
  const base = { sessionToken: 't', selectedDisplay: '0', resolution: '1280x720', fps: 30 };
  assert.equal(buildStartSessionPayload({ ...base, audioEnabled: false }).audioEnabled, false);
  assert.equal(buildStartSessionPayload({ ...base, selectedDisplay: 'virtual', audioEnabled: true }).audioEnabled, true);
  assert.equal('audioEnabled' in buildStartSessionPayload(base), false);
});
