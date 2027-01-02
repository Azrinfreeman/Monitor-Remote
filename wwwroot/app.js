const $ = id => document.getElementById(id);
const cards = new Map();
let epoch = 0, paired = false, loading = false, pairing = false, powerBusy = false, loggingOut = false;
let connection = 'connecting', resumePending = false, displayBlanked = false;
let wakeTimer = null, wakeDeadline = 0, sendAwakeAfterReconnect = false;
let checkingSession = true;
let reconnectTimer = null, reconnectAttempt = 0, reconnectSuppressed = false;
const reconnectBaseMs = 2000, reconnectMaxMs = 30000;
const activeRequests = new Set();
const powerActionIds = ['off', 'wake', 'redetect', 'blank'];
function readLocal(key) {
  try { return window.localStorage?.getItem(key) || null; } catch { return null; }
}
function readCachedWol() {
  const raw = readLocal('monitor-wol-profile');
  if (!raw) return null;
  try {
    const parsed = JSON.parse(raw);
    if (parsed && typeof parsed.mac === 'string' && parsed.mac.length > 0) return parsed;
  } catch { /* ignore invalid cache */ }
  return null;
}
function sanitizeShortcutName(name) {
  if (typeof name !== 'string') return null;
  const cleaned = name.replace(/[\u0000-\u001F\u007F]/g, '').trim();
  if (!cleaned || cleaned.length > 80) return null;
  if (/^[a-z][a-z0-9+.-]*:/i.test(cleaned)) return null;
  return cleaned;
}
function buildShortcutUrl(name) {
  const safe = sanitizeShortcutName(name);
  if (!safe) return null;
  return 'shortcuts://run-shortcut?name=' + encodeURIComponent(safe);
}
function stopWakeWait() {
  if (wakeTimer) { clearInterval(wakeTimer); wakeTimer = null; }
  wakeDeadline = 0;
  const cancelBtn = $('sleep-wait-cancel');
  if (cancelBtn) cancelBtn.hidden = true;
}
function updateSleepRecovery() {
  const box = $('sleep-recovery');
  if (!box) return;
  const profile = readCachedWol();
  const waiting = wakeDeadline > Date.now();
  const show = (connection === 'offline' || waiting) && connection !== 'connected' && profile !== null;
  box.hidden = !show;
  if (!show) return;
  const shortcut = sanitizeShortcutName(readLocal('monitor-wol-shortcut'));
  const shortcutBtn = $('sleep-wake-shortcut');
  if (shortcutBtn) shortcutBtn.hidden = !shortcut;
  const note = $('sleep-recovery-note');
  if (note) {
    if (wakeDeadline > Date.now()) {
      const remaining = Math.max(0, Math.ceil((wakeDeadline - Date.now()) / 1000));
      note.textContent = 'Waiting for ' + (profile.pcName || 'PC') + ' to wake… (' + remaining + 's left). MAC ' + profile.mac + '.';
    } else {
      note.textContent = (profile.pcName || 'PC') + ' may be asleep. MAC ' + profile.mac + ' · Broadcast ' + (profile.broadcast || 'subnet') + ' · Port ' + (profile.port || 9) + '.';
    }
  }
  const cancelBtn = $('sleep-wait-cancel');
  if (cancelBtn) cancelBtn.hidden = wakeDeadline <= Date.now();
}
function startWakeWait() {
  stopWakeWait();
  wakeDeadline = Date.now() + 45000;
  sendAwakeAfterReconnect = true;
  updateSleepRecovery();
  wakeTimer = setInterval(() => {
    if (connection === 'connected') {
      stopWakeWait();
      updateSleepRecovery();
      return;
    }
    if (Date.now() >= wakeDeadline) {
      sendAwakeAfterReconnect = false;
      stopWakeWait();
      const note = $('sleep-recovery-note');
      if (note) note.textContent = 'PC did not respond within 45 seconds. Confirm Ethernet WoL and BIOS settings, then try again.';
      return;
    }
    updateSleepRecovery();
    if (!document.hidden && !loading && !pairing && !loggingOut) load();
  }, 2000);
}
function stopReconnectSupervisor() {
  if (reconnectTimer) {
    clearTimeout(reconnectTimer);
    reconnectTimer = null;
  }
  const stopBtn = $('stop-reconnect');
  if (stopBtn) stopBtn.hidden = true;
}
function computeReconnectDelay(attempt) {
  const raw = Math.min(reconnectMaxMs, reconnectBaseMs * Math.pow(2, Math.max(0, attempt)));
  const factor = typeof Math.random === 'function' ? 0.85 + Math.random() * 0.3 : 1;
  return Math.min(reconnectMaxMs, Math.round(raw * factor));
}
function scheduleReconnect() {
  if ((!paired && !checkingSession) || reconnectSuppressed || wakeDeadline > Date.now() || document.hidden || connection !== 'offline') {
    return;
  }
  if (reconnectTimer) return;
  const delay = computeReconnectDelay(reconnectAttempt);
  reconnectAttempt++;
  const stopBtn = $('stop-reconnect');
  if (stopBtn) stopBtn.hidden = false;
  reconnectTimer = setTimeout(() => {
    reconnectTimer = null;
    if ((paired || checkingSession) && !reconnectSuppressed && wakeDeadline <= Date.now() && !document.hidden && connection === 'offline' && !loading && !pairing && !loggingOut) {
      load();
    }
  }, delay);
}
function setConnection(state, text) {
  connection = state;
  $('status').dataset.state = state;
  $('status').textContent = text;
  if (state === 'connected') {
    stopWakeWait();
    stopReconnectSupervisor();
    reconnectAttempt = 0;
    reconnectSuppressed = false;
  } else if (state === 'unpaired') {
    stopWakeWait();
    stopReconnectSupervisor();
    reconnectAttempt = 0;
    reconnectSuppressed = false;
  } else if (state === 'offline') {
    scheduleReconnect();
  }
  updateControls();
  updateSleepRecovery();
  window.monitorFeatures?.connection(state);
}
function stopCards() {
  for (const card of cards.values()) {
    clearTimeout(card.timer); card.pending = null; card.revision++;
  }
}
function invalidateSession(text) {
  checkingSession = false;
  epoch++; paired = false; resumePending = false; stopCards();
  if (powerBusy) $('power-status').textContent = 'Connection changed. Visible display state is unconfirmed.';
  for (const controller of activeRequests) controller.abort();
  $('pair').hidden = false; $('controls').hidden = true;
  setConnection('unpaired', text);
}
function isBusy() {
  return loading || powerBusy || [...cards.values()].some(c => c.running || c.pending !== null);
}
function updateControls() {
  const unavailable = !paired || connection !== 'connected';
  $('refresh').disabled = unavailable || isBusy();
  $('logout').disabled = !paired || loading || powerBusy;
  for (const id of powerActionIds) {
    const button = $(id);
    if (!button) continue;
    const blockedByRemote = (id === 'off' || id === 'blank') && !!window.monitorFeatures?.remoteActive;
    button.disabled = unavailable || isBusy() || blockedByRemote;
  }
  $('connect').disabled = pairing || loading || loggingOut;
  $('retry-connection').hidden = connection !== 'offline';
  $('retry-connection').disabled = loading || pairing || loggingOut;
  const stopReconnectBtn = $('stop-reconnect');
  if (stopReconnectBtn) {
    stopReconnectBtn.hidden = (!paired && !checkingSession) || connection !== 'offline' || reconnectSuppressed || !reconnectTimer;
  }
  for (const card of cards.values()) {
    const disabled = unavailable || loading || powerBusy || !card.supported;
    card.slider.disabled = disabled;
    for (const button of card.buttons) button.disabled = disabled;
    card.retry.disabled = disabled || card.running;
  }
}
async function api(path, data) {
  const controller = new AbortController(), requestEpoch = epoch;
  activeRequests.add(controller);
  const timer = setTimeout(() => controller.abort(), 12000);
  try {
    const response = await fetch('/api/' + path, {
      signal: controller.signal, cache: 'no-store',
      ...(data === undefined ? {} : { method: 'POST', headers: { 'Content-Type': 'application/json', 'X-Monitor-Request': '1' }, body: JSON.stringify(data) })
    });
    if (requestEpoch !== epoch) throw Error('Session changed. Connect again.');
    if (response.status === 401) {
      const text = path === 'pair' ? 'Code incorrect or expired. Choose New pairing code on the PC.' : 'Enter the pairing code from your PC to connect again.';
      invalidateSession(text); const error = Error(text); error.status = 401; throw error;
    }
    if (!response.ok) {
      const body = await response.json().catch(() => ({}));
      const error = Error(body.error || (response.status === 429 ? 'Too many attempts. Wait 10 minutes.' : 'Request failed (' + response.status + ').'));
      error.status = response.status; error.details = body; throw error;
    }
    const result = await response.json().catch(() => ({}));
    if (requestEpoch !== epoch) throw Error('Session changed. Connect again.');
    return result;
  } catch (error) {
    if (path !== 'monitors' && requestEpoch === epoch && (error.name === 'AbortError' || error instanceof TypeError)) {
      stopCards();
      setConnection('offline', 'PC unreachable. Check Wi-Fi and that the app is running, then reconnect.');
      throw Error('No response from the PC. The request may have reached it; reconnect to check before retrying.');
    }
    throw error;
  } finally { clearTimeout(timer); activeRequests.delete(controller); }
}
function report(error) {
  if (connection !== 'offline' && connection !== 'unpaired') $('status').textContent = error.message;
}
function idle() {
  updateControls();
  if (resumePending && !isBusy() && !document.hidden) {
    resumePending = false; load();
  }
}
function createCard(monitor) {
  const element = document.createElement('article'), heading = document.createElement('div');
  heading.className = 'monitor-heading';
  const title = document.createElement('h2'), output = document.createElement('output');
  const slider = document.createElement('input'), presets = document.createElement('div');
  const note = document.createElement('p'), retry = document.createElement('button');
  slider.type = 'range'; slider.min = 0; slider.max = 100; slider.step = 1;
  slider.id = 'brightness-' + monitor.id; output.setAttribute('for', slider.id);
  note.className = 'monitor-note'; note.setAttribute('role', 'status');
  note.id = 'note-' + monitor.id; slider.setAttribute('aria-describedby', note.id);
  presets.className = 'presets';
  retry.textContent = 'Retry brightness'; retry.className = 'secondary'; retry.hidden = true;
  const card = { element, title, output, slider, note, retry, buttons: [], id: monitor.id, pending: null, running: false, revision: 0, confirmed: null, supported: false, desired: null, timer: null };
  function choose(value, debounce = false) {
    if (slider.disabled) return;
    card.revision++; card.desired = value; card.pending = value;
    slider.value = value; output.textContent = value + '%';
    note.textContent = 'Requested ' + value + '%'; retry.hidden = true;
    clearTimeout(card.timer);
    if (debounce) card.timer = setTimeout(() => sendBrightness(card), 180);
    else sendBrightness(card);
    updateControls();
  }
  slider.addEventListener('input', () => choose(Number(slider.value), true));
  for (const value of [25, 50, 75, 100]) {
    const button = document.createElement('button'); button.textContent = value + '%';
    button.onclick = () => choose(value); presets.append(button); card.buttons.push(button);
  }
  retry.onclick = () => choose(card.desired);
  heading.append(title, output); element.append(heading, slider, presets, note, retry);
  return card;
}
function reconcile(monitors) {
  const ids = new Set(monitors.map(m => m.id));
  for (const [id, card] of cards) if (!ids.has(id)) {
    clearTimeout(card.timer); card.pending = null; card.revision++;
    card.element.remove(); cards.delete(id);
  }
  $('empty').hidden = monitors.length > 0;
  for (const monitor of monitors) {
    let card = cards.get(monitor.id);
    if (!card) { card = createCard(monitor); cards.set(monitor.id, card); $('monitors').append(card.element); }
    card.supported = monitor.supported;
    card.title.textContent = monitor.name || 'Monitor ' + monitor.id;
    card.slider.setAttribute('aria-label', card.title.textContent + ' brightness');
    card.confirmed = Number.isFinite(monitor.brightness) ? monitor.brightness : null;
    card.desired = card.confirmed; card.slider.value = card.confirmed ?? 50;
    card.output.textContent = card.confirmed === null ? 'Unavailable' : card.confirmed + '%';
    card.retry.hidden = true;
    card.note.textContent = !card.supported ? 'Brightness unavailable. Enable DDC/CI in the monitor menu; this connection may not support it.' : card.confirmed === null ? 'Brightness readback unavailable.' : 'Monitor reports ' + card.confirmed + '%';
  }
}
async function sendBrightness(card) {
  if (card.running || card.pending === null || connection !== 'connected' || !paired || cards.get(card.id) !== card) return;
  clearTimeout(card.timer);
  const value = card.pending, revision = card.revision, requestEpoch = epoch;
  card.pending = null; card.running = true;
  card.note.textContent = 'Applying ' + value + '%…'; updateControls();
  try {
    const result = await api('monitors/' + encodeURIComponent(card.id) + '/brightness', { value });
    if (requestEpoch !== epoch || cards.get(card.id) !== card) return;
    const actual = Number.isFinite(result.brightness) ? result.brightness : result.confirmed ? value : null;
    if (actual !== null) card.confirmed = actual;
    if (revision === card.revision) {
      if (actual !== null) {
        card.slider.value = actual; card.output.textContent = actual + '%';
        card.note.textContent = result.confirmed ? 'Confirmed by monitor: ' + actual + '%' : 'Monitor reports ' + actual + '%; requested ' + value + '%.';
      } else card.note.textContent = 'Requested ' + value + '%; readback unavailable. Value is unconfirmed.';
    }
  } catch (error) {
    if (requestEpoch === epoch && cards.get(card.id) === card) {
      card.pending = null; clearTimeout(card.timer);
      card.slider.value = card.confirmed ?? value;
      card.output.textContent = card.confirmed === null ? 'Unconfirmed' : card.confirmed + '%';
      card.note.textContent = error.message + (card.confirmed === null ? '' : ' Last confirmed: ' + card.confirmed + '%.');
      card.retry.hidden = false;
    }
  } finally {
    card.running = false;
    if (card.pending !== null && requestEpoch === epoch && connection === 'connected') sendBrightness(card);
    idle();
  }
}
async function load() {
  if (loading || pairing || loggingOut) return;
  if (isBusy()) { resumePending = true; return; }
  loading = true;
  const requestEpoch = epoch;
  setConnection(paired ? 'reconnecting' : 'connecting', paired ? 'Reconnecting to your PC…' : 'Checking connection…');
  try {
    let health = await api('status');
    if (requestEpoch !== epoch) {
      return;
    }
    checkingSession = false;
    paired = true;
    $('pair').hidden = true;
    $('controls').hidden = false;
    try {
      const monitors = await api('monitors');
      if (requestEpoch !== epoch) {
        return;
      }
      reconcile(monitors);
      $('empty').textContent = 'No monitors detected. Check cables and refresh readings.';
    } catch (error) {
      if (requestEpoch !== epoch) {
        return;
      }
      if (error.status === 403) {
        throw error;
      }
      // Confirm the session separately before treating this as a display-only failure.
      health = await api('status');
      if (requestEpoch !== epoch) {
        return;
      }
      reconcile([]);
      $('empty').textContent = 'Display readings unavailable. Choose Refresh readings to try again.';
    }
    const wasBlanked = displayBlanked;
    displayBlanked = !!health.displayBlanked;
    if (displayBlanked) {
      $('power-status').textContent = 'Displays are blanked (monitor kept awake). Tap Wake displays to restore.';
    } else if (wasBlanked) {
      $('power-status').textContent = 'Displays are no longer blanked. Visible display state is unconfirmed.';
    }
    window.monitorFeatures?.health(health);
    const policyEl = $('session-policy');
    if (policyEl && health.sessionPolicy) {
      policyEl.textContent = health.sessionPolicy === 'finite'
        ? 'Session policy: Finite (12h home / 2h remote).'
        : 'Session policy: Persistent until revoked or server restart.';
    }
    setConnection('connected', health.simulated ? 'Connected · Demo mode — no hardware commands' : 'Connected to your PC');
    if (sendAwakeAfterReconnect) {
      sendAwakeAfterReconnect = false;
      api('pc-power/awake', {}).catch(() => {});
    }
  } catch (error) {
    if (requestEpoch === epoch && error.status === 403) {
      reconnectSuppressed = true;
      stopReconnectSupervisor();
      setConnection('offline', 'Access denied. Check the PC address and HTTPS settings.');
    } else if (requestEpoch === epoch && connection !== 'offline') {
      setConnection('offline', error.message + ' Reconnect to try again.');
    }
  } finally { loading = false; idle(); }
}
$('pair').onsubmit = async event => {
  event.preventDefault(); if (pairing || loading || loggingOut) return;
  pairing = true; updateControls(); let success = false;
  try {
    const first = await api('pair', { code: $('code').value }); $('code').value = '';
    if (first.pending) {
      $('status').textContent = 'Waiting for approval on your PC…';
      let result = first;
      for (let i = 0; i < 80 && result.pending; i++) {
        await new Promise(resolve => setTimeout(resolve, 1500));
        try { result = await api('pair/poll', { id: first.id }); }
        catch (error) { throw /\(40[34]\)/.test(error.message) ? Error('The PC did not approve this connection, or the request expired.') : error; }
      }
      if (result.pending) throw Error('No approval on the PC. Try again.');
    }
    success = true;
  }
  catch (error) { report(error); }
  finally { pairing = false; updateControls(); }
  if (success) {
    checkingSession = true;
    reconnectSuppressed = false;
    await load();
  }
};
$('refresh').onclick = () => { if (!$('refresh').disabled) load(); };
$('retry-connection').onclick = () => {
  reconnectSuppressed = false;
  reconnectAttempt = 0;
  stopReconnectSupervisor();
  load();
};
const stopReconnectBtn = $('stop-reconnect');
if (stopReconnectBtn) {
  stopReconnectBtn.onclick = () => {
    reconnectSuppressed = true;
    stopReconnectSupervisor();
    if (connection === 'offline') {
      $('status').textContent = 'Automatic reconnect paused. Tap Reconnect when ready.';
    }
  };
}
$('logout').onclick = async () => {
  if ($('logout').disabled) return;
  if (window.powerUI?.pending && !confirm('A PC power task is still scheduled. Disconnecting leaves it running. Continue?')) return;
  loggingOut = true;
  invalidateSession('Disconnecting…');
  try { await api('logout', {}); setConnection('unpaired', 'Disconnected. Enter your PC pairing code to connect.'); }
  catch (error) { report(error); }
  finally { loggingOut = false; updateControls(); }
};
for (const state of powerActionIds) {
  const button = $(state);
  if (!button) continue;
  button.onclick = async () => {
    if (button.disabled || powerBusy) return;
    if (state === 'off' && !confirm('Turn off all PC displays? The PC must stay awake for phone access.')) return;
    const requestEpoch = epoch; powerBusy = true; updateControls();
    const pendingText = state === 'off' ? 'Requesting displays off…'
      : state === 'blank' ? 'Blanking displays (keeping monitors awake)…'
      : state === 'redetect' ? 'Re-detecting displays and requesting wake…'
      : 'Requesting wake…';
    $('power-status').textContent = pendingText;
    try {
      const payload = state === 'blank' ? { state, dimBrightness: true } : { state };
      const result = await api('displays/power', payload);
      if (requestEpoch === epoch) {
        if (state === 'blank') {
          displayBlanked = result.blanked !== false;
          $('power-status').textContent = result.warning || 'Displays are blanked (monitor kept awake). Tap Wake displays or move the PC mouse to restore.';
        } else {
          displayBlanked = false;
          $('power-status').textContent = state === 'redetect'
            ? 'Display re-detect and wake sent. Visible display state is unconfirmed.'
            : 'Request sent. Visible display state is unconfirmed.';
        }
      }
    } catch (error) { if (requestEpoch === epoch) $('power-status').textContent = error.message; }
    finally { powerBusy = false; idle(); }
  };
}
const sleepShortcutBtn = $('sleep-wake-shortcut');
if (sleepShortcutBtn) {
  sleepShortcutBtn.onclick = () => {
    const url = buildShortcutUrl(readLocal('monitor-wol-shortcut'));
    if (!url) return;
    startWakeWait();
    if (window.location) window.location.href = url;
  };
}
const sleepCopyMacBtn = $('sleep-copy-mac');
if (sleepCopyMacBtn) {
  sleepCopyMacBtn.onclick = async () => {
    const profile = readCachedWol();
    if (!profile) return;
    try {
      await navigator.clipboard?.writeText(profile.mac);
      const note = $('sleep-recovery-note');
      if (note) note.textContent = 'Copied MAC ' + profile.mac + '. Paste it into your Wake-on-LAN app on home Wi-Fi.';
    } catch {
      const note = $('sleep-recovery-note');
      if (note) note.textContent = 'MAC: ' + profile.mac + ' (copy manually).';
    }
    startWakeWait();
  };
}
const sleepWaitCancelBtn = $('sleep-wait-cancel');
if (sleepWaitCancelBtn) {
  sleepWaitCancelBtn.onclick = () => {
    sendAwakeAfterReconnect = false;
    stopWakeWait();
    updateSleepRecovery();
  };
}
function resume() {
  if (document.hidden || reconnectSuppressed || (!paired && !checkingSession)) {
    return;
  }
  stopReconnectSupervisor();
  resumePending = false; load();
}
document.addEventListener('visibilitychange', resume);
window.addEventListener('pageshow', event => { if (event.persisted) resume(); });
window.addEventListener('online', resume);
window.addEventListener('offline', () => {
  epoch++; resumePending = false; stopCards();
  for (const controller of activeRequests) controller.abort();
  if (powerBusy) $('power-status').textContent = 'Connection lost. The request may have reached the PC; visible state is unconfirmed.';
  setConnection('offline', 'Wi-Fi appears offline. Reconnect when your PC is reachable.');
});
window.monitorApp = {
  api, report, updateControls, sanitizeShortcutName, buildShortcutUrl,
  get connected() { return paired && connection === 'connected'; },
  get reconnectAttempt() { return reconnectAttempt; }
};
load();
