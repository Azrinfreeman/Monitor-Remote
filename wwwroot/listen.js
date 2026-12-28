(() => {
  const $ = id => document.getElementById(id), base = window.audioUI;
  const supported = !!(window.AudioContext || window.webkitAudioContext);
  const JITTER = 0.1, MAX_AHEAD = 0.5;
  const RECONNECT_BASE_MS = 2000, RECONNECT_MAX_MS = 30000;
  const NON_RETRYABLE_CODES = new Set([
    'sound_permission_off',
    'audio_permission_off',
    'session_invalid',
    'listener_busy',
    'windows_required',
    'no_playback_endpoint',
    'unsupported_format',
    'remote_https_required',
    'device_changed'
  ]);
  const REASON_MESSAGES = {
    sound_permission_off: 'Enable "Allow PC sound streaming" in the PC app, then try again.',
    audio_permission_off: 'To mute PC speakers, enable audio volume control in the PC app or turn off "Mute PC speakers while listening".',
    session_invalid: 'Pair with the PC again.',
    listener_busy: 'Another phone is already listening to PC sound. Stop it there or in the PC app first.',
    windows_required: 'PC sound streaming requires Windows.',
    no_playback_endpoint: 'Windows has no active playback device. Connect speakers or headphones, then try again.',
    unsupported_format: 'The PC playback device uses an unsupported sound format.',
    remote_https_required: 'Use the HTTPS address when listening from outside your home network.',
    audio_service_unavailable: 'Windows Audio service is unavailable. Check Windows sound settings and try again.',
    power_transition: 'A PC power transition is in progress. Wait for the PC to finish, then try again.'
  };

  let socket = null, context = null, decoder = null, analyser = null;
  let nextTime = 0, listening = false, reconnecting = false, sessionToken = 0;
  let reconnectTimer = null, reconnectAttempt = 0, pcmFallbackTried = false;
  let packetsReceived = 0, lastSignalAt = 0, connectedAt = 0, stateTimer = null;
  const samples = new Uint8Array(128);

  // Output level for the on-screen meter (0 to 1).
  window.listenLevel = () => {
    if (!analyser) return 0;
    analyser.getByteTimeDomainData(samples);
    let sum = 0;
    for (const v of samples) {
      const x = (v - 128) / 128;
      sum += x * x;
    }
    return Math.sqrt(sum / samples.length);
  };

  function note(text) {
    const el = $('listen-note');
    if (el) el.textContent = text;
  }

  function setSignalState(text) {
    const el = $('listen-state');
    if (!el) return;
    if (!text) {
      el.hidden = true;
      el.textContent = '';
      return;
    }
    el.hidden = false;
    el.textContent = text;
  }

  function button() {
    const mute = $('listen-mute');
    if (mute) mute.disabled = listening || reconnecting;
    const card = $('listen');
    if (card) card.dataset.live = String(listening && !reconnecting);
    const toggle = $('listen-toggle');
    if (toggle) {
      toggle.textContent = listening || reconnecting ? 'Stop listening' : 'Listen to PC sound';
      toggle.disabled = !supported;
    }
    const stopReconnect = $('listen-stop-reconnect');
    if (stopReconnect) stopReconnect.hidden = !reconnecting;
  }

  function clearTimers() {
    if (reconnectTimer) {
      clearTimeout(reconnectTimer);
      reconnectTimer = null;
    }
    if (stateTimer) {
      clearInterval(stateTimer);
      stateTimer = null;
    }
  }

  function closeTransport() {
    if (socket) {
      socket.onclose = socket.onerror = socket.onmessage = null;
      try { socket.close(); } catch { /* already closed */ }
      socket = null;
    }
    if (decoder) {
      try { decoder.close(); } catch { /* already closed */ }
      decoder = null;
    }
  }

  function stop(message) {
    const wasActive = listening || reconnecting;
    sessionToken++;
    listening = false;
    reconnecting = false;
    reconnectAttempt = 0;
    pcmFallbackTried = false;
    packetsReceived = 0;
    lastSignalAt = 0;
    connectedAt = 0;
    clearTimers();
    closeTransport();
    if (context) {
      context.close().catch(() => {});
      context = null;
      analyser = null;
    }
    nextTime = 0;
    setSignalState('');
    button();
    if (message) {
      note(message);
    } else if (wasActive) {
      note('Stopped listening.');
    }
  }

  function play(audioData) {
    if (!context) {
      audioData.close();
      return;
    }
    const buffer = context.createBuffer(audioData.numberOfChannels, audioData.numberOfFrames, audioData.sampleRate);
    for (let channel = 0; channel < audioData.numberOfChannels; channel++) {
      const data = new Float32Array(audioData.numberOfFrames);
      audioData.copyTo(data, { planeIndex: channel, format: 'f32-planar' });
      buffer.copyToChannel(data, channel);
    }
    audioData.close();
    schedule(buffer);
  }

  function schedule(buffer) {
    if (!context) return;
    const now = context.currentTime;
    // Re-anchor after an underrun, and drop audio that would put playback too far behind the PC.
    if (nextTime < now + 0.02) nextTime = now + JITTER;
    if (nextTime - now > MAX_AHEAD) return;
    const source = context.createBufferSource();
    source.buffer = buffer;
    source.connect(analyser || context.destination);
    source.start(nextTime);
    nextTime += buffer.duration;
  }

  function computeReconnectDelay(attempt) {
    const raw = Math.min(RECONNECT_MAX_MS, RECONNECT_BASE_MS * Math.pow(2, Math.max(0, attempt)));
    const factor = typeof Math.random === 'function' ? 0.85 + Math.random() * 0.3 : 1;
    return Math.round(raw * factor);
  }

  function describeReadiness(readiness) {
    if (readiness && typeof readiness.message === 'string' && readiness.message.length > 0) {
      return readiness.message;
    }
    if (readiness && readiness.code && REASON_MESSAGES[readiness.code]) {
      return REASON_MESSAGES[readiness.code];
    }
    return 'PC sound is currently unavailable.';
  }

  function isNonRetryableError(error) {
    const msg = String(error?.message || '');
    return /pair|pairing code|https|permission|allow pc sound|volume control|another phone|no active playback|unsupported|requires windows/i.test(msg);
  }

  function startSignalMonitor(runToken) {
    if (stateTimer) clearInterval(stateTimer);
    if (typeof setInterval !== 'function') return;
    stateTimer = setInterval(() => {
      if (runToken !== sessionToken || !listening || reconnecting) return;
      if (packetsReceived === 0) return;
      const level = window.listenLevel();
      const now = Date.now();
      if (level > 0.005) {
        lastSignalAt = now;
        setSignalState('Connected · Receiving audio');
      } else if (now - Math.max(lastSignalAt, connectedAt) >= 2500) {
        setSignalState('Connected · PC is silent');
      }
    }, 1000);
  }

  function scheduleAudioReconnect(runToken, reasonText) {
    if (runToken !== sessionToken || !listening) return;
    closeTransport();
    if (stateTimer) {
      clearInterval(stateTimer);
      stateTimer = null;
    }
    nextTime = 0;
    reconnecting = true;
    const delay = computeReconnectDelay(reconnectAttempt);
    reconnectAttempt++;
    button();
    setSignalState('Reconnecting…');
    note(reasonText || 'Connection to PC sound interrupted. Reconnecting…');
    reconnectTimer = setTimeout(() => {
      reconnectTimer = null;
      if (runToken !== sessionToken || !listening) return;
      connectStream(runToken, { forcePcm: pcmFallbackTried, isRetry: true });
    }, delay);
  }

  async function checkReadiness(mutePc) {
    const query = mutePc ? 'audio/stream/status?mutePc=1' : 'audio/stream/status';
    const result = await window.monitorApp.api(query);
    if (result && typeof result.ready === 'boolean') {
      return result;
    }
    // Compatibility fallback if a test or older server responds with /api/status shape.
    const capabilities = result?.capabilities || {};
    if (!capabilities.allowSound) {
      return { ready: false, code: 'sound_permission_off', message: REASON_MESSAGES.sound_permission_off, retryable: false, allowSound: false, allowAudio: !!capabilities.allowAudio };
    }
    if (mutePc && !capabilities.allowAudio) {
      return { ready: false, code: 'audio_permission_off', message: REASON_MESSAGES.audio_permission_off, retryable: false, allowSound: true, allowAudio: false };
    }
    return { ready: true, code: 'ready', message: 'Ready to stream PC sound.', retryable: false, allowSound: true, allowAudio: !!capabilities.allowAudio };
  }

  async function connectStream(runToken, { forcePcm = false, isRetry = false } = {}) {
    if (runToken !== sessionToken || !listening || !context) return;
    const mutePc = !!$('listen-mute')?.checked;
    note(isRetry ? 'Reconnecting to PC sound…' : 'Checking PC audio…');
    setSignalState(isRetry ? 'Reconnecting…' : 'Checking PC audio…');

    let readiness;
    try {
      readiness = await checkReadiness(mutePc);
    } catch (error) {
      if (runToken !== sessionToken || !listening) return;
      if (isRetry && !isNonRetryableError(error)) {
        scheduleAudioReconnect(runToken, 'Waiting for PC sound to return…');
        return;
      }
      stop(error.message || 'Could not reach PC audio status. Check the PC connection.');
      return;
    }
    if (runToken !== sessionToken || !listening) return;

    if (!readiness.ready) {
      const code = readiness.code || 'audio_service_unavailable';
      const message = describeReadiness(readiness);
      if (NON_RETRYABLE_CODES.has(code) || !readiness.retryable) {
        stop(message);
        return;
      }
      scheduleAudioReconnect(runToken, message);
      return;
    }

    if (mutePc && readiness.allowAudio === false) {
      stop(REASON_MESSAGES.audio_permission_off);
      return;
    }

    const config = { codec: 'opus', sampleRate: 48000, numberOfChannels: 2 };
    let opus = false;
    if (!forcePcm && typeof AudioDecoder === 'function' && typeof EncodedAudioChunk === 'function') {
      try {
        opus = (await AudioDecoder.isConfigSupported(config)).supported;
      } catch {
        opus = false;
      }
    }
    if (runToken !== sessionToken || !listening) return;

    const triggerPcmFallback = () => {
      if (runToken !== sessionToken || !listening) return;
      if (opus && !pcmFallbackTried) {
        pcmFallbackTried = true;
        closeTransport();
        nextTime = 0;
        note('Switching to compatibility audio mode…');
        connectStream(runToken, { forcePcm: true, isRetry: false });
        return;
      }
      stop('This browser could not decode PC sound. Try another browser or tap Listen again.');
    };

    if (opus) {
      try {
        decoder = new AudioDecoder({
          output: play,
          error: () => triggerPcmFallback()
        });
        decoder.configure(config);
      } catch {
        triggerPcmFallback();
        return;
      }
    }

    const url = new URL('/api/audio/stream', location.href);
    if (mutePc) url.searchParams.set('mutePc', '1');
    if (!opus) url.searchParams.set('format', 'pcm16');
    url.protocol = location.protocol === 'https:' ? 'wss:' : 'ws:';

    let endedByServer = false;
    let firstPacket = true;
    nextTime = 0;
    socket = new WebSocket(url);
    socket.binaryType = 'arraybuffer';

    socket.onmessage = event => {
      if (runToken !== sessionToken || !listening) return;
      if (typeof event.data === 'string') {
        endedByServer = true;
        let payload = null;
        try { payload = JSON.parse(event.data); } catch { /* ignore */ }
        const code = payload?.code || '';
        const text = payload?.error || REASON_MESSAGES[code] || 'Sound stream ended.';
        const retryable = payload?.retryable === true && !NON_RETRYABLE_CODES.has(code);
        if (retryable) {
          scheduleAudioReconnect(runToken, text);
        } else {
          stop(text);
        }
        return;
      }
      const view = new DataView(event.data);
      if (view.byteLength <= 9 || view.getUint8(0) !== (opus ? 1 : 2)) return;
      if (firstPacket) {
        firstPacket = false;
        reconnecting = false;
        reconnectAttempt = 0;
        connectedAt = Date.now();
        lastSignalAt = connectedAt;
        button();
        setSignalState(opus ? 'Connected · Opus audio' : 'Connected · PCM audio');
        note(mutePc ? 'Listening. PC speakers are muted until you stop.' : 'Listening. PC speakers keep playing too.');
        startSignalMonitor(runToken);
      }
      packetsReceived++;
      const timestamp = view.getUint32(5, true) / 48000 * 1e6;
      try {
        if (opus) {
          decoder.decode(new EncodedAudioChunk({ type: 'key', timestamp, data: new Uint8Array(event.data, 9) }));
        } else {
          if (view.byteLength !== 9 + 960 * 2 * 2) throw new Error('Invalid PCM frame');
          const buffer = context.createBuffer(2, 960, 48000);
          for (let channel = 0; channel < 2; channel++) {
            const data = buffer.getChannelData(channel);
            for (let i = 0; i < 960; i++) {
              data[i] = view.getInt16(9 + (i * 2 + channel) * 2, true) / 32768;
            }
          }
          schedule(buffer);
        }
      } catch {
        triggerPcmFallback();
      }
    };

    socket.onclose = () => {
      if (runToken !== sessionToken || !listening || endedByServer) return;
      scheduleAudioReconnect(runToken, 'Sound stream interrupted. Reconnecting…');
    };

    socket.onerror = () => {
      if (runToken !== sessionToken || !listening || endedByServer) return;
      scheduleAudioReconnect(runToken, 'Could not reach PC sound. Reconnecting…');
    };
  }

  async function start() {
    if (!supported) {
      note('This browser cannot play PC sound. Try another browser.');
      return;
    }
    const runToken = ++sessionToken;
    let started;
    try {
      // Creating and resuming the AudioContext inside the tap is what lets iOS play sound.
      context = new (window.AudioContext || window.webkitAudioContext)({ sampleRate: 48000, latencyHint: 'interactive' });
      started = context;
      const resumed = context.resume();
      analyser = context.createAnalyser();
      analyser.fftSize = 256;
      analyser.connect(context.destination);
      nextTime = 0;
      listening = true;
      reconnecting = false;
      reconnectAttempt = 0;
      pcmFallbackTried = false;
      packetsReceived = 0;
      button();
      note('Checking PC audio…');
      setSignalState('Checking PC audio…');
      await resumed;
      if (runToken !== sessionToken || context !== started) return;
      if (context.state !== 'running') {
        throw new Error('Playback was blocked. Tap Listen again to allow sound.');
      }
      await connectStream(runToken, { forcePcm: false, isRetry: false });
    } catch (error) {
      if (runToken === sessionToken && (!started || context === started)) {
        stop(error.message || 'Could not start sound playback. Try listening again.');
      }
    }
  }

  try {
    if ($('listen-mute') && localStorage.getItem('listen-mute') === '1') {
      $('listen-mute').checked = true;
    }
  } catch { /* private mode */ }

  $('listen-mute')?.addEventListener('change', () => {
    try {
      localStorage.setItem('listen-mute', $('listen-mute').checked ? '1' : '0');
    } catch { /* private mode */ }
  });

  $('listen-toggle').onclick = () => {
    if (listening || reconnecting) {
      stop();
    } else {
      start();
    }
  };

  if ($('listen-stop-reconnect')) {
    $('listen-stop-reconnect').onclick = () => stop('Stopped reconnecting to PC sound.');
  }

  window.audioUI = {
    connection(state) {
      base.connection(state);
      if (state === 'unpaired') {
        stop();
        return;
      }
      if (state === 'offline' && listening) {
        scheduleAudioReconnect(sessionToken, 'Connection to PC lost. Reconnecting when PC is reachable…');
        return;
      }
      if (state === 'connected' && listening && reconnecting) {
        if (reconnectTimer) {
          clearTimeout(reconnectTimer);
          reconnectTimer = null;
        }
        connectStream(sessionToken, { forcePcm: pcmFallbackTried, isRetry: true });
      }
    },
    tab(active) { base.tab(active); }
  };

  button();
  if (!supported) {
    note('This browser cannot play PC sound. Try another browser.');
  }
})();
