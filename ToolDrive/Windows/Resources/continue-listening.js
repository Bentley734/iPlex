'use strict';

// The archive has its own WebView2 user-data directory per Windows profile.
// Keep local/Tool Drive positions available offline and Plex positions scoped to
// the signed-in account, server and library. Store identifiers, never a queue.
window.mountArchiveListening = function (bridge, formatTime) {
  const shelf = document.getElementById('archive-continue');
  const list = document.getElementById('archive-continue-list');
  list.onwheel = event => {
    if (event.ctrlKey || event.deltaX || !event.deltaY || list.scrollWidth <= list.clientWidth) return;
    const before = list.scrollLeft;
    list.scrollLeft += event.deltaY * (event.deltaMode ? 32 : 1);
    if (list.scrollLeft !== before) event.preventDefault();
  };
  const storageKey = 'iplex.toolDrive.listening.v1.';
  const limit = 12;
  const cards = new Map();
  const local = read('local');
  let scope = '', plex = [], session = {}, notified = false;

  const legacy = window.toolWindows.preferences.resumeShow;
  if (legacy) {
    // An unscoped legacy Plex point cannot safely be assigned to a login.
    const request = legacy.request || {};
    const origin = request.action === 'load' ? 'archive' : request.action === 'playLibrary' ? 'library' : '';
    const point = legacy.channel === 'player' && clean({
      origin, sourceId: Number(request.sourceId ?? request.itemId), showId: request.showId,
      title: legacy.title, trackIndex: legacy.trackIndex, trackTitle: legacy.trackTitle,
      seconds: legacy.seconds, completedTracks: legacy.completedTracks, updated: Date.now()
    });
    if (point && !local.some(item => key(item) === key(point))) {
      local.unshift(point);
      local.splice(limit);
      write(local);
    }
    if (!notified) window.toolWindows.remember({resumeShow: null});
  }
  render();

  function validID(id) { return Number.isSafeInteger(id) && id > 0; }

  function source(origin, data) {
    if (!data) return null;
    const {showId, sourceId, albumId, date, version} = data;
    // Standalone imports receive negative IDs, catalog recordings positive ones.
    if (origin === 'library' && Number.isSafeInteger(sourceId) && sourceId !== 0) return {origin, sourceId};
    if ((origin === 'archive' || origin === 'plex') && validID(showId) && validID(sourceId))
      return {origin, showId, sourceId};
    if (origin === 'plex' && typeof date === 'string' && /^\d{4}-\d\d-\d\d$/.test(date) &&
        validID(version) && version <= 999) return {origin, date, version};
    if (origin === 'album' && typeof albumId === 'string' && /^[a-z0-9]{1,40}$/.test(albumId))
      return {origin, albumId};
    return null;
  }

  function key(item) {
    return [item.origin, item.showId, item.sourceId, item.date, item.version, item.albumId].join(':');
  }

  function safeTitle(text) {
    return typeof text === 'string' && text.trim() && text.length <= 600 &&
      !/[\x00-\x1f]|:\/\/|x-plex-token|authorization:|^(?:data|blob|file):/i.test(text);
  }

  function clean(item) {
    const id = source(item?.origin, item);
    if (!id) return null;
    const {title, trackTitle, trackIndex, seconds, updated, completedTracks, duration, count, resumeId} = item;
    if (!safeTitle(title) || !safeTitle(trackTitle) || !Number.isSafeInteger(trackIndex) ||
        trackIndex < 0 || trackIndex >= 250 || !Number.isFinite(seconds) || seconds < 0 ||
        seconds > 86400 || !validID(updated)) return null;
    if (resumeId != null && (typeof resumeId !== 'string' || !/^\d{1,20}(:\d{1,4})?$/.test(resumeId))) return null;
    return {...id, title, trackTitle, trackIndex, seconds, updated, resumeId,
      completedTracks: validID(completedTracks) ? Math.min(trackIndex, completedTracks) : 0,
      duration: Number.isFinite(duration) && duration > 0 ? duration : 0,
      count: validID(count) && count > trackIndex && count <= 250 ? count : 0};
  }

  function read(group) {
    try {
      const data = JSON.parse(localStorage.getItem(storageKey + group));
      if (Array.isArray(data)) return data.slice(0, limit).map(clean).filter(point =>
        point && (point.origin === 'plex') === (group !== 'local'));
    } catch { /* Corrupt or unavailable storage must not interrupt playback. */ }
    return [];
  }

  function write(items) {
    try {
      localStorage.setItem(storageKey + (items === local ? 'local' : scope), JSON.stringify(items));
    } catch {
      if (!notified) window.showWindowsNotice?.('Continue Listening will be available for this session only.');
      notified = true;
    }
  }

  function resume(item) {
    const {origin, showId, sourceId, albumId, date, version, trackIndex, trackTitle, seconds,
      completedTracks, resumeId} = item;
    const playback = {venue: item.title, position: {trackIndex, trackTitle, seconds, completedTracks, resumeId}};
    if (origin === 'archive') bridge('player', {action: 'load', showId, sourceId, ...playback});
    else if (origin === 'library') bridge('player', {action: 'playLibrary', itemId: sourceId, ...playback});
    else if (origin === 'album') bridge('player', {action: 'resumeAlbum', albumId, ...playback});
    else if (scope && plex.includes(item)) {
      const request = sourceId ? {action: 'play', showId, sourceId} : {action: 'playMatch', date, version};
      bridge('plex', {...request, scope, ...playback});
    }
  }

  function remove(item) {
    const items = item.origin === 'plex' ? plex : local;
    const index = items.indexOf(item);
    if (index < 0) return;
    items.splice(index, 1);
    write(items);
    render();
  }

  function makeCard() {
    const card = document.createElement('div');
    const play = document.createElement('button');
    const dismiss = document.createElement('button');
    const title = document.createElement('strong');
    const track = document.createElement('span');
    const info = document.createElement('span');
    const bar = document.createElement('progress');
    card.className = 'archive-resume-card';
    play.type = dismiss.type = 'button';
    play.className = 'archive-resume-play';
    dismiss.className = 'archive-resume-dismiss';
    dismiss.textContent = '×';
    bar.setAttribute('aria-label', 'Recording progress');
    play.append(title, track, info, bar);
    card.append(play, dismiss);
    const view = {card, play, dismiss, title, track, info, bar};
    play.onclick = () => resume(view.item);
    dismiss.onclick = () => {
      const replacement = card.nextElementSibling || card.previousElementSibling;
      if (session.key === key(view.item)) session.dismissed = true;
      remove(view.item);
      (replacement?.firstElementChild || document.getElementById('search')).focus({preventScroll: true});
    };
    return view;
  }

  function render() {
    const items = [...local, ...plex].sort((a, b) => b.updated - a.updated).slice(0, limit);
    shelf.hidden = !items.length;
    const current = new Set(items.map(key));
    for (const [id, view] of cards) {
      if (!current.has(id)) { view.card.remove(); cards.delete(id); }
    }
    items.forEach((item, index) => {
      const id = key(item);
      const view = cards.get(id) || makeCard();
      cards.set(id, view);
      view.item = item;
      const sourceName = {archive: 'Tool Drive', library: 'Saved', plex: 'Plex', album: 'Live Album'}[item.origin];
      view.title.textContent = item.title;
      view.track.textContent = (item.trackIndex + 1) + '. ' + item.trackTitle;
      view.info.textContent = sourceName + ' · Resume at ' + formatTime(item.seconds);
      view.play.title = [item.title, view.track.textContent, view.info.textContent].join('\n');
      view.dismiss.title = 'Remove ' + item.title + ' from Continue Listening';
      view.dismiss.setAttribute('aria-label', view.dismiss.title);
      view.bar.hidden = !item.duration;
      const fraction = item.duration ? Math.min(1, item.seconds / item.duration) : 0;
      view.bar.value = item.count ? (item.trackIndex + fraction) / item.count : fraction;
      if (view.card !== list.children[index]) list.insertBefore(view.card, list.children[index] || null);
    });
  }

  function setPlexScope(value) {
    const next = typeof value === 'string' && /^[A-F0-9]{64}$/.test(value) ? value : '';
    if (scope === next) return;
    scope = next;
    plex = scope ? read(scope) : [];
    render();
  }

  function update(state) {
    const {recording, revision, origin, status, elapsed, trackIndex, trackCount} = state;
    if (!recording || (origin === 'plex' && (!scope || scope !== recording.scope))) return;
    if (session.revision !== revision) {
      const id = source(origin, recording);
      if (!id) return;
      session = {revision, id, key: key(id)};
    }
    const items = origin === 'plex' ? plex : local;
    const previous = items.find(item => key(item) === session.key);
    if (status === 'finished') {
      if (previous) remove(previous);
      session.started = session.played = false;
      return;
    }
    if (status === 'playing') session.played = true;
    if (session.dismissed || !session.played || !['playing', 'paused'].includes(status)) return;
    if (elapsed < 5 && !session.started) return;
    const now = Date.now();
    if (previous && previous.trackIndex === trackIndex) {
      if (previous.seconds === elapsed) return;
      if (status === 'playing' && !state.checkpoint && now - session.lastWrite < 5000) return;
    }
    const point = clean({...session.id, trackIndex, count: trackCount, title: state.context,
      trackTitle: state.title, seconds: elapsed, completedTracks: state.completedTracks,
      duration: state.duration, resumeId: state.resumeId, updated: now});
    if (!point) return;
    session.started = true;
    session.lastWrite = now;
    if (previous) items.splice(items.indexOf(previous), 1);
    items.unshift(point);
    items.splice(limit);
    write(items);
    render();
  }

  return {update, setPlexScope};
};
