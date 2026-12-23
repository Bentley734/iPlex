// Exercises the shipped player bridge with no browser, server or codec dependencies.
const {test} = require('node:test');
const assert = require('node:assert/strict');
const vm = require('node:vm');
const {readFileSync} = require('node:fs');
const {join} = require('node:path');
const script = readFileSync(join(__dirname, '../Web/video.js'), 'utf8');
const url = 'https://media.musicroom.invalid/video/' + 'a'.repeat(32);
const movie = {key:'1', type:'movie', title:'Film', duration:3600, seconds:601, updatedAt:101};
const episode = {key:'2', type:'episode', series:'Show', title:'Pilot', subtitle:'S1 E1', duration:1200, seconds:40};

class Element {
  constructor(id) {
    this.id = id;
    this.children = [];
    this.events = {};
    this.dataset = {};
    this.value = '';
    this.classList = {toggle() {},remove() {}};
    this.textTracks = {length:0, addEventListener() {}};
  }
  setAttribute(name, value) { this[name] = value; }
  removeAttribute(name) { delete this[name]; }
  getAttribute(name) { return this[name]; }
  toggleAttribute(name, on) { if (on) this[name] = ''; else delete this[name]; }
  getBoundingClientRect() { return this.bounds || {left:220,top:10,width:760,height:630}; }
  contains(node) { return this.children.includes(node); }
  querySelector() { return new Element(); }
  querySelectorAll() { return []; }
  addEventListener(name, fn) { this.events[name] = fn; }
  append(...items) { this.children.push(...items); }
  replaceChildren(...items) { this.children = items; }
  showModal() { this.open = true; }
  close() { this.open = false; this.events.close?.(); }
  pause() { this.paused = true; }
  play() { this.paused = false; return Promise.resolve(); }
  canPlayType() { return 'probably'; }
  load() { this.currentTime = this.readyState = this.videoWidth = this.videoHeight = 0; }
  focus() {}
}

function setup(initialSection) {
  const nodes = new Map(), messages = [], prefs = new Map(), events = {};
  if (initialSection) prefs.set('musicroom-last-video-section', initialSection);
  const get = id => {
    if (!nodes.has(id)) nodes.set(id, new Element(id));
    return nodes.get(id);
  };
  const root = {
    innerWidth:1000, innerHeight:700,
    document:{querySelector:() => [...nodes.values()].find(node => node.open), getElementById:get, createElement:() => new Element(), documentElement:new Element(), addEventListener() {}},
    chrome:{webview:{postMessage:message => messages.push(message)}},
    addEventListener(name, callback) { events[name] = callback; }, interfaceMotion:{show() {}}, windowsPlayback:{action() {}},
    localStorage:{getItem:key => prefs.get(key) ?? null, setItem:(key,value) => prefs.set(key,value), removeItem:key => prefs.delete(key)},
    Option:class {}, ResizeObserver:class {observe() {}}, MutationObserver:class {observe() {}},
    clearInterval() {}, clearTimeout() {}, setTimeout() {}, setInterval() {}
  };
  root.window = root;
  vm.runInNewContext(script, root);
  const last = action => messages.findLast(msg => msg.action === action);
  root.plexVideoState({serverId:'s1',videoLibraries:[
    {type:'movie',id:'10'}, {type:'movie',id:'11'}, {type:'show',id:'12'}
  ]});
  const snapshots = (records,plex) => root.plexVideoWatchState({id:last('videoWatchState').id, records, plex});
  const cards = () => get('continue-video-items').children.map(wrapper => wrapper.children[0]);
  function play(row, native = true) {
    cards()[0].onclick();
    const id = last('videoPlay').id;
    root.plexVideoSource({id, hls:url, watch:row, direct:[{url, index:0, mime:'video/mp4', canNative:native}]});
    return id;
  }
  return {root, get, messages, last, snapshots, cards, play, events, prefs};
}

test('iStream works without Plex, remembers navigation and yields its panel to dialogs and other sections', () => {
  const {root,get,last,events,prefs} = setup('istream');
  root.plexVideoState({});
  events.DOMContentLoaded();
  assert.equal(get('istream')['aria-pressed'], 'true');
  assert.equal(get('music')['aria-pressed'], 'false');
  assert.equal(get('music-sections').hidden, true);
  assert.equal(get('istream-panel').hidden, false);
  assert.equal(last('iStreamPanel').left, 2200);
  assert.equal(last('iStreamPanel').height, 9000);
  get('settings-page').showModal();
  events.resize();
  assert.equal(last('iStreamPanel').visible, false);
  get('settings-page').close();
  get('istream-panel').bounds = {left:0, top:10, width:980, height:630};
  events.resize();
  assert.equal(last('iStreamPanel').width, 9800);
  assert.equal(last('iStreamPanel').visible, true);
  get('downloads').onclick();
  assert.equal(last('iStreamPanel').visible, false);
  assert.equal(get('istream-panel').hidden, true);
  get('istream').onclick();
  assert.equal(prefs.get('musicroom-last-video-section'), 'istream');
  assert.equal(get('downloads-panel').hidden, true);
  prefs.set('musicroom-video-library.s1.show', '9');
  prefs.set('musicroom-video-library.s1.movie', '11');
  root.plexVideoState({serverId:'s1',videoLibraries:[{type:'show',id:'9'}]});
  assert.equal(last('iStreamPanel').show, '9');
  assert.equal(last('iStreamPanel').movie, '11');
  root.plexVideoState({serverId:'s2',videoLibraries:[{type:'show',id:'3'}]});
  assert.equal(last('iStreamPanel').show, '');
  assert.equal(last('iStreamPanel').movie, '');
  assert.equal(get('istream')['aria-pressed'], 'true');
  get('television').onclick();
  assert.equal(last('iStreamPanel').visible, false);
  assert.equal(get('television')['aria-pressed'], 'true');
  get('istream').onclick();
  get('music').onclick();
  assert.equal(last('iStreamPanel').visible, false);
  assert.equal(get('music-sections').hidden, false);
  assert.equal(prefs.has('musicroom-last-video-section'), false);
});

