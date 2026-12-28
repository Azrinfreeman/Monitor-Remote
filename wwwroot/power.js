// The browser displays PC-owned deadlines. It never dispatches a power action on a timer.
(() => {
  const $ = id => document.getElementById(id);
  const labels = { shutdown: 'Shut down', restart: 'Restart', sleep: 'Sleep' };
  const actionNames = { shutdown: 'shutdown', restart: 'restart', sleep: 'sleep' };
  let snapshot = null, selected = false, busy = false, loading = false, foregroundLoad = false, epoch = 0, serverOffset = 0, uncertain = false, fresh = false, operationError = null, mutation = 0, refreshQueued = false;
  const terminal = { cancelled: 'Cancelled.', missed: 'The scheduled time was missed. Create a new task.', requested: 'Request accepted by Windows. The resulting PC state is unconfirmed.', unconfirmed: 'The power outcome is unconfirmed. It will not be retried.', failed: 'The power request failed.' };
  const storageKey = 'monitor-pc-power-request';
  const wolCacheKey = 'monitor-wol-profile';
  const wolShortcutKey = 'monitor-wol-shortcut';
  let wolProfile = null, wolLoading = false;
  const storedRequest = () => { try { return sessionStorage.getItem(storageKey); } catch { return null; } };
  const saveRequest = value => { try { if (value) sessionStorage.setItem(storageKey, value); else sessionStorage.removeItem(storageKey); } catch { /* Reconciliation still works for this tab's current task. */ } };
  const readLocal = key => { try { return window.localStorage?.getItem(key) || null; } catch { return null; } };
  const saveLocal = (key, value) => { try { if (value) window.localStorage?.setItem(key, value); else window.localStorage?.removeItem(key); } catch { /* Private browsing may disable storage. */ } };
  function cleanShortcutName(name) {
    if (typeof window.monitorApp.sanitizeShortcutName === 'function') return window.monitorApp.sanitizeShortcutName(name);
    if (typeof name !== 'string') return null;
    const cleaned = name.replace(/[\u0000-\u001F\u007F]/g, '').trim();
    if (!cleaned || cleaned.length > 80) return null;
    if (/^[a-z][a-z0-9+.-]*:/i.test(cleaned)) return null;
    return cleaned;
  }
  function shortcutUrl(name) {
    if (typeof window.monitorApp.buildShortcutUrl === 'function') return window.monitorApp.buildShortcutUrl(name);
    const safe = cleanShortcutName(name);
    return safe ? 'shortcuts://run-shortcut?name=' + encodeURIComponent(safe) : null;
  }
  const active = () => snapshot?.current;
  function statusText(id, text) { if ($(id).textContent !== text) $(id).textContent = text; }
  function renderWol() {
    if (!$('wol-summary')) return;
    if (wolProfile?.primary) {
      const primary = wolProfile.primary;
      const modeLabel = wolProfile.simulated ? ' · Demo profile' : '';
      statusText('wol-summary', wolProfile.pcName + ' · ' + primary.name + ' (' + primary.type + ') · MAC ' + primary.mac + ' · Broadcast ' + primary.broadcast + ' · UDP ' + primary.port + modeLabel);
      if (Array.isArray(wolProfile.checks)) {
        const lines = [];
        for (const item of wolProfile.checks) {
          const prefix = item.status === 'ready' ? 'Ready: ' : item.status === 'warning' ? 'Note: ' : item.status === 'action' ? 'Action: ' : 'Unknown: ';
          lines.push(prefix + item.label + ' — ' + item.detail);
        }
        statusText('wol-checks', lines.join('\n'));
      }
      if ($('wol-copy-mac')) $('wol-copy-mac').disabled = false;
      if ($('wol-copy-broadcast')) $('wol-copy-broadcast').disabled = false;
    } else {
      const cachedRaw = readLocal(wolCacheKey);
      let cached = null;
      if (cachedRaw) { try { cached = JSON.parse(cachedRaw); } catch { cached = null; } }
      if (cached?.mac) {
        statusText('wol-summary', (cached.pcName || 'PC') + ' (cached) · MAC ' + cached.mac + ' · Broadcast ' + (cached.broadcast || 'subnet') + ' · UDP ' + (cached.port || 9));
        if ($('wol-copy-mac')) $('wol-copy-mac').disabled = false;
        if ($('wol-copy-broadcast')) $('wol-copy-broadcast').disabled = !cached.broadcast;
      } else {
        if ($('wol-copy-mac')) $('wol-copy-mac').disabled = true;
        if ($('wol-copy-broadcast')) $('wol-copy-broadcast').disabled = true;
      }
    }
    const savedName = cleanShortcutName(readLocal(wolShortcutKey));
    if ($('wol-shortcut-launch')) $('wol-shortcut-launch').hidden = !savedName;
    if ($('wol-shortcut-name') && !$('wol-shortcut-name').value && savedName) $('wol-shortcut-name').value = savedName;
  }
  async function loadWol() {
    if (!window.monitorApp.connected || wolLoading || !$('wol-summary')) return;
    wolLoading = true;
    if ($('wol-refresh')) $('wol-refresh').disabled = true;
    try {
      const result = await window.monitorApp.api('pc-power/wol');
      wolProfile = result;
      if (result?.primary) {
        // Cache only non-secret Wake-on-LAN metadata; never store session tokens or pairing codes.
        saveLocal(wolCacheKey, JSON.stringify({
          pcName: result.pcName,
          adapterName: result.primary.name,
          adapterType: result.primary.type,
          mac: result.primary.mac,
          broadcast: result.primary.broadcast,
          port: result.primary.port,
          updatedAt: result.generatedAtUtc
        }));
      }
      renderWol();
    } catch (error) {
      statusText('wol-checks', error.message);
    } finally {
      wolLoading = false;
      if ($('wol-refresh')) $('wol-refresh').disabled = !window.monitorApp.connected;
    }
  }
  function controls() {
    const enabled = window.monitorApp.connected && fresh && !busy && !uncertain && !!snapshot?.available && snapshot.allowPower && !active();
    $('pc-power-submit').disabled = !enabled || ($('pc-power-action').value === 'sleep' && !snapshot?.sleepSupported);
    for (const id of ['pc-power-action', 'pc-power-mode', 'pc-power-hours', 'pc-power-minutes', 'pc-power-at']) $(id).disabled = busy || !!active();
    $('pc-power-cancel').disabled = !window.monitorApp.connected || busy || !active() || !['pending', 'paused'].includes(active().state);
    $('pc-power-refresh').disabled = !window.monitorApp.connected || foregroundLoad || busy;
    $('pc-power-dismiss').hidden = !uncertain;
    if ($('wol-refresh')) $('wol-refresh').disabled = !window.monitorApp.connected || wolLoading;
  }
  function timing() {
    const mode = $('pc-power-mode').value;
    $('pc-power-delay').hidden = mode !== 'delay'; $('pc-power-date').hidden = mode !== 'at';
    $('pc-power-timing').textContent = mode === 'now' ? 'Starts a 10-second countdown with time to cancel.' : mode === 'delay' ? 'From 1 minute to 365 days. The timer starts when the PC accepts it.' : 'Uses the PC time zone, even if your phone is in a different zone.';
    $('pc-power-submit').textContent = mode === 'now' ? labels[$('pc-power-action').value] + ' PC…' : 'Schedule ' + actionNames[$('pc-power-action').value] + '…';
    controls();
  }
  function countdown() {
    const task = active(); if (!task) return;
    const seconds = Math.max(0, Math.ceil((Date.parse(task.dueAtUtc) - Date.now() - serverOffset) / 1000));
    const days = Math.floor(seconds / 86400), hours = Math.floor(seconds % 86400 / 3600), minutes = Math.floor(seconds % 3600 / 60);
    $('pc-power-countdown').textContent = task.state === 'paused' ? 'Paused' : task.state === 'dispatching' || seconds === 0 ? 'Requesting…' : (days ? days + 'd ' : '') + [hours, minutes, seconds % 60].map(n => String(n).padStart(2, '0')).join(':');
    const message = task.state === 'paused' ? 'Paused after server restart. Resume it in the PC app, or cancel.' : task.state === 'dispatching' ? 'Sent for execution. Cancellation is no longer available.' : seconds <= 10 ? 'Power action is due shortly. Cancel now to stop it.' : 'Scheduled on the PC. This task continues when your phone disconnects.';
    if ($('pc-power-task-state').textContent !== message) $('pc-power-task-state').textContent = message;
  }
  function render() {
    if (!snapshot) { controls(); return; }
    statusText('pc-power-note', snapshot.error || (snapshot.allowPower ? 'Connected to ' + snapshot.pcName + (snapshot.simulated ? ' · Simulation' : '') : 'Enable PC shutdown, restart and sleep in the PC app.'));
    $('pc-power-zone').textContent = 'Date and time on the PC · ' + snapshot.timeZoneName;
    const sleepOption = $('pc-power-action').querySelector('option[value="sleep"]'); if (sleepOption) sleepOption.disabled = !snapshot.sleepSupported;
    const task = active(); $('pc-power-task').hidden = !task;
    if (task) {
      $('pc-power-task-title').textContent = labels[task.action] + ' ' + snapshot.pcName;
      // The server supplies the deadline's offset, which may differ from today's due to DST.
      const pcDate = (task.dueAtLocal || task.dueAtUtc).slice(0,16).replace('T', ' ');
      $('pc-power-due').textContent = pcDate + ' · ' + snapshot.timeZoneName + ' (phone: ' + new Date(task.dueAtUtc).toLocaleString() + ')';
      countdown();
    } else if (!uncertain && !operationError && snapshot.history?.length) {
      const last = snapshot.history[0]; statusText('pc-power-result', (last.simulated ? 'Simulated: ' : '') + (last.error || terminal[last.state] || last.state));
    }
    controls();
  }
  async function load(background = false) {
    if (!window.monitorApp.connected || busy) return;
    // A manual or recovery refresh during a read runs as soon as that read settles.
    if (loading) { if (!background) { refreshQueued = foregroundLoad = true; controls(); } return; }
    const version = epoch, revision = mutation; loading = true; foregroundLoad = !background; controls();
    // A read started before a submit or cancel describes the PC as it was.
    const stale = () => version !== epoch || revision !== mutation;
    try {
      const result = await window.monitorApp.api('pc-power'); if (stale()) return;
      snapshot = result; fresh = true; serverOffset = Date.parse(result.serverNowUtc) - Date.now();
      const requestId = storedRequest();
      if (requestId) {
        const match = [result.current, ...result.history].find(t => t?.requestId === requestId);
        if (match) { uncertain = false; operationError = null; saveRequest(null); }
        else { uncertain = true; $('pc-power-result').textContent = 'No matching task is visible yet. Refresh and check the PC; this request will not be resent.'; }
      }
      render();
      if (selected && !wolProfile && !wolLoading) loadWol();
    } catch (error) { if (!stale()) $('pc-power-note').textContent = error.message; }
    finally {
      const again = refreshQueued || stale();
      loading = foregroundLoad = refreshQueued = false; controls();
      // While a mutation is running, load() returns and the mutation's own read covers this.
      if (again) load();
    }
  }
  function newId() {
    if (window.crypto?.randomUUID) return window.crypto.randomUUID();
    const bytes = new Uint8Array(16); window.crypto.getRandomValues(bytes); bytes[6] = bytes[6] & 15 | 64; bytes[8] = bytes[8] & 63 | 128;
    const hex = [...bytes].map(b => b.toString(16).padStart(2, '0')).join(''); return [hex.slice(0,8),hex.slice(8,12),hex.slice(12,16),hex.slice(16,20),hex.slice(20)].join('-');
  }
  $('pc-power-form').addEventListener('submit', async event => {
    event.preventDefault(); if ($('pc-power-submit').disabled) return;
    const action = $('pc-power-action').value, mode = $('pc-power-mode').value;
    const request = { requestId: newId(), action, mode };
    let when = 'after a 10-second countdown';
    if (mode === 'delay') {
      const hours = Number($('pc-power-hours').value), minutes = Number($('pc-power-minutes').value);
      if (!Number.isInteger(hours) || hours < 0 || !Number.isInteger(minutes) || minutes < 0 || minutes > 59 || hours * 3600 + minutes * 60 < 60 || hours * 3600 + minutes * 60 > 31536000) { $('pc-power-result').textContent = 'Choose a timer from 1 minute to 365 days.'; return; }
      request.delaySeconds = hours * 3600 + minutes * 60; when = 'in ' + hours + ' hours and ' + minutes + ' minutes';
    } else if (mode === 'at') {
      request.localDateTime = $('pc-power-at').value; request.timeZoneId = snapshot.timeZoneId;
      if (!request.localDateTime) { $('pc-power-result').textContent = 'Choose a PC date and time.'; return; }
      when = 'at ' + request.localDateTime.replace('T', ' ') + ' (' + snapshot.timeZoneName + ')';
    }
    if (!confirm(labels[action] + ' ' + snapshot.pcName + ' ' + when + '?\n\nKeep Monitor Remote running. Phone access will end. Unsaved work may block shutdown or restart.')) return;
    const version = epoch; mutation++; busy = true; operationError = null; saveRequest(request.requestId); controls();
    try {
      const result = await window.monitorApp.api('pc-power/tasks', request); if (version !== epoch) return;
      snapshot.current = result.task; serverOffset = Date.parse(result.serverNowUtc) - Date.now(); uncertain = false; saveRequest(null);
      $('pc-power-result').textContent = 'Task saved on the PC.'; render();
      $('pc-power-task').scrollIntoView?.({block:'nearest'});
    } catch (error) {
      if (error.status && storedRequest() === request.requestId) saveRequest(null);
      if (version !== epoch) return;
      if (error.status) { saveRequest(null); uncertain = false; } else uncertain = true;
      operationError = error.message; $('pc-power-result').textContent = operationError;
    } finally { busy = false; controls(); if (version === epoch) await load(); }
  });
  $('pc-power-cancel').onclick = async () => {
    const task = active(); if (!task || $('pc-power-cancel').disabled) return;
    const version = epoch; mutation++; busy = true; operationError = null; controls();
    try {
      await window.monitorApp.api('pc-power/tasks/' + task.id + '/cancel', { revision: task.revision });
      if (version === epoch) { snapshot.current = null; $('pc-power-task').hidden = true; $('pc-power-result').textContent = 'Power task cancelled.'; }
    } catch (error) { if (version === epoch) { operationError = error.message; $('pc-power-result').textContent = operationError; } }
    finally { busy = false; controls(); if (version === epoch) await load(); }
  };
  $('pc-power-refresh').onclick = () => load();
  $('pc-power-dismiss').onclick = () => {
    if (!confirm('Have you checked the PC and refreshed its power status? The previous request may have reached Windows. Dismissing this notice does not cancel it.')) return;
    saveRequest(null); uncertain = false; operationError = null; $('pc-power-result').textContent = 'Notice dismissed. No request was resent.'; controls();
  };
  if ($('wol-refresh')) $('wol-refresh').onclick = () => loadWol();
  if ($('wol-copy-mac')) {
    $('wol-copy-mac').onclick = async () => {
      const value = wolProfile?.primary?.mac || (() => { try { return JSON.parse(readLocal(wolCacheKey) || 'null')?.mac; } catch { return null; } })();
      if (!value) return;
      try { await navigator.clipboard?.writeText(value); statusText('wol-note', 'Copied MAC ' + value + '.'); }
      catch { statusText('wol-note', 'MAC: ' + value + ' (copy manually).'); }
    };
  }
  if ($('wol-copy-broadcast')) {
    $('wol-copy-broadcast').onclick = async () => {
      const value = wolProfile?.primary?.broadcast || (() => { try { return JSON.parse(readLocal(wolCacheKey) || 'null')?.broadcast; } catch { return null; } })();
      if (!value) return;
      try { await navigator.clipboard?.writeText(value); statusText('wol-note', 'Copied broadcast ' + value + ' (UDP port 9).'); }
      catch { statusText('wol-note', 'Broadcast: ' + value + ' (UDP port 9).'); }
    };
  }
  if ($('wol-shortcut-save')) {
    $('wol-shortcut-save').onclick = () => {
      const raw = $('wol-shortcut-name')?.value || '';
      if (!raw.trim()) {
        saveLocal(wolShortcutKey, null);
        statusText('wol-note', 'Shortcut name cleared.');
        renderWol();
        return;
      }
      const safe = cleanShortcutName(raw);
      if (!safe) {
        statusText('wol-note', 'Enter a plain Shortcut name (no URL scheme, up to 80 characters).');
        return;
      }
      saveLocal(wolShortcutKey, safe);
      if ($('wol-shortcut-name')) $('wol-shortcut-name').value = safe;
      statusText('wol-note', 'Saved Shortcut "' + safe + '". It will appear when your PC is asleep or unreachable.');
      renderWol();
    };
  }
  if ($('wol-shortcut-launch')) {
    $('wol-shortcut-launch').onclick = () => {
      const target = shortcutUrl(readLocal(wolShortcutKey));
      if (!target) return;
      if (window.location) window.location.href = target;
    };
  }
  $('pc-power-mode').onchange = $('pc-power-action').onchange = timing;
  window.powerUI = {
    tab(value) { selected = value; if (value) load(); },
    connection(state) { epoch++; fresh = false; if (state !== 'connected') { controls(); } else load(); },
    health() { if (!snapshot) load(); },
    get pending() { return !!active() || uncertain; }
  };
  document.addEventListener('visibilitychange', () => { if (!document.hidden) load(); });
  setInterval(() => { if (selected && !document.hidden) load(true); }, 2000);
  setInterval(() => { if (selected && !document.hidden) countdown(); }, 1000);
  renderWol();
  timing();
})();
