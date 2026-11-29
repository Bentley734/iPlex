(() => {
  const root = document.documentElement;
  const oldHeader = document.querySelector('.topbar');
  const tools = oldHeader.querySelector('.topbar-tools');
  const search = document.querySelector('.search-wrap');
  search.querySelector('input').placeholder = 'Search shows';
  window.iplexOpenRecording = id => {
    if (!Number.isSafeInteger(id)) return;
    document.querySelector('dialog[open]')?.close();
    window.openArchivePerformance?.(id);
  };
  const header = document.createElement('header');
  header.className = 'iplex-archive-header';
  const title = document.createElement('h1');
  title.textContent = 'Tool Drive';
  header.append(title, search, tools);
  oldHeader.after(header);
  const listHead = document.getElementById('list-head');
  const showList = document.getElementById('show-list');
  const table = document.createElement('div');
  table.className = 'iplex-archive-table';
  listHead.before(table);
  table.append(listHead, showList);
  document.querySelector('#show-library').textContent = 'Recording Library';

  const plexDialog = document.getElementById('plex-dialog');
  const showPlex = document.getElementById('show-plex');
  showPlex.textContent = 'Search Plex';
  plexDialog.querySelector('.eyebrow').remove();
  document.getElementById('plex-title').textContent = 'Search Plex';
  plexDialog.querySelector('.plex-privacy').remove();
  plexDialog.querySelector('.plex-sources').hidden = true;
  const plexActions = plexDialog.querySelector('.plex-connection-actions');
  plexActions.querySelectorAll('button').forEach(button => button.style.display = 'none');
  const plexSettings = document.createElement('button');
  plexSettings.textContent = 'Plex Settings';
  const openPlexSettings = () => {
    document.querySelector('dialog[open]')?.close();
    if (window.toolWindows) window.toolWindows.send('iplexPlexSettings', {});
    else window.toolMac.plex({action:'openSettings'});
  };
  plexSettings.addEventListener('click', openPlexSettings);
  plexActions.append(plexSettings);
  const menuPlex = document.getElementById('settings-plex');
  if (menuPlex) {
    menuPlex.textContent = 'Search Plex';
    const menuPlexSettings = menuPlex.cloneNode(false);
    menuPlexSettings.removeAttribute('id');
    menuPlexSettings.textContent = 'Plex Settings';
    menuPlexSettings.addEventListener('click', openPlexSettings);
    menuPlex.after(menuPlexSettings);
  }
  window.refreshIPlexArchivePlex = () => window.toolMac.plex({action:'status'});

  window.applyIPlexArchiveAppearance = settings => {
    const oled = settings.oled === true;
    root.toggleAttribute('data-iplex-oled', oled);
    title.textContent = settings.title || 'Tool Drive';
    root.style.setProperty('--iplex-text', settings.text);
    root.style.setProperty('--iplex-accent', settings.accent);
    root.style.setProperty('--iplex-density', settings.density);
    root.style.setProperty('--iplex-tint', oled ? 'transparent' : settings.tint || 'transparent');
    root.style.setProperty('--iplex-background', oled ? '#000000' : settings.background || 'transparent');
    if (!oled && settings.background && settings.tint) {
      root.style.setProperty('--iplex-wash', 'color-mix(in srgb, var(--iplex-tint) calc(7% + 12% * var(--iplex-density)), transparent)');
    } else {
      root.style.removeProperty('--iplex-wash');
    }
    root.toggleAttribute('data-iplex-hover', settings.hover);
    const gradient = oled ? null : settings.gradient;
    root.toggleAttribute('data-animated-gradient', Boolean(gradient));
    if (gradient) {
      root.dataset.gradientMotion = gradient.motion;
      root.style.setProperty('--gradient-duration', gradient.duration);
      root.style.setProperty('--gradient-dimming', gradient.dimming ?? '0.38');
      gradient.colors.forEach((color, index) => root.style.setProperty('--gradient-color-' + (index+1), color));
    }
  };
  if (window.initialIPlexArchiveAppearance) window.applyIPlexArchiveAppearance(window.initialIPlexArchiveAppearance);
  if (window.toolWindows) {
    let transition;
    window.presentIPlexArchive = motion => {
      transition?.cancel();
      transition = motion && !matchMedia('(prefers-reduced-motion: reduce)').matches
        ? document.querySelector('.shell').animate(motion.frames, motion.options)
        : null;
    };
    const updateArchivePlayer = window.macPlayerState;
    window.macPlayerState = state => {
      updateArchivePlayer?.(state);
      if (!state) return;
      const {visible, status, title, context, message, elapsed, duration, canPrevious, canNext, tracks, trackIndex, volume, revision} = state;
      window.toolWindows.send('iplexTransport', {
        visible, status, title, context, message:message || ({
          loading:'Connecting to recording…', resolving:'Connecting to recording…', buffering:'Buffering…'
        })[status] || '', elapsed, duration, canPrevious, canNext, tracks, trackIndex, volume, revision,
        canToggle: Array.isArray(state.tracks) && state.tracks.length > 0 &&
          !['loading', 'resolving'].includes(status)
      });
    };
    const archiveLevels = window.macVisualizerLevels;
    window.macVisualizerLevels = levels => {
      archiveLevels?.(levels);
      window.toolWindows.send('iplexVisualizer', levels);
    };
    window.iplexArchiveTransport = request => {
      switch (request.action) {
        case 'toggle': case 'previous': case 'next': case 'seek': case 'playTrack': case 'volume': case 'close':
          window.windowsPlayback?.action(request);
          break;
        case 'eq':
          window.windowsPlayback?.eq(request.values);
          break;
        case 'visualizer':
          window.windowsPlayback?.visualize({action:request.enabled ? 'listen' : 'idle', host:true});
          break;
      }
    };
  }
  root.removeAttribute('data-iplex-archive-loading');
  window.toolWindows?.send('iplexArchiveReady', {});
})();
