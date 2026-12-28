import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const tick = async () => { for (let i = 0; i < 25; i++) await Promise.resolve(); };

function setup({
  codecs = false,
  codecSupported = true,
  decodeThrows = false,
  resumeError = false,
  pendingResume = false,
  allowSound = true,
  allowAudio = true,
  readiness = null,
  statusError = null
} = {}) {
  const elements = Object.fromEntries(
    ['listen', 'listen-toggle', 'listen-stop-reconnect', 'listen-state', 'listen-note', 'listen-mute']
      .map(id => [id, { dataset: {}, hidden: id === 'listen-stop-reconnect' || id === 'listen-state', addEventListener() {} }])
  );
  const sockets = [], contexts = [], decoded = [], timers = [];
  let release;
  let nextTimerId = 1;
  const setTimeoutMock = (fn, ms) => {
    const entry = { id: nextTimerId++, fn, ms, cleared: false };
    timers.push(entry);
    return entry.id;
  };
  const clearTimeoutMock = id => {
    const entry = timers.find(t => t.id === id);
    if (entry) entry.cleared = true;
  };
  class Context {
    constructor() { this.currentTime = 0; this.state = 'suspended'; this.played = []; contexts.push(this); }
    resume() {
      if (resumeError) return Promise.reject(new Error('Playback blocked'));
      if (pendingResume) return new Promise(resolve => { release = () => { this.state = 'running'; resolve(); }; });
      this.state = 'running';
      return Promise.resolve();
    }
    close() { this.state = 'closed'; return Promise.resolve(); }
    createAnalyser() { return { connect() {}, getByteTimeDomainData(arr) { arr.fill(128); } }; }
    createBuffer(channels, frames, rate) {
      const data = Array.from({ length: channels }, () => new Float32Array(frames));
      return { duration: frames / rate, getChannelData: channel => data[channel], copyToChannel: (values, channel) => data[channel].set(values) };
    }
    createBufferSource() {
      const source = { connect() {}, start: time => this.played.push({ time, buffer: source.buffer }) };
      return source;
    }
  }
  class Socket {
    constructor(url) { this.url = new URL(url); sockets.push(this); }
    close() { this.closed = true; }
  }
  class Decoder {
    constructor(init) { this.init = init; }
    static async isConfigSupported() { return { supported: codecSupported }; }
    configure() {}
    decode(chunk) {
      if (decodeThrows) throw new Error('Opus decode failure');
      decoded.push(chunk);
    }
    close() { this.closed = true; }
  }
  const window = {
    AudioContext: Context,
    audioUI: { connection() {}, tab() {} },
    monitorApp: {
      async api(path) {
        assert.match(path, /^audio\/stream\/status(\?mutePc=1)?$/);
        if (statusError) throw new Error(statusError);
        if (typeof readiness === 'function') return readiness(path);
        if (readiness) return readiness;
        const mutePc = path.includes('mutePc=1');
        if (!allowSound) {
          return { ready: false, code: 'sound_permission_off', message: 'Enable "Allow PC sound streaming" in the PC app, then try again.', retryable: false, allowSound: false, allowAudio };
        }
        if (mutePc && !allowAudio) {
          return { ready: false, code: 'audio_permission_off', message: 'To mute PC speakers, enable audio volume control in the PC app or turn off "Mute PC speakers while listening".', retryable: false, allowSound: true, allowAudio: false };
        }
        return { ready: true, code: 'ready', message: 'Ready to stream PC sound.', retryable: false, allowSound: true, allowAudio };
      }
    }
  };
  vm.runInNewContext(readFileSync(new URL('../wwwroot/listen.js', import.meta.url), 'utf8'), {
    window,
    document: { getElementById: id => elements[id] },
    URL,
    DataView,
    Uint8Array,
    Float32Array,
    Math: Object.assign(Object.create(Math), { random: () => 0.5 }),
    Date,
    setTimeout: setTimeoutMock,
    clearTimeout: clearTimeoutMock,
    setInterval: () => 1,
    clearInterval: () => {},
    location: { href: 'http://192.168.1.2:8765/', protocol: 'http:' },
    WebSocket: Socket,
    ...(codecs ? { AudioDecoder: Decoder, EncodedAudioChunk: class { constructor(init) { Object.assign(this, init); } } } : {})
  });
  return {
    elements,
    sockets,
    contexts,
    decoded,
    timers,
    window,
    release: () => release(),
    tap: () => elements['listen-toggle'].onclick(),
    stopReconnect: () => elements['listen-stop-reconnect'].onclick(),
    runNextTimer: async () => {
      const next = timers.find(t => !t.cleared && !t.ran);
      assert.ok(next, 'expected a scheduled reconnect timer');
      next.ran = true;
      next.fn();
      await tick();
      return next.ms;
    }
  };
}

