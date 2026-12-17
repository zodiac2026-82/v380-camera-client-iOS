// Native SD playback. Only iOS advertises framePlayback in the camera config.
function createRecordingPlayer(stopLiveSound) {
  const sound = document.getElementById('recordingSound');
  const sources = new Set();
  let context, muted = false, nextTime = 0, packets = 0, issue = '';

  function flushSound() {
    for (const source of sources) source.stop();
    sources.clear();
    nextTime = 0;
  }

  // Start Web Audio inside the tap handler, before awaiting the camera.
  function enableSound() {
    if (muted) return;
    issue = '';
    try { if (navigator.audioSession) navigator.audioSession.type = 'playback'; } catch {}
    try {
      context ??= new (window.AudioContext || window.webkitAudioContext)();
      context.resume().catch(error => { issue = error.name; });
    } catch (error) { issue = error.name; }
  }

  sound.onclick = () => {
    muted = !muted;
    sound.setAttribute('aria-pressed', String(muted));
    if (muted) flushSound();
    else if (active) enableSound();
  };

  function playSound(bytes, time) {
    packets++;
    if (muted || !context || bytes.length % 2) return;
    try {
      const pcm = new DataView(bytes.buffer);
      const buffer = context.createBuffer(1, bytes.length / 2, 8000);
      const channel = buffer.getChannelData(0);
      for (let i = 0; i < channel.length; i++) channel[i] = pcm.getInt16(i * 2, true) / 32768;
      // Keep adjacent blocks gapless. Re-anchor after a stall or relay burst.
      const now = context.currentTime;
      const target = now + 0.12 + Math.max(-0.1, Math.min(0.2, time - position));
      if (nextTime < now || Math.abs(nextTime - target) > 0.45) {
        flushSound();
        nextTime = target;
      }
      const source = context.createBufferSource();
      source.buffer = buffer;
      source.connect(context.destination);
      source.onended = () => sources.delete(source);
      source.start(nextTime);
      sources.add(source);
      nextTime += buffer.duration;
    } catch (error) { issue = error.name; }
  }

  const $ = id => document.getElementById(id);
  const canvas = $('recordingImage');
  const ctx = canvas.getContext('2d');
  const seek = $('recordingSeek');
  const toggle = $('recordingToggle');
  const status = $('recordingStatus');
  const spinner = $('recordingWait');
  const save = $('recordingSave');
  save.hidden = false;
  const previews = new Map();
  let active, preview, selected, position = 0, dragging = false;
  let stallTimer, deadline, firstPicture = '';
  $('playerSave').hidden = $('clipVideo').hidden = true;
  $('recordingPlayer').hidden = false;

  function clock(seconds) {
    return Math.floor(seconds / 60) + ':' + String(Math.floor(seconds % 60)).padStart(2, '0');
  }

  function updateTime(time) {
    $('recordingTime').textContent = clock(time) + ' / ' + clock(Number(seek.max));
    seek.value = time;
  }

  function begin(clip, mode, offset) {
    const controller = new AbortController();
    const request = crypto.getRandomValues(new Uint32Array(3)).join('-');
    const query = new URLSearchParams({ request, id: clip.Id, start: clip.StartRaw,
      duration: clip.DurationSeconds, offset });
    const saving = mode === 'save-recording';
    return {
      saving,
      async fetch() {
        const res = await fetch('/api/' + mode + '?' + query, {
          signal: controller.signal, cache: 'no-store',
          ...(saving ? { method: 'POST', headers: { 'X-V380-Save': '1' } } : {})
        });
        if (!res.ok) throw new Error(await res.text() || 'Camera unavailable');
        return res;
      },
      cancel() {
        controller.abort();
        fetch('/api/stop-recording?request=' + request, { method: 'POST', keepalive: true }).catch(() => {});
      }
    };
  }

  function draw(image) {
    canvas.width = image.naturalWidth;
    canvas.height = image.naturalHeight;
    ctx.drawImage(image, 0, 0);
  }

  // Only ask the solar camera about visible recordings. The next preview
  // starts after the previous socket closes, and a tap interrupts the queue.
  const observer = new IntersectionObserver(entries => {
    for (const entry of entries) {
      const item = previews.get(entry.target);
      if (item) item.visible = entry.isIntersecting;
    }
    pump();
  });

  async function pump() {
    if (selected || preview || document.hidden || $('panel-recordings').hidden) return;
    const item = [...previews.values()].find(p => p.visible && !p.done);
    if (!item) return;
    const job = preview = begin(item.clip, 'thumbnail', 0);
    try {
      const blob = await (await job.fetch()).blob();
      if (preview !== job) return;
      item.url = URL.createObjectURL(blob);
      item.image.src = item.url;
      await item.image.decode();
      item.image.hidden = false;
      item.done = true;
    } catch {
      if (preview === job) {
        item.done = true;
        item.tile.title = 'Preview unavailable. Tap to try playback.';
      }
    } finally {
      if (preview === job) {
        preview = null;
        setTimeout(pump, 250);
      }
    }
  }

  function cancelPreview() {
    preview?.cancel();
    preview = null;
  }

  function add(tile, clip) {
    const image = new Image();
    image.alt = '';
    image.hidden = true;
    tile.prepend(image);
    previews.set(tile, { image, tile, clip });
    observer.observe(tile);
  }

  function clear() {
    cancelPreview();
    observer.disconnect();
    for (const item of previews.values()) if (item.url) URL.revokeObjectURL(item.url);
    previews.clear();
  }

  function waiting(message) {
    spinner.hidden = false;
    $('recordingWaitText').textContent = message;
  }

  function pause(message = 'Paused') {
    flushSound();
    active?.cancel();
    active = null;
    clearTimeout(stallTimer);
    clearTimeout(deadline);
    spinner.hidden = true;
    status.textContent = message;
    toggle.textContent = 'Play';
    save.textContent = 'Save';
    toggle.disabled = seek.disabled = false;
  }

  save.onclick = async () => {
    if (active?.saving) return pause('Download cancelled.');
    pause('Keep the app open until the download finishes.');
    const job = active = begin(selected.clip, 'save-recording', 0);
    toggle.disabled = seek.disabled = true;
    save.textContent = 'Cancel';
    waiting('Downloading…');
    try {
      const response = await job.fetch();
      const reader = response.body.getReader();
      const decoder = new TextDecoder();
      let pending = '';
      while (active === job) {
        const { value, done } = await reader.read();
        if (active !== job) return;
        if (done) throw new Error('Download interrupted. Tap Save to retry.');
        pending += decoder.decode(value, { stream: true });
        const lines = pending.split('\n');
        pending = lines.pop();
        for (const line of lines) {
          if (line.startsWith('error ')) throw new Error(line.slice(6));
          if (line.startsWith('saved ')) {
            active = null;
            pause('Saved to Files → On My iPhone → V380 Cameras → ' + line.slice(6));
            return;
          }
          if (/^\d+$/.test(line)) waiting('Downloading · ' + line + '%');
        }
      }
    } catch (error) {
      if (active === job) pause(error.message);
    }
  };

  function armTimeout(job, loading = false) {
    clearTimeout(stallTimer);
    clearTimeout(deadline);
    if (!loading) stallTimer = setTimeout(() => { if (active === job) waiting('Buffering…'); }, 1200);
    deadline = setTimeout(() => {
      if (active === job) pause('No picture received. Tap Play to retry or check Info.');
    }, 26000);
  }

  // Fetch chunk boundaries are unrelated to the camera frame boundaries.
  function frameReader(reader) {
    let chunk = new Uint8Array();
    return async size => {
      const bytes = new Uint8Array(size);
      for (let at = 0; at < size;) {
        if (!chunk.length) {
          const next = await reader.read();
          if (next.done) throw new Error('Recording interrupted. Tap Play to resume.');
          chunk = next.value;
        }
        const n = Math.min(size - at, chunk.length);
        bytes.set(chunk.subarray(0, n), at);
        chunk = chunk.subarray(n);
        at += n;
      }
      return bytes;
    };
  }

  async function play() {
    pause('');
    stopLiveSound();
    enableSound();
    packets = 0;
    const start = performance.now();
    if (position >= Number(seek.max)) position = 0;
    const job = active = begin(selected.clip, 'frames', Math.floor(position));
    toggle.textContent = 'Pause';
    waiting(position ? 'Seeking…' : 'Loading recording…');
    armTimeout(job, true);
    let first = true;
    try {
      const response = await job.fetch();
      const read = frameReader(response.body.getReader());
      while (active === job) {
        const header = new DataView((await read(8)).buffer);
        const tag = header.getUint32(0, true);
        const length = tag & 0x7fffffff;
        if (active !== job) return;
        if (!length) {
          active = null;
          if (position + 2 < Number(seek.max)) pause('Stream ended early. Tap Play to resume.');
          else { position = Number(seek.max); updateTime(position); pause('Finished'); }
          return;
        }
        if (length > 8000000) throw new Error('Invalid recording image');
        const bytes = await read(length);
        if (active !== job) return;
        if (tag & 0x80000000) {
          playSound(bytes, header.getUint32(4, true) / 1000);
          continue;
        }
        const image = new Image();
        const url = URL.createObjectURL(new Blob([bytes], { type: 'image/jpeg' }));
        try {
          image.src = url;
          await image.decode();
          if (active !== job) return;
          draw(image);
          if (first) {
            firstPicture = 'SD player first picture · ' + Math.round(performance.now() - start) + ' ms';
            if (!selected.done || selected.image.hidden) {
              if (selected.url) URL.revokeObjectURL(selected.url);
              selected.url = URL.createObjectURL(new Blob([bytes], { type: 'image/jpeg' }));
              selected.image.src = selected.url;
              selected.image.hidden = false;
              selected.done = true;
            }
            first = false;
          }
        } finally { URL.revokeObjectURL(url); }
        position = header.getUint32(4, true) / 1000;
        if (!dragging) updateTime(position);
        spinner.hidden = true;
        armTimeout(job);
      }
    } catch (error) {
      if (active === job) pause(error.message + ' See Info for details.');
    }
  }

  toggle.onclick = () => active ? pause() : play();
  seek.oninput = () => {
    if (!dragging) pause('');
    dragging = true;
    updateTime(Number(seek.value));
  };
  seek.onchange = () => {
    dragging = false;
    position = Math.min(Number(seek.value), Number(seek.max) - 1);
    play();
  };
  function suspend() {
    cancelPreview();
    if (active) pause(active.saving ? 'Download cancelled.' : 'Paused');
  }
  document.addEventListener('visibilitychange', () => document.hidden ? suspend() : pump());
  window.addEventListener('pagehide', suspend);
  return {
    add, clear, suspend, pump,
    report: () => selected ? [firstPicture, 'SD event type ' + selected.clip.EventType,
      'SD audio · ' + packets + ' packets · ' + (muted ? 'muted' : issue || context?.state || 'unavailable')].join('\n') : firstPicture,
    close() { pause(''); selected = null; dragging = false; setTimeout(pump, 300); },
    open(tile) {
      cancelPreview();
      selected = previews.get(tile);
      dragging = false;
      position = 0;
      firstPicture = '';
      seek.max = selected.clip.DurationSeconds;
      updateTime(0);
      ctx.clearRect(0, 0, canvas.width, canvas.height);
      if (selected.image.naturalWidth) draw(selected.image);
      play();
    }
  };
}
