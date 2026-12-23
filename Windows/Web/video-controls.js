(() => {
  'use strict';
  // Keep the native HTML controls until the replacement is ready.
  const get = id => document.getElementById(id);
  const dialog = get('video-dialog'), video = get('video-player');
  const stage = document.createElement('div');
  stage.id = 'video-stage';
  const bar = document.createElement('div');
  bar.id = 'video-controls';
  bar.setAttribute('role', 'group');
  bar.setAttribute('aria-label', 'Playback controls');
  video.before(stage);
  stage.append(video, bar);
  bar.innerHTML = `
    <div class="video-timeline">
      <time id="video-elapsed">0:00</time>
      <input id="video-scrub" type="range" aria-label="Playback position" min="0" max="1" value="0" step="0.1" disabled>
      <time id="video-remaining">−0:00</time>
    </div>
    <div class="video-actions">
      <div class="video-volume">
        <button type="button" id="video-mute"></button>
        <input type="range" id="video-level" min="0" max="1" step="0.01" aria-label="Volume">
      </div>
      <div class="video-transport">
        <button type="button" id="video-back-ten"></button>
        <button type="button" id="video-toggle"></button>
        <button type="button" id="video-forward-ten"></button>
      </div>
      <div class="video-options">
        <select id="video-captions" aria-label="Subtitles" hidden></select>
        <select id="video-speed" aria-label="Playback speed"></select>
      </div>
    </div>`;
  const play = get('video-toggle'), mute = get('video-mute');
  const back = get('video-back-ten'), forward = get('video-forward-ten');
  const scrub = get('video-scrub'), volume = get('video-level');
  const speed = get('video-speed'), captions = get('video-captions');
  const expand = get('video-fullscreen'), pip = get('video-pip');
  bar.querySelector('.video-options').append(pip, expand);

  const icons = {
    play:'<path fill="currentColor" stroke="none" d="M6 4a1 1 0 0 1 1.5-.87l13 8a1 1 0 0 1 0 1.74l-13 8A1 1 0 0 1 6 20Z"/>',
    pause:'<path stroke-width="4" d="M8 5v14M16 5v14"/>',
    back:'<path d="M4 8a9 9 0 1 1 .4 9M4 3v5h5"/>',
    forward:'<path d="M20 8a9 9 0 1 0-.4 9M20 3v5h-5"/>',
    sound:'<path d="M3 9h4l5-4v14l-5-4H3ZM16 9a5 5 0 0 1 0 6M19 6a9 9 0 0 1 0 12"/>',
    muted:'<path d="M3 9h4l5-4v14l-5-4H3ZM16 9l6 6m0-6-6 6"/>',
    floating:'<rect x="2" y="4" width="20" height="16" rx="3"/><rect fill="currentColor" x="12" y="11" width="7" height="6" rx="1"/>',
    expand:'<path d="M4 9V4h5m6 0h5v5m0 6v5h-5M9 20H4v-5"/>',
    restore:'<path d="M9 4v5H4m16 0h-5V4m0 16v-5h5M4 15h5v5"/>'
  };
  function icon(button, name, label) {
    if (button.dataset.icon === name) return;
    button.dataset.icon = name;
    button.title = label;
    button.setAttribute('aria-label', label);
    const ten = name === 'back' || name === 'forward'
      ? '<text x="12" y="15.5" text-anchor="middle" font-size="9" font-weight="700" fill="currentColor" stroke="none">10</text>' : '';
    button.innerHTML = '<svg viewBox="0 0 24 24" aria-hidden="true" fill="none" stroke="currentColor" stroke-linecap="round" stroke-linejoin="round" stroke-width="1.8">' +
      icons[name] + ten + '</svg>';
  }

  function time(seconds) {
    const value = Math.max(0, Math.floor(seconds));
    const hours = Math.floor(value / 3600);
    const minutes = String(Math.floor(value / 60) % 60).padStart(hours ? 2 : 1, '0');
    return (hours ? hours + ':' : '') + minutes + ':' + String(value % 60).padStart(2, '0');
  }
  function syncTime() {
    const total = Number.isFinite(video.duration) ? video.duration : 0;
    const position = video.currentTime || 0;
    scrub.disabled = back.disabled = forward.disabled = !total;
    scrub.max = total || 1;
    scrub.value = position;
    scrub.style.setProperty('--filled', total ? 100 * position / total + '%' : '0%');
    scrub.setAttribute('aria-valuetext', time(position) + ' of ' + time(total));
    get('video-elapsed').textContent = time(position);
    get('video-remaining').textContent = '−' + time(total - position);
  }
  function syncVolume() {
    const level = video.muted ? 0 : video.volume;
    icon(mute, level ? 'sound' : 'muted', level ? 'Mute' : 'Unmute');
    volume.value = level;
    const percent = Math.round(level * 100) + '%';
    volume.style.setProperty('--filled', percent);
    volume.setAttribute('aria-valuetext', percent);
  }
  function syncPlay() {
    if (video.paused || video.ended) icon(play, 'play', 'Play');
    else icon(play, 'pause', 'Pause');
  }
  function syncDisplay() {
    const full = dialog.dataset.display === 'fullscreen';
    icon(expand, full ? 'restore' : 'expand', full ? 'Exit fullscreen' : 'Fullscreen');
    reveal();
  }
  function tracks() {
    return Array.from(video.textTracks).filter(track => ['subtitles','captions'].includes(track.kind));
  }
  function syncCaptions() {
    const choices = tracks();
    captions.hidden = !choices.length;
    captions.replaceChildren(new Option('CC Off', '-1'), ...choices.map((track,index) =>
      new Option(track.label || track.language || 'Track ' + (index + 1), String(index))));
    captions.value = String(choices.findIndex(track => track.mode === 'showing'));
  }
  captions.onchange = () => {
    const selected = Number(captions.value);
    tracks().forEach((track,index) => { track.mode = index === selected ? 'showing' : 'disabled'; });
  };
  for (const rate of [0.5,0.75,1,1.25,1.5,1.75,2]) speed.add(new Option(rate + '×', rate));
  speed.value = String(video.playbackRate);
  speed.onchange = () => { video.playbackRate = Number(speed.value); };
  icon(pip, 'floating', 'Picture in Picture');
  icon(back, 'back', 'Back 10 seconds');
  icon(forward, 'forward', 'Forward 10 seconds');
  back.onclick = () => { video.currentTime = Math.max(0, video.currentTime - 10); };
  forward.onclick = () => { video.currentTime = Math.min(video.duration, video.currentTime + 10); };
  play.onclick = () => { if (video.paused) video.play().catch(() => {}); else video.pause(); };
  video.onclick = () => { if (dialog.dataset.display !== 'floating') play.click(); };
  mute.onclick = () => {
    if (!video.volume) { video.volume = 0.5; video.muted = false; }
    else video.muted = !video.muted;
  };
  volume.oninput = () => { video.muted = false; video.volume = Number(volume.value); };
  scrub.oninput = () => { video.currentTime = Number(scrub.value); syncTime(); };
  video.addEventListener('keydown', event => {
    if (dialog.dataset.display === 'floating' || event.altKey || event.metaKey || event.ctrlKey) return;
    const target = {Space:play, KeyK:play, ArrowLeft:back, ArrowRight:forward, KeyM:mute, KeyF:expand}[event.code];
    if (!target) return;
    event.preventDefault();
    if (!event.repeat || target === back || target === forward) target.click();
  });
  let idleTimer;
  function reveal() {
    clearTimeout(idleTimer);
    stage.classList.remove('video-idle');
    if (!dialog.open || video.hidden) return;
    idleTimer = setTimeout(() => {
      if (bar.matches(':active')) return;
      stage.classList.add('video-idle');
    }, 2000);
  }
  for (const name of ['pointermove','pointerdown','pointerup','pointercancel','keydown','focusin','focusout','wheel','change'])
    dialog.addEventListener(name, reveal, {passive:true});
  for (const name of ['loadedmetadata','play','pause','ended']) video.addEventListener(name, () => { syncPlay(); reveal(); });
  for (const name of ['durationchange','timeupdate','emptied']) video.addEventListener(name, syncTime);
  video.addEventListener('ratechange', () => { speed.value = String(video.playbackRate); });
  video.addEventListener('volumechange', syncVolume);
  for (const name of ['addtrack','removetrack','change']) video.textTracks.addEventListener(name, syncCaptions);
  new MutationObserver(syncDisplay).observe(dialog, {attributes:true, attributeFilter:['data-display']});
  dialog.addEventListener('close', () => { clearTimeout(idleTimer); stage.classList.remove('video-idle'); });
  syncPlay();
  syncTime();
  syncVolume();
  syncCaptions();
  syncDisplay();
  video.dataset.customControls = 'true';
  video.controls = false;
})();
