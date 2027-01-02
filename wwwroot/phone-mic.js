(() => {
  const get = id => document.getElementById(id);
  const toggle = get('mic-toggle');
  const note = get('mic-note');
  const mute = get('mic-mute');
  const gain = get('mic-gain');
  const controls = get('mic-controls');
  const meter = get('mic-level');
  const interrupted = 'Phone mic disconnected. Check Input 1 B1 in Banana before speaking.';
  let session = null;

  function release(run) {
    clearTimeout(run.timer);
    if (run.stream) {
      for (const track of run.stream.getTracks()) {
        track.stop();
      }
    }
    if (run.context) {
      run.context.onstatechange = null;
      run.context.close().catch(() => {});
      run.context = null;
    }
    controls.hidden = true;
    meter.value = 0;
  }

  function finish(run, message) {
    if (session !== run) {
      return;
    }
    session = null;
    release(run);
    run.socket?.close();
    toggle.disabled = false;
    toggle.textContent = 'Use phone as mic';
    note.textContent = message;
  }

  function stop() {
    const run = session;
    if (!run || run.stopping) {
      return;
    }
    if (!run.ready || run.socket.readyState !== WebSocket.OPEN) {
      finish(run, 'Microphone cancelled.');
      return;
    }
    run.stopping = true;
    release(run);
    toggle.disabled = true;
    note.textContent = 'Stopping and checking B1…';
    run.timer = setTimeout(() => finish(run, interrupted), 4000);
    run.socket.send('restore');
  }

  function updateGain() {
    get('mic-percent').textContent = gain.value + '%';
    if (session?.gain) {
      session.gain.gain.value = session.muted ? 0 : Number(gain.value) / 100;
    }
  }

  function openSocket(run, processor) {
    const socket = new WebSocket('wss://' + location.host + '/api/audio/mic');
    run.socket = socket;
    socket.onclose = () => finish(run, interrupted);
    socket.onerror = () => finish(run, 'Cannot open the secure microphone connection. Check PC permission.');
    socket.onmessage = event => {
      if (session !== run) {
        return;
      }
      if (event.data === 'ready' || event.data === 'live') {
        if (run.stopping) {
          return;
        }
        clearTimeout(run.timer);
        if (!run.ready) {
          run.gain.connect(processor);
        }
        run.ready = true;
        run.live = event.data === 'live';
        controls.hidden = false;
        mute.disabled = !run.live;
        mute.textContent = 'Mute phone';
        note.textContent = run.live ? 'Phone mic live on B1. Desk mic off B1.' : 'Speak now to switch B1. Your desk mic is still live.';
        toggle.textContent = 'Stop and restore desk mic';
        return;
      }
      finish(run, event.data);
    };
    processor.port.onmessage = event => {
      if (session !== run || !run.ready || run.stopping || socket.readyState !== WebSocket.OPEN) {
        return;
      }
      if (socket.bufferedAmount > 9640 || run.context.currentTime - event.data.time > 0.25) {
        finish(run, interrupted);
        return;
      }
      if (run.muted) {
        new Uint8Array(event.data.frame, 4).fill(0);
        meter.value = 0;
      }
      new DataView(event.data.frame).setUint32(0, run.frames, true);
      socket.send(event.data.frame);
      run.frames++;
      if (!run.muted && run.frames % 5 === 0) {
        meter.value = Math.sqrt(event.data.peak);
      }
    };
  }

  async function start() {
    if (!window.isSecureContext || location.protocol !== 'https:') {
      note.textContent = 'On the PC, stop the server and open Advanced to set up iPhone HTTPS. Pair again using the new QR code.';
      return;
    }
    if (!navigator.mediaDevices?.getUserMedia || !window.AudioWorkletNode) {
      note.textContent = 'Open the secure controller in Safari with microphone access enabled.';
      return;
    }
    const run = { frames: 0, muted: false };
    session = run;
    toggle.textContent = 'Cancel';
    note.textContent = 'Checking PC permission…';
    run.timer = setTimeout(() => finish(run, 'Microphone setup timed out.'), 30000);
    try {
      const context = new AudioContext();
      run.context = context;
      await context.resume();
      if (session !== run) {
        return;
      }
      const status = await window.monitorApp.api('audio/mic/status');
      if (session !== run) {
        return;
      }
      if (status.error) {
        finish(run, status.error);
        return;
      }
      await context.audioWorklet.addModule('/mic-worklet.js');
      if (session !== run) {
        return;
      }
      note.textContent = 'Allow microphone access in Safari.';
      const stream = await navigator.mediaDevices.getUserMedia({ audio: { channelCount: 1 }, video: false });
      if (session !== run) {
        for (const track of stream.getTracks()) {
          track.stop();
        }
        return;
      }
      run.stream = stream;
      const track = stream.getAudioTracks()[0];
      track.onended = track.onmute = () => finish(run, interrupted);
      context.onstatechange = () => {
        if (context.state !== 'running') {
          finish(run, interrupted);
        }
      };
      await context.resume();
      if (session !== run) {
        return;
      }
      const processor = new AudioWorkletNode(context, 'phone-mic', { channelCount: 1, channelCountMode: 'explicit' });
      processor.onprocessorerror = () => finish(run, interrupted);
      run.gain = context.createGain();
      updateGain();
      const source = context.createMediaStreamSource(stream);
      source.connect(run.gain);
      // The worklet writes no audio to its output. Keep it scheduled without sidetone.
      processor.connect(context.destination);
      run.source = source;
      run.processor = processor;
      note.textContent = 'Checking Voicemeeter Input 2…';
      openSocket(run, processor);
    } catch (error) {
      const denied = error.name === 'NotAllowedError';
      finish(run, denied ? 'Allow microphone access in Safari website settings.' : error.message);
    }
  }

  toggle.onclick = () => {
    if (session) {
      stop();
    } else {
      start();
    }
  };
  gain.oninput = updateGain;
  mute.onclick = () => {
    if (!session?.live) {
      return;
    }
    session.muted = !session.muted;
    session.stream.getAudioTracks()[0].enabled = !session.muted;
    updateGain();
    mute.textContent = session.muted ? 'Unmute phone' : 'Mute phone';
    note.textContent = session.muted ? 'Phone muted. Desk mic off B1.' : 'Phone mic live on B1.';
  };
  function interrupt() {
    if (session && !session.stopping) {
      finish(session, interrupted);
    }
  }
  window.addEventListener('pagehide', interrupt);
  document.addEventListener('visibilitychange', () => {
    if (document.hidden) {
      interrupt();
    }
  });
  window.phoneMic = {
    connection(state) {
      if (state !== 'connected') {
        interrupt();
      }
    }
  };
})();