test('Movies and TV resume independently, ignore stale scope responses, and sort by most recent position', () => {
  const {root,get,last,snapshots,cards,play} = setup();
  get('movies').onclick();
  const first = last('videoWatchState');
  snapshots([{...movie, updatedAt:99, seconds:900}], [movie, {...movie,key:'3',updatedAt:100},episode]);
  assert.equal(cards().length, 2);
  assert.equal(cards()[0].dataset.item, '1');
  assert.match(cards()[0]['aria-label'], /Film.*Resume at 10:01/);
  assert.equal(cards()[0].children.find(el => el.className === 'video-resume-progress').value, 601);
  assert.equal(last('videoWatchUpdate'), undefined);
  get('video-library').value = '11';
  get('video-library').onchange();
  assert.equal(last('videoWatchState').library,'11');
  root.plexVideoWatchState({id:first.id,records:[movie]});
  assert.equal(cards().length,0);
  get('television').onclick();
  snapshots([], [episode]);
  assert.match(cards()[0]['aria-label'], /Show.*S1 E1.*Pilot.*0:40/);
  play(episode);
  assert.equal(last('videoPlay').library, '12');
  assert.equal(last('videoNative').resume,40);
});

test('Local watched state, rewinds, new Plex progress and stale native close callbacks', () => {
  const {root,get,last,snapshots,cards,play,messages} = setup();
  get('movies').onclick();
  snapshots([{...movie,watched:true,seconds:0,updatedAt:105}], [movie]);
  assert.equal(get('continue-video').hidden,true);
  snapshots(undefined, [{...movie,updatedAt:106}]);
  assert.equal(cards().length,1);
  const id = play({...movie, updatedAt:107, seconds:210});
  assert.equal(last('videoNative').resume, 210);
  root.plexNativeVideo({id,result:'progress',seconds:25});
  assert.equal(last('videoWatchUpdate').seconds,25);
  root.plexNativeVideo({id,result:'paused',seconds:2});
  assert.equal(last('videoWatchUpdate').explicitlyUnwatched,true);
  root.plexNativeVideo({id,result:'ended'});
  assert.equal(last('videoWatchUpdate').watched,true);
  root.plexNativeVideo({id,result:'closed',seconds:3600});
  assert.equal(last('videoWatchUpdate').watched,true);
  const count = messages.length;
  root.plexNativeVideo({id,result:'progress',seconds:64});
  assert.equal(messages.length,count);
});

test('Removing a card dismisses only that item, ignores stale remote data and accepts a later replay', () => {
  const {root,get,last,snapshots,cards} = setup();
  get('movies').onclick();
  const old = last('videoWatchState').id;
  snapshots([movie],[]);
  const remove = get('continue-video-items').children[0].children[1];
  assert.equal(remove.className,'listen-forget');
  assert.match(remove['aria-label'],/Remove Film from Continue Watching/);
  remove.onclick();
  const message = last('videoWatchClear');
  assert.equal(message.item,'1');
  assert.equal(message.dismiss,true);
  assert.equal(message.explicitlyUnwatched,false);
  assert.equal(last('videoPlay'),undefined);
  assert.equal(get('continue-video').hidden,true);
  root.plexVideoWatchState({id:old,plex:[movie]});
  assert.equal(get('continue-video').hidden,true);
  root.plexVideoWatchState({id:message.id, records:[{...movie,seconds:0,dismissed:true,updatedAt:120}]});
  get('video-retry').onclick();
  snapshots(undefined,[movie]);
  assert.equal(get('continue-video').hidden,true);
  snapshots(undefined,[{...movie, updatedAt:121, seconds:99}]);
  assert.equal(get('continue-video').hidden,false);
  assert.match(cards()[0]['aria-label'],/1:39/);
});

