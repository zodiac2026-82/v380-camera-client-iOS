(() => {
  const cfg = JSON.parse(document.getElementById('cameraConfig').textContent);
  const $ = id => document.getElementById(id);

  document.title = cfg.name;
  $('camName').textContent = cfg.name;
  $('infoName').textContent = cfg.name;
  $('infoHost').textContent = cfg.remote ? 'V380 relay · device ID' : cfg.host + ' · port ' + cfg.webPort;
  $('infoDevice').textContent = cfg.deviceId;
  $('infoQuality').textContent = cfg.quality === 'hd' ? 'Higher resolution' : 'Lower resolution';
  $('homeLink').href = cfg.homeUrl;
  if (!cfg.hasPtz) $('ptzBtn').disabled = true;

  /* ---------- capability list ---------- */
  const caps = cfg.capabilities || {};
  const capStates = {
    verified: ['Tested', 'ok'],
    decoded: ['Tested', 'ok'],
    supported: ['Available', 'ok'],
    unverified: ['Not confirmed', 'warn'],
    unknown: ['Not confirmed', 'warn'],
    notImplemented: ['Not available', 'bad'],
    unsupported: ['Not available', 'bad']
  };
  const capRows = [
    ['Live view', cfg.remote ? 'unverified' : 'verified'],
    ['Sound (listen)', caps.audioListen],
    ['Light', caps.light],
    ['Pan and tilt', caps.ptz],
    ['SD-card recordings', caps.sdPlayback],
    ['Motion alarm settings', caps.alarmSettings],
    ['Alarm sensitivity levels', caps.sensitivity]
  ];
  for (const [label, value] of capRows) {
    const state = capStates[value] || ['Unknown', 'warn'];
    const row = document.createElement('div');
    row.className = 'cap';
    const name = document.createElement('span');
    name.textContent = label;
    const chip = document.createElement('span');
    chip.className = 'cap-state ' + state[1];
    chip.textContent = state[0];
    row.append(name, chip);
    $('capList').append(row);
  }
  $('capNote').textContent = 'Tested means the feature was confirmed on this camera. Not confirmed means it may still work, but it has not been checked on this model.';

  const toastEl = $('toast');
  let toastTimer = 0;
  function toast(message) {
    toastEl.textContent = message;
    toastEl.classList.add('show');
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => toastEl.classList.remove('show'), 2600);
  }

  async function post(path) {
    const res = await fetch(path, { method: 'POST', signal: AbortSignal.timeout(15000) });
    if (!res.ok) throw new Error('Camera did not accept the command (' + res.status + ')');
    return res;
  }

  /* ---------- tabs ---------- */
  const tabs = ['live', 'recordings', 'alarm', 'info'];
  function selectTab(name) {
    for (const t of tabs) {
      const button = $('tab-' + t);
      const panel = $('panel-' + t);
      const active = t === name;
      button.setAttribute('aria-selected', String(active));
      panel.classList.toggle('active', active);
      panel.hidden = !active;
    }
    if (name === 'recordings') nativePlayer?.pump();
    else nativePlayer?.suspend();
    if (name === 'recordings' && !clipList.dataset.loaded) loadClips();
    if (name === 'alarm' && !alarmBody.dataset.loaded) loadAlarm();
  }
  for (const t of tabs) $('tab-' + t).addEventListener('click', () => selectTab(t));

  /* ---------- live view ---------- */
  const frame = $('liveFrame');
  const overlay = $('stageOverlay');
  const clock = $('clock');
  const pill = $('statusPill');
  let liveTimer = 0;
  let liveFailures = 0;
  let connectionHint = '';
  let pendingStatus = 'connecting';
  let report = '';

  async function refreshFrame() {
    if (document.hidden) { liveTimer = setTimeout(refreshFrame, 800); return; }
    try {
      const res = await fetch('/snapshot?t=' + Date.now(), { cache: 'no-store', signal: AbortSignal.timeout(6000) });
      if (!res.ok) throw new Error('snapshot ' + res.status);
      const blob = await res.blob();
      const url = URL.createObjectURL(blob);
      const img = new Image();
      await new Promise((resolve, reject) => { img.onload = resolve; img.onerror = reject; img.src = url; });
      const previous = frame.src;
      frame.src = url;
      frame.style.visibility = 'visible';
      $('liveBadge').hidden = false;
      if (previous.startsWith('blob:')) URL.revokeObjectURL(previous);
      overlay.classList.add('hidden');
      clock.textContent = new Date().toLocaleTimeString();
      liveFailures = 0;
      setStatus('live', 'ok');
    } catch (error) {
      liveFailures++;
      overlay.classList.remove('hidden');
      overlay.textContent = connectionHint || (liveFailures > 2 ? 'Camera reconnecting — retrying automatically' : 'Connecting to camera…');
      $('liveBadge').hidden = true;
      frame.style.visibility = 'hidden';
      setStatus(pendingStatus, 'warn');
    }
    liveTimer = setTimeout(refreshFrame, 260);
  }
  refreshFrame();

  function setStatus(state, level) {
    pill.textContent = state;
    pill.className = 'pill ' + level;
    $('infoStatus').textContent = state;
  }

  $('reloadBtn').addEventListener('click', () => { liveFailures = 0; location.reload(); });
  document.addEventListener('visibilitychange', () => { if (!document.hidden) { clearTimeout(liveTimer); refreshFrame(); } });

  /* ---------- sound ---------- */
  const audio = $('audio');
  const soundButtons = [$('soundBtn'), $('soundBtn2')];
  function renderSound() {
    const playing = !audio.paused;
    $('soundBtn').setAttribute('aria-pressed', String(playing));
    $('soundBtn2').textContent = playing ? 'Stop' : 'Play';
  }
  function stopLiveSound() {
    if (!audio.hasAttribute('src')) return;
    // Drop the source so the transcoder stops instead of buffering forever.
    audio.pause();
    audio.removeAttribute('src');
    audio.load();
    renderSound();
  }
  async function toggleSound() {
    if (!audio.paused) return stopLiveSound();
    nativePlayer?.suspend();
    // WAV keeps the desktop and app builds on one code path; the app expands
    // the camera's A-law into PCM instead of running ffmpeg.
    audio.src = '/audio.wav?t=' + Date.now();
    try { await audio.play(); renderSound(); } catch (error) { toast('The browser blocked audio playback'); }
  }
  soundButtons.forEach(b => b.addEventListener('click', toggleSound));
  audio.addEventListener('play', renderSound);
  audio.addEventListener('pause', renderSound);
  audio.addEventListener('error', () => toast('Audio is not available right now'));

  /* ---------- light ---------- */
  const lightSheet = $('lightSheet');
  if (caps.light === 'unsupported') {
    $('lightBtn').disabled = true;
    $('lightBtn2').disabled = true;
    $('lightHint').textContent = 'Not available on this model';
  }
  function openLight() { lightSheet.showModal(); }
  $('lightBtn').addEventListener('click', openLight);
  $('lightBtn2').addEventListener('click', openLight);
  $('lightClose').addEventListener('click', () => lightSheet.close());
  lightSheet.addEventListener('click', event => { if (event.target === lightSheet) lightSheet.close(); });
  $('lightChoices').querySelectorAll('[data-light]').forEach(button => {
    button.addEventListener('click', async () => {
      const state = button.dataset.light;
      try {
        await post('/api/light/' + state);
        $('lightHint').textContent = 'Last command: ' + (state === 'auto' ? 'automatic' : state);
        lightSheet.close();
        toast('Light: ' + state);
      } catch (error) { toast(error.message); }
    });
  });

  /* ---------- PTZ ---------- */
  const ptzSheet = $('ptzSheet');
  $('ptzBtn').addEventListener('click', () => ptzSheet.showModal());
  $('ptzClose').addEventListener('click', () => ptzSheet.close());
  ptzSheet.addEventListener('click', event => { if (event.target === ptzSheet) ptzSheet.close(); });
  ptzSheet.querySelectorAll('[data-ptz]').forEach(button => {
    button.addEventListener('click', async () => {
      try { await post('/api/ptz/' + button.dataset.ptz); } catch (error) { toast(error.message); }
    });
  });

  /* ---------- snapshot ---------- */
  $('snapBtn').addEventListener('click', async () => {
    try {
      const res = await fetch('/snapshot?t=' + Date.now(), { cache: 'no-store', signal: AbortSignal.timeout(8000) });
      if (!res.ok) throw new Error('Snapshot unavailable');
      const blob = await res.blob();
      const name = cfg.id + '-' + new Date().toISOString().replace(/[:.]/g, '-') + '.jpg';
      if (window.AndroidCameras && window.AndroidCameras.savePhoto) {
        // A WebView cannot download a blob: URL, so the bytes go to the app.
        const dataUrl = await new Promise((resolve, reject) => {
          const reader = new FileReader();
          reader.onload = () => resolve(reader.result);
          reader.onerror = () => reject(new Error('Could not read the photo'));
          reader.readAsDataURL(blob);
        });
        window.AndroidCameras.savePhoto(dataUrl, name);
        toast('Photo saved');
        return;
      }
      const url = URL.createObjectURL(blob);
      const link = document.createElement('a');
      link.href = url;
      link.download = name;
      document.body.append(link);
      link.click();
      link.remove();
      setTimeout(() => URL.revokeObjectURL(url), 4000);
      toast('Photo saved');
    } catch (error) { toast(error.message); }
  });

  /* ---------- fullscreen ---------- */
  $('fullBtn').addEventListener('click', async () => {
    const stage = $('stage');
    try {
      if (document.fullscreenElement) await document.exitFullscreen();
      else {
        await stage.requestFullscreen({ navigationUI: 'hide' });
        // Phones can rotate the view; desktop browsers reject this quietly.
        if (screen.orientation && screen.orientation.lock) {
          screen.orientation.lock('landscape').catch(() => {});
        }
      }
    } catch (error) { toast('Full screen is not available'); }
  });

  document.addEventListener('fullscreenchange', () => {
    if (!document.fullscreenElement && screen.orientation && screen.orientation.unlock) {
      try { screen.orientation.unlock(); } catch (error) {}
    }
  });

  $('stageExit').addEventListener('click', () => {
    if (document.fullscreenElement) document.exitFullscreen().catch(() => {});
  });

  /* ---------- recordings ---------- */
  const clipDate = $('clipDate');
  const clipList = $('clipList');
  const clipStatus = $('clipStatus');
  const player = $('player');
  const video = $('clipVideo');
  const playerSave = $('playerSave');
  const nativePlayer = cfg.framePlayback ? createRecordingPlayer(stopLiveSound) : null;
  let playingTile = null;

  function dateInput(date) {
    return [date.getFullYear(), date.getMonth() + 1, date.getDate()]
      .map(n => String(n).padStart(2, '0')).join('-');
  }
  clipDate.value = dateInput(new Date());

  function clipUrl(clip, download) {
    const query = new URLSearchParams({ id: clip.Id, start: clip.StartRaw, duration: clip.DurationSeconds });
    if (download) query.set('download', '1');
    return '/api/clip?' + query.toString();
  }

  function timeOfDay(iso, seconds) {
    return seconds ? iso.slice(11, 19) : iso.slice(11, 16);
  }

  function shortDuration(total) {
    const s = Math.max(0, Math.round(total));
    return String(Math.floor(s / 60)).padStart(2, '0') + "'" + String(s % 60).padStart(2, '0') + '"';
  }

  function hourLabel(hour) {
    const pad = n => String(n).padStart(2, '0');
    return pad(hour) + ':00–' + pad((hour + 1) % 24) + ':00';
  }

  function stopPlayback() {
    nativePlayer?.close();
    video.pause();
    video.removeAttribute('src');
    video.load();
    player.hidden = true;
    if (playingTile) playingTile.classList.remove('active');
    playingTile = null;
  }

  function playClip(clip, tile) {
    if (playingTile) playingTile.classList.remove('active');
    playingTile = tile || null;
    if (tile) tile.classList.add('active');
    player.hidden = false;
    $('playerTitle').textContent = timeOfDay(clip.StartLocal, true) + ' · ' + shortDuration(clip.DurationSeconds);
    playerSave.href = clipUrl(clip, true);
    playerSave.setAttribute('download', cfg.id + '-' + clip.StartLocal.replace(/[:.]/g, '-') + '.mp4');
    video.removeAttribute('src');
    video.load();
    player.scrollIntoView({ behavior: 'smooth', block: 'center' });
    if (nativePlayer) {
      nativePlayer.open(tile);
      return;
    }
    video.src = clipUrl(clip, false);
    video.play().catch(() => {});
  }

  $('closePlayer').addEventListener('click', stopPlayback);

  // TFV2 reports the recording trigger, without a person classification.
  const triggers = new Map([
    [1, ['Normal', 'M12 3a9 9 0 1 0 0 18 9 9 0 1 0 0-18M12 7v5l4 2']],
    [2, ['Motion', 'M2 7h6M2 12h4M2 17h6M15 5l7 7-7 7M9 5l7 7-7 7']],
    [3, ['Alarm', 'M4 20h16M6 17v-5a6 6 0 0 1 12 0v5zM12 1v2M3 4l2 2M21 4l-2 2']]
  ]);
  function triggerName(type) {
    return triggers.get(type)?.[0] || 'Type ' + type;
  }
  function eventBadge(type) {
    const badge = document.createElement('span');
    badge.className = 'event-badge ' + (type === 3 ? 'alarm' : triggers.has(type) ? 'blue' : '');
    badge.setAttribute('aria-hidden', 'true');
    const path = triggers.get(type)?.[1];
    if (path) badge.innerHTML = `<svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.3" stroke-linecap="round" stroke-linejoin="round"><path d="${path}"/></svg>`;
    else badge.textContent = '?';
    return badge;
  }

  function tile(clip) {
    const cell = document.createElement('div');
    cell.className = 'clip-cell';
    const button = document.createElement('button');
    button.type = 'button';
    button.className = 'clip-tile';
    button.setAttribute('aria-label', 'Play clip from ' + timeOfDay(clip.StartLocal, true));
    const duration = document.createElement('span');
    duration.className = 'dur';
    duration.textContent = shortDuration(clip.DurationSeconds);
    const glyph = document.createElement('span');
    glyph.className = 'glyph';
    glyph.textContent = '\u25B6\uFE0E';
    button.append(glyph, duration);
    if (Number.isInteger(clip.EventType)) {
      button.append(eventBadge(clip.EventType));
      button.setAttribute('aria-label', button.getAttribute('aria-label') + ', ' + triggerName(clip.EventType));
    }
    nativePlayer?.add(button, clip);
    button.addEventListener('click', () => playClip(clip, button));
    const time = document.createElement('span');
    time.className = 'time';
    time.textContent = timeOfDay(clip.StartLocal, false);
    cell.append(button, time);
    return cell;
  }

  async function loadClips() {
    clipList.dataset.loaded = '1';
    stopPlayback();
    nativePlayer?.clear();
    clipList.replaceChildren();
    $('eventLegend').replaceChildren();
    clipStatus.textContent = 'Searching the camera card…';
    try {
      const res = await fetch('/api/recordings?date=' + encodeURIComponent(clipDate.value), { signal: AbortSignal.timeout(40000) });
      const data = await res.json();
      if (!res.ok) throw new Error(data.detail || 'Search failed');
      const clips = (data.Recordings || []).slice().sort((a, b) => b.StartRaw - a.StartRaw);
      clipStatus.textContent = clips.length
        ? clips.length + (clips.length === 1 ? ' clip' : ' clips') + '. Times use the camera clock.'
        : 'No event clips on that date.';

      const counts = new Map();
      for (const { EventType: type } of clips)
        if (Number.isInteger(type)) counts.set(type, (counts.get(type) || 0) + 1);
      for (const [type, count] of [...counts].sort(([a], [b]) => a - b)) {
        const item = document.createElement('span');
        item.append(eventBadge(type), triggerName(type) + ' · ' + count);
        $('eventLegend').append(item);
      }
      const groups = new Map();
      for (const clip of clips) {
        const hour = Number(clip.StartLocal.slice(11, 13));
        if (!groups.has(hour)) groups.set(hour, []);
        groups.get(hour).push(clip);
      }
      for (const [hour, items] of groups) {
        const section = document.createElement('section');
        section.className = 'hour-group';
        const heading = document.createElement('h3');
        heading.textContent = hourLabel(hour);
        const tiles = document.createElement('div');
        tiles.className = 'clip-tiles';
        for (const clip of items) tiles.append(tile(clip));
        section.append(heading, tiles);
        clipList.append(section);
      }
    } catch (error) {
      clipList.dataset.loaded = '';
      clipStatus.textContent = 'Could not read the card: ' + error.message;
    }
  }

  // These are camera SD triggers. The vendor account event feed is separate.
  if (nativePlayer) {
    $('watchCard').hidden = false;
    const watch = $('watchEvents');
    const notice = $('eventNotice');
    const state = $('watchStatus');
    const recent = $('recentEvents');
    let timer, hide, pending, day, seen;
    const key = clip => clip.Id + '-' + clip.StartRaw;

    function openEvent(clip) {
      notice.hidden = true;
      stopPlayback();
      nativePlayer.clear();
      clipDate.value = clip.StartLocal.slice(0, 10);
      clipList.dataset.loaded = '1';
      $('eventLegend').replaceChildren();
      clipStatus.textContent = triggerName(clip.EventType) + ' · Reload to see all recordings.';
      const cell = tile(clip);
      clipList.replaceChildren(cell);
      selectTab('recordings');
      playClip(clip, cell.querySelector('button'));
    }

    async function checkEvents() {
      if (!watch.checked || document.hidden || pending) return;
      if (!$('panel-recordings').hidden) {
        state.textContent = 'Checks paused while browsing recordings.';
        return;
      }
      const today = dateInput(new Date());
      const job = pending = new AbortController();
      const deadline = setTimeout(() => job.abort(), 40000);
      try {
        const res = await fetch('/api/recordings?date=' + today, { signal: job.signal, cache: 'no-store' });
        if (!res.ok) throw new Error();
        const data = await res.json();
        if (pending !== job || document.hidden) return;
        const events = data.Recordings.filter(c => c.EventType === 2 || c.EventType === 3)
          .sort((a, b) => b.StartRaw - a.StartRaw);
        if (day !== today) {
          day = today;
          seen = new Set(events.map(key));
        }
        const fresh = events.filter(c => !seen.has(key(c)));
        for (const c of fresh) seen.add(key(c));
        recent.replaceChildren();
        for (const c of events.slice(0, 8)) {
          const button = document.createElement('button');
          button.className = 'btn';
          button.append(eventBadge(c.EventType), triggerName(c.EventType) + ' · ' + timeOfDay(c.StartLocal, true), ' ▶');
          button.onclick = () => openEvent(c);
          recent.append(button);
        }
        state.textContent = events.length + ' events today · Checked ' + new Date().toLocaleTimeString();
        if (fresh.length && $('panel-recordings').hidden) {
          const clip = fresh[0];
          notice.textContent = triggerName(clip.EventType) + ' · ' + timeOfDay(clip.StartLocal, true) + ' · View clip';
          notice.onclick = () => openEvent(clip);
          notice.hidden = false;
          clearTimeout(hide);
          hide = setTimeout(() => notice.hidden = true, 12000);
        }
      } catch {
        if (pending === job) state.textContent = 'SD check failed. Retrying in one minute.';
      } finally {
        clearTimeout(deadline);
        if (pending === job) pending = null;
      }
    }

    watch.onchange = () => {
      clearInterval(timer);
      pending?.abort();
      pending = null;
      notice.hidden = true;
      day = null;
      recent.replaceChildren();
      state.textContent = watch.checked ? 'Checking SD card…' : '';
      if (watch.checked) {
        checkEvents();
        timer = setInterval(checkEvents, 60000);
      }
    };
    document.addEventListener('visibilitychange', () => {
      if (!document.hidden) checkEvents();
      else { pending?.abort(); pending = null; notice.hidden = true; }
    });
  }

  function shiftDay(days) {
    const d = new Date(clipDate.value + 'T12:00:00');
    if (Number.isNaN(d.getTime())) return;
    d.setDate(d.getDate() + days);
    clipDate.value = dateInput(d);
    loadClips();
  }

  $('prevDay').addEventListener('click', () => shiftDay(-1));
  $('nextDay').addEventListener('click', () => shiftDay(1));
  $('findClips').addEventListener('click', loadClips);
  clipDate.addEventListener('change', loadClips);

  /* ---------- alarm ---------- */
  const alarmStatus = $('alarmStatus');
  const alarmBody = $('alarmBody');
  const alarmMotion = $('alarmMotion');
  const alarmGrid = $('alarmGrid');
  let alarmData = null;
  let originalCells = [];

  function windowText(data) {
    const pad = n => String(n).padStart(2, '0');
    const windows = [data.Window1, data.Window2, data.Window3]
      .filter(w => w && w.Enabled)
      .map(w => pad(w.StartHour) + ':' + pad(w.StartMinute) + '–' + pad(w.EndHour) + ':' + pad(w.EndMinute));
    return windows.length ? 'Scheduled ' + windows.join(' · ') : 'Alarm schedule: off';
  }

  function renderAlarm(data) {
    alarmData = data;
    alarmMotion.checked = !!data.MotionAlarmSwitch;
    $('alarmWindow').textContent = windowText(data);
    alarmGrid.style.gridTemplateColumns = 'repeat(' + data.Columns + ', 1fr)';
    alarmGrid.replaceChildren();
    data.Cells.forEach((value, index) => {
      const cell = document.createElement('button');
      cell.type = 'button';
      cell.className = value === 1 ? 'on' : '';
      cell.setAttribute('aria-label', 'Row ' + (Math.floor(index / data.Columns) + 1) + ', column ' + (index % data.Columns + 1));
      cell.setAttribute('aria-pressed', String(value === 1));
      cell.addEventListener('click', () => {
        const on = !cell.classList.contains('on');
        cell.classList.toggle('on', on);
        cell.setAttribute('aria-pressed', String(on));
      });
      alarmGrid.append(cell);
    });
    originalCells = data.Cells.slice();
    alarmBody.hidden = false;
    alarmBody.dataset.loaded = '1';
    alarmStatus.textContent = 'Settings read from the camera.';
  }

  async function loadAlarm() {
    alarmStatus.textContent = 'Reading settings from the camera…';
    alarmBody.hidden = true;
    try {
      const res = await fetch('/api/alarm', { signal: AbortSignal.timeout(30000) });
      const data = await res.json();
      if (!res.ok) throw new Error(data.detail || 'Camera unavailable');
      renderAlarm(data);
    } catch (error) {
      alarmBody.dataset.loaded = '';
      alarmStatus.textContent = 'This camera did not report motion alarm settings: ' + error.message;
    }
  }

  $('alarmReset').addEventListener('click', () => { if (alarmData) renderAlarm(alarmData); });

  $('alarmSave').addEventListener('click', async () => {
    const button = $('alarmSave');
    button.disabled = true;
    $('alarmResult').textContent = 'Saving…';
    try {
      const cells = [...alarmGrid.children].map(cell => cell.classList.contains('on') ? 1 : 0);
      const res = await fetch('/api/alarm', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ MotionAlarmSwitch: alarmMotion.checked, Cells: cells }),
        signal: AbortSignal.timeout(40000)
      });
      const data = await res.json().catch(() => null);
      if (!res.ok) throw new Error((data && data.detail) || ('Save failed (' + res.status + ')'));
      renderAlarm(data);
      $('alarmResult').textContent = 'Saved. Camera now reports motion alarm ' + (data.MotionAlarmSwitch ? 'on' : 'off') + '.';
    } catch (error) {
      $('alarmResult').textContent = 'Could not save: ' + error.message;
    } finally {
      button.disabled = false;
    }
  });

  /* ---------- health ---------- */
  function showDiagnostics(data) {
    const d = data.diagnostics;
    if (!d) return;
    $('diagnostics').hidden = false;
    if (data.activeQuality) $('infoQuality').textContent = data.activeQuality === 'hd'
      ? 'Higher resolution' : cfg.quality === 'hd' ? 'Standard (HD fallback)' : 'Standard';
    const stage = d.retrySeconds ? 'Retrying in ' + d.retrySeconds + ' s' : d.stage;
    const stats = 'Attempt ' + d.attempt + ' · ' + d.elapsedSeconds + ' s · ' + data.frames + ' frames this session';
    $('diagStage').textContent = stage;
    $('diagStats').textContent = stats;
    $('diagFailure').hidden = !d.lastFailure;
    $('diagFailure').textContent = d.lastFailure ? 'Last failure · ' + d.lastFailure : '';
    $('diagEvents').textContent = [...d.events].reverse().join('\n');
    connectionHint = (d.retrySeconds && d.lastFailure ? d.lastFailure + ' · ' : '') + stage + ' · See Info';
    // Deliberately omit the camera config, raw lastError and network addresses.
    pendingStatus = data.state === 'live'
      ? (data.videoFresh ? 'loading picture' : 'decoding')
      : data.state || 'connecting';
    report = ['V380 · ' + (cfg.remote ? 'Relay' : 'LAN'), stats, stage,
      $('diagFailure').textContent, nativePlayer?.report(), 'Events (local time)', ...d.events].filter(Boolean).join('\n');
  }

  $('copyReport').addEventListener('click', async () => {
    const snapshot = report;
    try {
      await navigator.clipboard.writeText(snapshot);
      $('manualCopy').hidden = true;
      toast('Diagnostics copied');
    } catch {
      const box = $('manualCopy');
      box.value = snapshot;
      box.hidden = false;
      box.focus();
      box.select();
      toast('Select the report and tap Copy');
    }
  });

  function showPower(power) {
    if (!cfg.framePlayback) return;
    const level = power?.Percentage;
    const hasLevel = Number.isInteger(level) && level >= 0 && level <= 100;
    const percent = hasLevel ? level + '%' : '';
    const status = power?.Status || '';
    $('cameraBattery').textContent = percent || (cfg.remote ? 'No relay battery reading yet' : 'Waiting for a battery report');
    $('cameraBattery').title = power?.UpdatedAt ? 'Last reported ' + new Date(power.UpdatedAt).toLocaleTimeString() : '';
    $('cameraPower').textContent = status || (cfg.remote ? 'Check on local Wi-Fi' : 'Charging status unknown');
    $('cameraPower').title = power?.StatusUpdatedAt ? 'Last read ' + new Date(power.StatusUpdatedAt).toLocaleTimeString() : '';
    const badge = $('batteryBadge');
    const charging = status === 'Charging';
    badge.hidden = !hasLevel && !charging;
    $('batteryPercent').textContent = percent || (charging ? 'Charging' : '');
    $('batteryFill').style.width = hasLevel ? percent : '0%';
    $('batteryBolt').hidden = !charging;
    badge.dataset.low = String(hasLevel && level <= 20);
    badge.setAttribute('aria-label', [
      hasLevel ? 'Camera battery ' + percent : 'Camera battery level unavailable',
      status || 'charging status unknown'
    ].join(', '));
  }

  if (cfg.framePlayback) {
    $('cameraSettings').hidden = false;
    const editor = $('clockEditor');
    const read = $('readClock');
    const save = $('saveClock');
    const select = $('clockZone');
    const custom = $('customOffset');
    const powerButton = $('refreshPower');
    let clock;
    let clockBusy = false;

    async function settingsRequest(path, method, payload) {
      const res = await fetch(path, {
        method,
        headers: { 'X-V380-Settings': '1', 'Content-Type': 'application/json' },
        body: payload === undefined ? undefined : JSON.stringify(payload),
        signal: AbortSignal.timeout(30000)
      });
      const result = await res.json();
      if (!res.ok) throw new Error(result.detail || 'Camera did not respond.');
      return result;
    }

    function formatOffset(minutes) {
      return 'UTC' + (minutes < 0 ? '−' : '+') +
        String(Math.floor(Math.abs(minutes) / 60)).padStart(2, '0') + ':' +
        String(Math.abs(minutes) % 60).padStart(2, '0');
    }

    function chosenOffset() {
      let text = custom.value.trim();
      if (select.value === 'adelaide') {
        const parts = new Intl.DateTimeFormat('en-AU', {
          timeZone: 'Australia/Adelaide', timeZoneName: 'longOffset'
        }).formatToParts(new Date());
        text = (parts.find(part => part.type === 'timeZoneName')?.value || '').replace(/^GMT/, '');
      }
      const match = /^([+−-])(\d{1,2}):(00|30)$/.exec(text);
      if (!match) return null;
      const offset = (match[1] === '+' ? 1 : -1) * (+match[2] * 60 + +match[3]);
      return offset >= -720 && offset <= 840 ? offset : null;
    }

    function previewClock() {
      custom.hidden = select.value !== 'custom';
      const offset = chosenOffset();
      const supported = offset !== null && (offset % 60 === 0 || clock?.SupportsHalfHours);
      save.disabled = clockBusy || !clock || !supported;
      $('clockPreview').textContent = offset === null ? 'Enter a whole or half-hour offset such as +10:30.'
        : !supported ? 'The camera did not report half-hour timezone support.'
        : 'Selected offset · ' + formatOffset(offset);
    }

    function showClock(value, saved) {
      clock = value;
      editor.hidden = false;
      $('clockStatus').textContent = (saved ? 'Verified camera time · ' : 'Camera time · ')
        + value.WallTime.replace('T', ' ')
        + (value.ZoneEnabled ? ' · ' + formatOffset(value.OffsetMinutes) : ' · Stored timezone disabled');
      previewClock();
    }

    async function loadClock(write) {
      let payload;
      if (write) {
        const offset = chosenOffset();
        if (offset === null) return;
        payload = { offsetMinutes: offset };
      }
      clockBusy = read.disabled = save.disabled = true;
      $('clockStatus').textContent = write ? 'Setting and verifying camera time…' : 'Reading camera time…';
      try {
        showClock(await settingsRequest('/api/camera-clock', write ? 'POST' : 'GET', payload), write);
      } catch (error) {
        $('clockStatus').textContent = error.message;
      } finally {
        clockBusy = read.disabled = false;
        if (clock) previewClock();
      }
    }

    if (cfg.remote) {
      powerButton.hidden = true;
      $('clockStatus').textContent = 'Read the clock and stored offset via the V380 relay.';
      $('powerMessage').textContent = 'The relay can report battery percentage during login or live view. To check charging, use the local Wi-Fi camera entry.';
    }
    read.onclick = () => loadClock(false);
    save.onclick = () => loadClock(true);
    select.onchange = custom.oninput = previewClock;
    powerButton.onclick = async () => {
      powerButton.disabled = true;
      $('powerMessage').textContent = 'Reading camera power status…';
      try {
        showPower(await settingsRequest('/api/camera-power', 'POST'));
        $('powerMessage').textContent = 'Camera reported its power status.';
      } catch (error) {
        $('powerMessage').textContent = error.message;
      } finally { powerButton.disabled = false; }
    };
  }

  async function pollHealth() {
    try {
      if (document.hidden) return;
      const res = await fetch('/health', { cache: 'no-store', signal: AbortSignal.timeout(4000) });
      if (!res.ok) throw new Error();
      const data = await res.json();
      showPower(data.power);
      showDiagnostics(data);
      if (liveFailures && data.diagnostics) setStatus(pendingStatus, 'warn');
      else if (!liveFailures && data.videoFresh) setStatus('live', 'ok');
    } catch {
      pendingStatus = 'reconnecting';
      connectionHint = 'Cannot reach the app’s local camera service';
      $('diagStage').textContent = connectionHint;
      setStatus('reconnecting', 'warn');
    } finally {
      setTimeout(pollHealth, liveFailures || !$('panel-info').hidden ? 1200 : 5000);
    }
  }
  pollHealth();
})();
