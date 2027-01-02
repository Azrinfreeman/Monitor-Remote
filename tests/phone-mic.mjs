import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { runInNewContext } from 'node:vm';
import { setImmediate } from 'node:timers/promises';

const worklet = readFileSync('wwwroot/mic-worklet.js', 'utf8');
for (const sampleRate of [44100, 48000]) {
  const frames = [];
  let Processor;
  runInNewContext(worklet, {
    sampleRate,
    currentTime: 0,
    AudioWorkletProcessor: class {
      port = { postMessage: data => frames.push(data) };
    },
    registerProcessor(name, type) {
      assert.equal(name, 'phone-mic');
      Processor = type;
    }
  });
  const processor = new Processor();
  const samples = new Float32Array(sampleRate + 1).fill(1.2);
  for (let offset = 0; offset < samples.length; offset += 128) {
    processor.process([[samples.subarray(offset, offset + 128)]]);
  }
  assert.equal(frames.length, 100);
  for (const { frame, peak } of frames) {
    assert.equal(frame.byteLength, 964);
    assert.equal(peak, 1);
    assert.equal(new DataView(frame).getInt16(962, true), 32767);
  }
}

const elements = new Map();
const document = {
  getElementById(id) {
    if (!elements.has(id)) {
      elements.set(id, { value: '100' });
    }
    return elements.get(id);
  },
  addEventListener(name, fn) {
    this[name] = fn;
  }
};
const toggle = document.getElementById('mic-toggle');
const note = document.getElementById('mic-note');
const track = { stop() { this.stopped = true; } };
const stream = { getTracks: () => [track], getAudioTracks: () => [track] };
let socket;
let processor;
class AudioWorkletNode {
  constructor() { processor = this; }
  port = {};
  connect() {}
}
class AudioContext {
  currentTime = 1;
  audioWorklet = { async addModule() {} };
  async resume() {}
  async close() {}
  createGain() { return { gain: {}, connect() {} }; }
  createMediaStreamSource() { return { connect() {} }; }
}
class WebSocket {
  static OPEN = 1;
  readyState = 1;
  constructor() { socket = this; }
  send(data) { this.last = data; }
  close() { this.closed = true; }
}
const window = {
  isSecureContext: true,
  AudioWorkletNode,
  monitorApp: { api: async () => ({}) },
  addEventListener() {}
};
const mediaDevices = {
  async getUserMedia() { throw new DOMException('Denied', 'NotAllowedError'); }
};
runInNewContext(readFileSync('wwwroot/phone-mic.js', 'utf8'), {
  window, document, WebSocket, AudioContext, AudioWorkletNode, setTimeout, clearTimeout,
  navigator: { mediaDevices }, location: { protocol: 'https:', host: 'localhost' }
});
toggle.onclick();
await setImmediate();
assert.match(note.textContent, /Allow microphone access/);
assert.equal(socket, undefined);
let grant;
mediaDevices.getUserMedia = () => new Promise(resolve => { grant = resolve; });
toggle.onclick();
await setImmediate();
toggle.onclick();
grant(stream);
await setImmediate();
assert.equal(track.stopped, true);
assert.equal(socket, undefined);

mediaDevices.getUserMedia = async () => stream;
async function start() {
  track.stopped = false;
  toggle.onclick();
  await setImmediate();
  socket.onmessage({ data: 'ready' });
  socket.onmessage({ data: 'live' });
}
await start();
const mute = document.getElementById('mic-mute');
mute.onclick();
assert.equal(track.enabled, false);
const samples = new Uint8Array(964).fill(123);
processor.port.onmessage({ data: { frame: samples.buffer, time: 1 } });
assert.ok(new Uint8Array(socket.last).every(value => value === 0));
mute.onclick();
assert.equal(track.enabled, true);
toggle.onclick();
assert.equal(track.stopped, true);
assert.equal(socket.last, 'restore');
socket.onmessage({ data: 'Desk microphone restored on B1.' });
await start();
document.hidden = true;
document.visibilitychange();
assert.equal(track.stopped, true);
assert.equal(socket.closed, true);
assert.equal(socket.last, undefined);
console.log('Phone mic checks passed for PCM, permission, cancellation, mute, restore and backgrounding.');