test('Picture in Picture keeps the original scope while browsing another library', () => {
  const {root,get,last,snapshots,cards,play} = setup();
  get('television').onclick();
  snapshots([episode],[]);
  const id = play(episode);
  root.plexNativeFloating(true);
  assert.equal(get('video-dialog').open,false);
  get('movies').onclick();
  snapshots([movie],[]);
  root.plexNativeVideo({id,result:'progress',seconds:111});
  assert.equal(last('videoWatchUpdate').library,'12');
  assert.equal(last('videoWatchUpdate').item,'2');
  assert.equal(cards().length,1);
  assert.equal(cards()[0].dataset.item,'1');
  root.plexNativeFloating(false);
  assert.equal(get('video-dialog').open,true);
  root.plexNativeVideo({id,result:'closed',seconds:114});
  assert.equal(last('videoWatchUpdate').seconds,114);
  assert.equal(last('videoWatchState').library,'10');
});

test('WebView PiP starts at the intrinsic size and only refits when the aspect ratio changes', () => {
  const {root,get,last,messages,snapshots,play} = setup();
  get('movies').onclick();
  snapshots([movie],[]);
  const id = play(movie);
  root.plexNativeVideo({id,result:'failed'});
  const video = get('video-player');
  Object.assign(video,{readyState:1,videoWidth:1920,videoHeight:800});
  video.events.loadedmetadata();
  video.events.resize();
  assert.equal(last('videoPipSize'),undefined);
  get('video-pip').onclick();
  assert.deepEqual({...last('videoDisplay')},{action:'videoDisplay',mode:'floating',width:1920,height:800});
  root.plexVideoDisplay('floating');
  Object.assign(video,{videoWidth:960,videoHeight:400});
  video.events.resize();
  assert.equal(last('videoPipSize'),undefined);
  Object.assign(video,{videoWidth:540,videoHeight:960});
  video.events.resize();
  video.events.loadedmetadata();
  assert.deepEqual({...last('videoPipSize')},{action:'videoPipSize',width:540,height:960});
  assert.equal(messages.filter(x => x.action === 'videoPipSize').length,1);
  get('video-restore').onclick();
  assert.deepEqual({...last('videoDisplay')},{action:'videoDisplay',mode:'inline'});
  root.plexVideoDisplay('inline');
  Object.assign(video,{videoWidth:800,videoHeight:600});
  video.events.resize();
  assert.equal(last('videoPipSize').width,540);
});

test('WebView PiP handles delayed metadata including the interval before host confirmation', () => {
  for (const confirmFirst of [false,true]) {
    const {root,get,last,snapshots,play} = setup();
    get('movies').onclick();
    snapshots([movie],[]);
    play(movie,false);
    const video = get('video-player');
    get('video-pip').onclick();
    assert.deepEqual({...last('videoDisplay')},{action:'videoDisplay',mode:'floating',width:0,height:0});
    if (confirmFirst) root.plexVideoDisplay('floating');
    video.events.resize();
    assert.equal(last('videoPipSize'),undefined);
    Object.assign(video,{readyState:1,videoWidth:640,videoHeight:480});
    video.events.loadedmetadata();
    if (!confirmFirst) {
      assert.equal(last('videoPipSize'),undefined);
      root.plexVideoDisplay('floating');
    }
    assert.deepEqual({...last('videoPipSize')},{action:'videoPipSize',width:640,height:480});
  }
});

test('WebView PiP rejects stale dimensions from replaced, hidden, native or closed playback', () => {
  const {root,get,last,snapshots,play} = setup();
  get('movies').onclick();
  snapshots([movie],[]);
  play(movie,false);
  const video = get('video-player');
  get('video-pip').onclick();
  root.plexVideoDisplay('floating');
  Object.assign(video,{readyState:1,videoWidth:800,videoHeight:600,currentSrc:url + 'old'});
  video.events.resize();
  video.currentSrc = url;
  video.hidden = true;
  video.events.loadedmetadata();
  assert.equal(last('videoPipSize'),undefined);
  get('video-version').onchange();
  const id = last('videoPlay').id;
  root.plexVideoSource({id, hls:url, direct:[{url,index:0,mime:'video/mp4',canNative:true}]});
  Object.assign(video,{readyState:1,videoWidth:800,videoHeight:600,hidden:false,currentSrc:''});
  video.events.resize();
  assert.equal(last('videoPipSize'),undefined);
  get('video-dialog').close();
  video.events.resize();
  assert.equal(last('videoPipSize'),undefined);
});

test('Direct WebView fallback seeks before saving, reports pauses and keeps a manual watched mark', () => {
  const {root,get,last,snapshots,play} = setup();
  get('movies').onclick();
  snapshots([], [movie]);
  const id = play(movie);
  root.plexNativeVideo({id,result:'failed'});
  const video = get('video-player');
  assert.equal(video.src,url);
  video.events.pause();
  assert.equal(last('videoWatchUpdate'),undefined);
  video.readyState = 1;
  video.duration = 3600;
  video.events.loadedmetadata();
  assert.equal(video.currentTime,movie.seconds);
  video.events.seeked();
  video.currentTime = 704;
  video.events.pause();
  assert.equal(last('videoWatchUpdate').seconds,704);
  assert.equal(last('videoWatchUpdate').state,'paused');
  get('video-watch-toggle').onclick();
  get('video-dialog').close();
  assert.equal(last('videoWatchUpdate').watched,true);
});