function pcmPacket() {
  const data = new ArrayBuffer(9 + 960 * 4), view = new DataView(data);
  view.setUint8(0, 2);
  for (let i = 0; i < 960; i++) {
    view.setInt16(9 + i * 4, 16384, true);
    view.setInt16(11 + i * 4, -16384, true);
  }
  return data;
}

// 1. LAN HTTP PCM playback and clean stop.
{
  const ui = setup();
  assert.equal(ui.elements['listen-toggle'].disabled, false, 'LAN HTTP without WebCodecs can listen');
  ui.tap(); await tick();
  assert.equal(ui.sockets[0].url.searchParams.get('format'), 'pcm16');
  ui.sockets[0].onmessage({ data: pcmPacket() });
  const played = ui.contexts[0].played[0];
  assert.equal(played.buffer.getChannelData(0)[0], 0.5);
  assert.equal(played.buffer.getChannelData(1)[0], -0.5);
  assert.equal(played.time, 0.1);
  assert.match(ui.elements['listen-state'].textContent, /Connected/);
  ui.tap();
  assert.equal(ui.sockets[0].closed, true);
  assert.equal(ui.contexts[0].state, 'closed');
}

// 2. Supported browser retains Opus and stops immediately on unpaired.
{
  const ui = setup({ codecs: true });
  ui.tap(); await tick();
  assert.equal(ui.sockets[0].url.searchParams.has('format'), false, 'supported browsers retain Opus');
  const data = new ArrayBuffer(10);
  new DataView(data).setUint8(0, 1);
  ui.sockets[0].onmessage({ data });
  assert.equal(ui.decoded.length, 1);
  ui.window.audioUI.connection('unpaired');
  assert.equal(ui.sockets[0].closed, true);
  assert.equal(ui.timers.filter(t => !t.cleared).length, 0, 'unpaired cancels all retries');
}

// 3. Unsupported Opus falls back to PCM; Opus decode failure falls back once to PCM.
{
  const ui = setup({ codecs: true, codecSupported: false });
  ui.tap(); await tick();
  assert.equal(ui.sockets[0].url.searchParams.get('format'), 'pcm16', 'unsupported Opus falls back to PCM');
}
{
  const ui = setup({ codecs: true, decodeThrows: true });
  ui.tap(); await tick();
  assert.equal(ui.sockets[0].url.searchParams.has('format'), false);
  const opusFrame = new ArrayBuffer(12);
  new DataView(opusFrame).setUint8(0, 1);
  ui.sockets[0].onmessage({ data: opusFrame });
  await tick();
  assert.equal(ui.sockets.length, 2, 'Opus decode error triggers single PCM fallback stream');
  assert.equal(ui.sockets[1].url.searchParams.get('format'), 'pcm16');
  ui.sockets[1].onmessage({ data: pcmPacket() });
  assert.equal(ui.contexts[0].played.length, 1, 'PCM fallback plays audio cleanly');
}

// 4. Blocked playback and startup cancellation.
{
  const ui = setup({ resumeError: true });
  ui.tap(); await tick();
  assert.equal(ui.sockets.length, 0);
  assert.equal(ui.contexts[0].state, 'closed');
  assert.match(ui.elements['listen-note'].textContent, /Playback blocked/);
}
{
  const ui = setup({ pendingResume: true });
  ui.tap(); ui.tap(); ui.release(); await tick();
  assert.equal(ui.sockets.length, 0, 'stopping during startup never opens a late sound stream');
}

