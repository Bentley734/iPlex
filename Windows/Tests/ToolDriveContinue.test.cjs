// Run with node --test Windows/Tests/ToolDriveContinue.test.cjs. No login, network or audio device needed.
const assert = require('node:assert/strict');
const {test} = require('node:test');
const {readFileSync} = require('node:fs');
const {join} = require('node:path');
const vm = require('node:vm');

const resource = name => readFileSync(join(__dirname, '../../ToolDrive/Windows/Resources', name), 'utf8');
const shelfJS = resource('continue-listening.js');
const page = resource('index.html');
const playerJS = page.split('<script>').filter(script => /\bwindow\.windows(Playback|Media) = \(\(\) =>/.test(script))
  .map(script => script.split('</script>')[0]);
const scope = 'A'.repeat(64);

class Element {
  children = [];
  append(...nodes) { this.children.push(...nodes); }
  insertBefore(node, next) {
    node.remove();
    this.children.splice(next ? this.children.indexOf(next) : this.children.length, 0, node);
    node.parent = this;
  }
  remove() {
    if (this.parent) this.parent.children.splice(this.parent.children.indexOf(this), 1);
    this.parent = null;
  }
  focus() { this.focused = true; }
  setAttribute(key, value) { this[key] = value; }
}

// Run the packaged streaming player and its actual request/revision bridge.
// The fake HTMLAudioElement lets us drive time, pause and track-end events.
function launch(store = new Map(), legacy) {
  const nodes = new Map(), messages = [], events = {}, listeners = {};
  let now = 10000, audio, state;
  const document = {
    getElementById(id) { if (!nodes.has(id)) nodes.set(id, new Element()); return nodes.get(id); },
    createElement: () => new Element(),
    addEventListener(event, callback) { events[event] = callback; }
  };
  const host = {
    document, navigator: {}, URL, location: {href: 'https://archive.tooldrive.invalid/index.html'},
    Date: {now: () => now}, addEventListener(event, callback) { events[event] = callback; },
    setTimeout() {}, clearTimeout() {}, setInterval() {}, clearInterval() {}, performance: {now: () => now},
    chrome: {webview: {postMessage: payload => messages.push(payload)}},
    localStorage: {getItem: key => store.get(key), setItem: (key, value) => store.set(key, value)},
    toolWindows: {preferences: {resumeShow: legacy}, remember(patch) { Object.assign(this.preferences, patch); }},
    Audio: class {
      constructor() { audio = this; this.duration = 180; this.currentTime = 0; }
      addEventListener(name, handler) { listeners[name] = handler; }
      set src(value) { this.currentSrc = value; }
      removeAttribute() { this.currentSrc = ''; this.currentTime = 0; }
      play() { return Promise.resolve(); }
      pause() {}
      load() {}
    }
  };
  host.window = host;
  vm.createContext(host);
  vm.runInContext(shelfJS, host);
  assert.equal(playerJS.length, 2, 'Windows player and media bridge must both be present');
  for (const script of playerJS) vm.runInContext(script, host);
  const send = host.windowsMedia.send;
  const listening = host.mountArchiveListening(send, seconds =>
    Math.floor(seconds / 60) + ':' + String(Math.floor(seconds % 60)).padStart(2, '0'));
  host.macPlayerState = next => { state = next; listening.update(next); };
  const cards = document.getElementById('archive-continue-list').children;
  const last = () => messages.filter(message => message.body?.request).at(-1);
  function reply(sourceId, origin = 'archive', overrides = {}) {
    const answer = {
      request: last().body.request, origin, context: 'Concert ' + sourceId,
      recording: {showId: 50, sourceId, scope, token: 'secret-value'},
      tracks: ['Stinkfist', 'Forty Six & 2'].map((title, i) => ({
        title, durationSeconds: 180, resumeId: String(i + 1),
        url: 'https://media.tooldrive.invalid/' + String(i).repeat(32), token: 'secret-value'
      })), ...overrides
    };
    host.windowsMediaReply(answer);
  }
  return {
    send, last, cards, audio, reply, host, events, listeners, store, listening, messages,
    state: () => state,
    advance: ms => { now += ms; },
    start(id) { send('player', {action: 'load', showId: 50, sourceId: id}); reply(id); },
    play(seconds) { audio.currentTime = seconds; listeners.playing(); },
    tick(seconds) { audio.currentTime = seconds; listeners.timeupdate(); },
    click(index = 0) { cards[index].children[0].onclick(); return last().body; },
    remove(index = 0) { cards[index].children[1].onclick(); },
    card(index = 0) { return cards[index].children[0].children; }
  };
}

test('multiple shows persist without login, resume the exact track and offset, complete independently', () => {
  const a = launch();
  a.start(11);
  a.play(4.9);
  assert.equal(a.cards.length, 0);
  a.tick(5);
  assert.equal(a.cards.length, 1);
  a.tick(8);
  assert.match(a.card()[2].textContent, /Resume at 0:05/);
  a.advance(5001);
  a.tick(15);
  assert.match(a.card()[2].textContent, /Resume at 0:15/);
  a.tick(18.25);
  a.send('player', {action: 'pause'});
  assert.match(a.card()[2].textContent, /Resume at 0:18/);
  a.start(22);
  a.play(42);
  a.listeners.ended();
  a.play(0);
  assert.match(a.card()[1].textContent, /2\. Forty Six/);
  a.tick(67.25);
  a.host.windowsPlayback.action({action: 'close'}); // Main iPlex transport bypasses the inner player bridge.
  assert.equal(a.cards.length, 2);
  assert.doesNotMatch([...a.store.values()].join(''), /https:|secret-value|token|media\.tooldrive/i);
  const b = launch(a.store);
  assert.equal(b.cards.length, 2);
  assert.match(b.card()[2].textContent, /Resume at 1:07/);
  assert.ok(b.card()[3].value > .5 && b.card()[3].value < 1);
  const request = b.click();
  assert.equal(request.sourceId, 22);
  assert.equal(request.position.trackIndex, 1);
  assert.equal(request.position.completedTracks, 1);
  b.reply(22);
  assert.equal(b.audio.currentTime, 67.25);
  b.play(68);
  b.listeners.ended();
  assert.equal(b.cards.length, 1);
  assert.equal(b.click().position.seconds, 18.25);
  assert.equal(launch(a.store).cards.length, 1);
});

test('same recording from archive, local library, Plex and live album stays isolated by source and profile', () => {
  const a = launch();
  a.start(17);
  a.play(20);
  a.advance(1);
  a.send('player', {action: 'playLibrary', itemId: 17});
  a.reply(17, 'library');
  a.play(21);
  a.advance(1);
  a.listening.setPlexScope(scope);
  a.send('plex', {action: 'play', showId: 50, sourceId: 17});
  a.reply(17, 'plex');
  a.play(22);
  assert.equal(a.cards.length, 3);
  a.listening.setPlexScope('B'.repeat(64));
  a.tick(27);
  assert.equal(a.cards.length, 2);
  a.listening.setPlexScope(scope);
  const plex = a.click();
  assert.equal(a.last().channel, 'plex');
  assert.equal(plex.scope, scope);
  assert.equal(plex.position.seconds, 22);
  a.listening.setPlexScope('');
  assert.equal(a.click().itemId, 17);
  assert.equal(a.click(1).action, 'load');
  a.advance(1);
  a.send('player', {action: 'loadAlbum', session: 2});
  a.reply(1, 'album', {recording: {albumId: 'lateralus'}});
  a.play(40);
  assert.equal(a.click().action, 'resumeAlbum');
  assert.equal(a.last().body.albumId, 'lateralus');
  assert.equal(launch().cards.length, 0);
});

test('Plex searches resolve by date and version, rejecting changed track IDs and stale replies', () => {
  const a = launch();
  a.listening.setPlexScope(scope);
  a.send('plex', {action: 'playMatch', matchId: 'transient-match'});
  const recording = {date: '2002-10-31', version: 3, scope};
  a.reply(100, 'plex', {recording});
  a.play(33);
  assert.doesNotMatch([...a.store.values()].join(''), /transient-match/);
  const saved = a.click();
  assert.equal(saved.action, 'playMatch');
  assert.equal(saved.date, recording.date);
  assert.equal(saved.version, recording.version);
  a.reply(100, 'plex', {recording, tracks: [{title: 'Stinkfist', resumeId: '99'}]});
  assert.equal(a.state().status, 'error');
  assert.match(a.state().message, /changed/);
  a.start(77);
  a.reply(100, 'plex', {request: saved.request, recording});
  assert.equal(a.state().recording.sourceId, 77);
  assert.equal(a.cards.length, 1);
});

test('saves on page hide, respects dismissal, bounds recents, and migrates only safe legacy entries', () => {
  const legacy = {
    title: 'Old concert', channel: 'player', request: {action: 'load', sourceId: 7, showId: 8, token: 'secret'},
    trackTitle: 'Stinkfist', seconds: 32.5, trackIndex: 0
  };
  const a = launch(new Map(), legacy);
  assert.equal(a.click().position.seconds, 32.5);
  assert.equal(a.host.toolWindows.preferences.resumeShow, null);
  assert.doesNotMatch([...a.store.values()].join(''), /secret/);
  assert.equal(launch(new Map(), {...legacy, channel: 'plex'}).cards.length, 0);
  a.start(99);
  a.play(18);
  a.tick(19.5);
  a.events.pagehide();
  const b = launch(a.store);
  assert.equal(b.cards.length, 2);
  assert.ok([b.click().position.seconds, b.click(1).position.seconds].includes(19.5));
  for (let i = 1; i <= 14; i++) { b.advance(10); b.start(i); b.play(15); }
  assert.equal(b.cards.length, 12);
  b.remove();
  b.advance(6000);
  b.tick(22);
  assert.equal(b.cards.length, 11);
  assert.equal(launch(b.store).cards.length, 11);
  assert.equal(launch(new Map([['iplex.toolDrive.listening.v1.local', '{bad']])).cards.length, 0);
});

test('standalone imports support signed library IDs; skips unsafe or invalid stored text', () => {
  const a = launch();
  a.send('player', {action: 'playLibrary', itemId: -123});
  a.reply(-123, 'library');
  a.play(55);
  assert.equal(a.click().itemId, -123);
  a.reply(-123, 'library', {context: 'https://host/path?X-Plex-Token=secret'});
  a.play(66);
  assert.equal(a.cards.length, 1);
  assert.doesNotMatch([...a.store.values()].join(''), /https:|secret/);
});

test('a rejected stream retries a single native decode after acknowledgment and keeps the offset', () => {
  const a = launch();
  a.start(77);
  a.play(62);
  a.audio.error = {code: 3};
  a.listeners.error();
  const retry = a.messages.at(-1);
  assert.equal(retry.body.action, 'forceDecode');
  const handle = retry.body.handle;
  assert.equal(a.state().status, 'loading');
  a.host.audioDecodeReady({handle: 'stale'});
  assert.equal(a.messages.at(-1), retry);
  a.host.audioDecodeReady({handle});
  assert.equal(a.messages.at(-1).body.action, 'beginTrack');
  assert.equal(a.audio.currentTime, 62);
  a.listeners.error();
  assert.equal(a.state().status, 'error');
  assert.equal(a.messages.filter(message => message.body.action === 'forceDecode').length, 1);
  a.start(78);
  a.audio.error = {code: 4};
  a.listeners.error();
  a.send('player', {action: 'close'});
  a.host.audioDecodeReady({handle});
  assert.equal(a.state().status, 'closed');
});

test('Settings and the Tool Drive panel share EQ across track changes without targeting video', () => {
  const a = launch();
  const gains = [];
  const node = () => ({connect() {}, gain: {setTargetAtTime(value) { this.value = value; }},
    frequency: {}, Q: {}, threshold: {}, knee: {}, ratio: {}, attack: {}, release: {}});
  a.host.AudioContext = class {
    state = 'running';
    createBiquadFilter() { const filter = node(); gains.push(filter.gain); return filter; }
    createAnalyser = node; createDynamicsCompressor = node; createGain = node; createMediaElementSource = node;
  };
  const music = readFileSync(join(__dirname, '../Web/music.js'), 'utf8');
  const inputs = {};
  const get = id => inputs[id] ||= {};
  const archiveEQInputs = ['bass', 'mid', 'treble', 'magik'].map(archiveEq =>
    ({type: archiveEq === 'magik' ? 'checkbox' : 'range', dataset: {archiveEq}}));
  let musicTone, archiveTone;
  const controls = {
    get, archiveEQInputs, player: {eq(settings) { musicTone = settings; }},
    archiveTransportCommand(command) {
      assert.equal(command.action, 'eq');
      archiveTone = command.values;
      a.host.windowsPlayback.eq(archiveTone);
    }
  };
  const section = (start, end) => music.slice(music.indexOf(start), music.indexOf(end, music.indexOf(start)));
  vm.runInNewContext([
    section('  const bands = ', '  const node = '),
    section('  function updateEQ()', '  for (const type of Object.keys(glassDefaults))'),
    section('  for (const input of archiveEQInputs) input.oninput', "  get('playing').onclick")
  ].join('\n'), controls);
  controls.chooseEQPreset('bassBoost');
  assert.equal(musicTone, archiveTone);
  assert.equal(archiveEQInputs[0].value, 8);
  a.host.windowsPlayback.prepareAudio();
  a.host.windowsPlayback.reset('Other show', 'archive');
  assert.deepEqual(gains.slice(0, 3).map(gain => gain.value), [8, 0, 2]);
  archiveEQInputs[1].value = -2;
  archiveEQInputs[1].oninput();
  assert.equal(musicTone.mid, -2);
  assert.equal(get('mid').value, -2);
  assert.equal(gains[1].value, -2);
  controls.chooseEQPreset('flat');
  assert.ok(gains.every(gain => gain.value === 0));
});
