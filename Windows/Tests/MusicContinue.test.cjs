// Run with node --test Windows/Tests/MusicContinue.test.cjs
const assert = require('node:assert/strict');
const {test} = require('node:test');
const {readFileSync} = require('node:fs');
const {join} = require('node:path');
const vm = require('node:vm');

const source = readFileSync(join(__dirname, '../Web/playback.js'), 'utf8');
const handle = index => String(index).repeat(32);
const tracks = ['First', 'Second'].map((title, index) => ({
  url: 'https://media.musicroom.invalid/' + handle(index), title, collection: '42', durationSeconds: 120
}));

function launch({gapless, position} = {}) {
  const messages = [], listeners = {}, buffers = [];
  let audio, state, context, pulse;
  const node = () => ({connect() {}, disconnect() {}, stop() {}, gain: {setTargetAtTime() {}},
    frequency: {}, Q: {}, threshold: {}, knee: {}, ratio: {}, attack: {}, release: {}});
  const host = {
    document: {addEventListener() {}}, navigator: {}, location: {href: 'https://musicroom.invalid/'},
    addEventListener(name, callback) { listeners[name] = callback; },
    setInterval(callback) { pulse = callback; }, clearInterval() {}, setTimeout() {}, clearTimeout() {},
    URL, AbortController, performance, MediaError: {MEDIA_ERR_DECODE: 3},
    chrome: {webview: {postMessage: message => messages.push(message.body || message)}},
    macPlayerState: result => { state = result; },
    Audio: class {
      constructor() { audio = this; this.duration = 120; this.loads = 0; }
      addEventListener(name, callback) { listeners[name] = callback; }
      play() { return Promise.resolve(); }
      pause() {}
      load() { this.currentTime = 0; this.error = null; this.loads++; }
      set src(url) { this.currentSrc = url; }
      removeAttribute() { this.currentSrc = ''; }
    }
  };
  if (gapless) {
    host.AudioContext = class {
      constructor() { context = this; this.state = 'running'; this.currentTime = 0; }
      createBiquadFilter = node; createAnalyser = node; createDynamicsCompressor = node;
      createGain = node; createMediaElementSource = node;
      createBufferSource() {
        return {...node(), start(time, offset) { buffers.push({node: this, time, offset}); }};
      }
      async decodeAudioData() { return {duration: 120, numberOfChannels: 2}; }
    };
    host.fetch = async () => ({ok: true, headers: {get: () => 0},
      body: {getReader: () => ({read: async () => ({done: true})})}});
  }
  host.window = host;
  vm.runInNewContext(source, host);
  const player = host.windowsPlayback;
  player.prepareAudio();
  const revision = player.reset('Album', 'plex');
  player.queue({tracks: structuredClone(tracks)}, 0, revision, position);
  return {player, audio, buffers, context, host, events: listeners, pulse, state: () => state,
    log: action => messages.filter(m => m.action === action),
    tick(seconds) { audio.currentTime = seconds; listeners.timeupdate(); }};
}

test('streaming reports handles and progress after five seconds, then flushes on pause and close', () => {
  const a = launch();
  a.events.playing();
  a.tick(4.99);
  assert.equal(a.log('listeningProgress').length, 0);
  a.tick(5);
  a.tick(7);
  assert.equal(a.log('listeningProgress').length, 1);
  a.player.action({action: 'pause'});
  a.player.action({action: 'toggle'});
  a.events.playing();
  a.tick(9);
  a.player.action({action: 'close'});
  assert.deepEqual(a.log('listeningProgress').map(m => m.seconds), [5, 7, 9]);
  assert.ok(a.log('listeningProgress').every(m => m.handle === handle(0) && m.duration === 120));
  assert.doesNotMatch(JSON.stringify(a.log('listeningProgress')), /https:|First/);
});

test('streaming resumes the selected track, skips stale positions, and completes the queue once', () => {
  const position = {trackIndex: 1, trackTitle: 'Second', seconds: 33.5};
  const a = launch({position});
  assert.equal(a.audio.currentSrc, tracks[1].url);
  a.events.loadedmetadata();
  a.events.playing();
  assert.equal(a.state().elapsed, 33.5);
  a.events.ended();
  a.events.pagehide();
  assert.equal(a.log('listeningEnded').length, 1);
  assert.equal(a.log('listeningEnded')[0].next, '');
  assert.equal(a.state().status, 'finished');
  assert.equal(launch({position: {...position, trackTitle: 'Changed'}}).state().status, 'error');
});

test('gapless decoded audio schedules the following track and records both transitions', async () => {
  const a = launch({gapless: true});
  await new Promise(setImmediate);
  const [first, next] = a.buffers;
  assert.equal(next.time, first.time + 120);
  a.context.currentTime = first.time + 26;
  a.pulse();
  assert.equal(a.log('listeningProgress')[0].seconds, 26);
  a.context.currentTime = next.time;
  first.node.onended();
  assert.equal(a.log('listeningEnded')[0].next, handle(1));
  assert.equal(a.state().trackIndex, 1);
  a.context.currentTime = next.time + 6;
  a.pulse();
  assert.equal(a.log('listeningProgress').at(-1).handle, handle(1));
  next.node.onended();
  assert.equal(a.log('listeningEnded')[1].next, '');
  assert.equal(a.state().status, 'finished');
});

test('a dismissed card stays dismissed during playback and page close', () => {
  const a = launch();
  a.events.playing();
  a.tick(10);
  a.player.dismissListening('42');
  a.tick(30);
  a.events.ended();
  a.events.playing();
  a.tick(25);
  a.events.pagehide();
  assert.equal(a.log('listeningProgress').length, 1);
});

test('replay after completion can create a new bookmark', () => {
  const a = launch({position:{trackIndex:1,trackTitle:'Second',seconds:60}});
  a.events.playing();
  a.events.ended();
  a.player.action({action:'toggle'});
  a.events.playing();
  a.tick(12);
  assert.equal(a.log('listeningProgress').at(-1).seconds,12);
});

test('codec fallback waits for the matching handle and restores the streaming offset once', () => {
  const a = launch();
  a.events.playing();
  a.tick(18);
  const loads = a.audio.loads;
  a.audio.error = {code: 4};
  a.events.error();
  assert.equal(a.log('forceDecode')[0].handle, handle(0));
  a.host.audioDecodeReady({handle: handle(1)});
  assert.equal(a.audio.loads, loads);
  a.host.audioDecodeReady({handle: handle(0)});
  assert.equal(a.audio.loads, loads + 1);
  a.events.loadedmetadata();
  a.events.playing();
  assert.equal(a.state().elapsed, 18);
  a.audio.error = {code: 3};
  a.events.error();
  assert.equal(a.log('forceDecode').length, 1);
  assert.equal(a.state().status, 'error');
});
