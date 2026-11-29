(() => {
  'use strict';
  const root = document.documentElement;
  const key = 'musicroom-theme';
  const normalize = value => value === 'oled' ? 'oled' : 'liquidGlass';

  function renderControls() {
    const oled = root.dataset.theme === 'oled';
    const select = document.getElementById('appearance-theme');
    if (select) select.value = root.dataset.theme;
    const note = document.getElementById('oled-theme-note');
    if (note) note.hidden = !oled;
    const backgrounds = document.getElementById('glass-wallpaper-setting');
    if (backgrounds) backgrounds.hidden = oled;
    for (const id of ['glass-transparency', 'glass-tint']) {
      const control = document.getElementById(id);
      if (control) control.disabled = oled;
    }
    const motion = document.getElementById('animate-artwork-colors');
    const artwork = document.getElementById('artwork-colors');
    if (motion && artwork) motion.disabled = oled || !artwork.checked;
  }

  function apply(value, persist) {
    root.dataset.theme = normalize(value);
    renderControls();
    if (persist) {
      try { localStorage.setItem(key, root.dataset.theme); } catch {}
    }
    window.chrome?.webview?.postMessage({action:'appearanceTheme', oled:root.dataset.theme === 'oled'});
  }

  let saved = 'liquidGlass';
  try { saved = localStorage.getItem(key); } catch {}
  // Restore before styles load so an OLED session never paints the blue backdrop.
  apply(saved, false);
  document.addEventListener('DOMContentLoaded', () => {
    renderControls();
    document.getElementById('appearance-theme').addEventListener('change', event => apply(event.target.value, true));
  }, {once:true});
})();