// 5. Server ended message with non-retryable reason does not retry.
{
  const ui = setup();
  ui.tap(); await tick();
  ui.sockets[0].onmessage({ data: '{"type":"ended","code":"sound_permission_off","error":"Sound streaming was turned off.","retryable":false}' });
  assert.equal(ui.sockets[0].closed, true);
  assert.match(ui.elements['listen-note'].textContent, /turned off/);
  assert.equal(ui.timers.filter(t => !t.cleared).length, 0, 'non-retryable ended reason does not schedule reconnect');
}

// 6. Temporary socket loss retries with bounded exponential backoff, resets scheduling on reconnect, and respects Stop reconnecting.
{
  const ui = setup();
  ui.tap(); await tick();
  ui.sockets[0].onmessage({ data: pcmPacket() });
  ui.contexts[0].currentTime = 5.0;
  ui.sockets[0].onclose();
  assert.equal(ui.elements['listen-stop-reconnect'].hidden, false, 'Stop reconnecting button shown during backoff');
  assert.match(ui.elements['listen-state'].textContent, /Reconnecting/);
  const d1 = await ui.runNextTimer();
  assert.equal(d1, 2000, 'first retry uses 2s base backoff');
  assert.equal(ui.sockets.length, 2);
  ui.sockets[1].onclose();
  const d2 = await ui.runNextTimer();
  assert.equal(d2, 4000, 'second retry doubles to 4s');
  ui.sockets[2].onmessage({ data: pcmPacket() });
  assert.equal(ui.elements['listen-stop-reconnect'].hidden, true, 'Stop reconnecting hides after recovery');
  assert.equal(ui.contexts[0].played[1].time, 5.1, 'jitter scheduler resets after reconnect');
  // Next disconnect starts back at 2s and Stop reconnecting cancels it.
  ui.sockets[2].onclose();
  assert.equal(ui.timers.at(-1).ms, 2000, 'backoff resets after successful reconnect');
  ui.stopReconnect();
  assert.equal(ui.timers.at(-1).cleared, true, 'Stop reconnecting cancels pending timer');
  assert.equal(ui.contexts[0].state, 'closed');
}

// 7. Separate mute permission and readiness error code mapping (no retry on permanent codes).
{
  const ui = setup({ allowAudio: false });
  ui.elements['listen-mute'].checked = true;
  ui.tap(); await tick();
  assert.equal(ui.sockets.length, 0);
  assert.match(ui.elements['listen-note'].textContent, /enable audio volume control/);
  assert.equal(ui.contexts[0].state, 'closed');
  ui.elements['listen-mute'].checked = false;
  ui.tap(); await tick();
  assert.equal(ui.sockets.length, 1, 'sound alone never requires volume-control permission');
}

for (const [options, message] of [
  [{ allowSound: false }, /Allow PC sound streaming/],
  [{ readiness: { ready: false, code: 'session_invalid', retryable: false } }, /Pair with the PC again/],
  [{ readiness: { ready: false, code: 'listener_busy', retryable: false } }, /Another phone is already listening/],
  [{ readiness: { ready: false, code: 'no_playback_endpoint', retryable: false } }, /no active playback device/],
  [{ readiness: { ready: false, code: 'unsupported_format', retryable: false } }, /unsupported sound format/],
  [{ readiness: { ready: false, code: 'remote_https_required', retryable: false } }, /HTTPS/],
  [{ readiness: { ready: false, code: 'windows_required', retryable: false } }, /requires Windows/],
  [{ statusError: 'Enter the pairing code from your PC to connect again.' }, /pairing code/],
  [{ statusError: 'PC unreachable.' }, /PC unreachable/]
]) {
  const ui = setup(options);
  ui.tap(); await tick();
  assert.equal(ui.sockets.length, 0);
  assert.equal(ui.timers.filter(t => !t.cleared).length, 0, 'non-retryable preflight failure does not start retry loop');
  assert.match(ui.elements['listen-note'].textContent, message);
}

console.log('PASS: sound playback, readiness diagnostics, Opus-to-PCM fallback, bounded reconnect, scheduler reset, and stop/unpaired cancellation');
