'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const { JSDOM } = require('jsdom');
const script = name => fs.readFileSync(require('node:path').join(__dirname, '../client/federation-' + name + '.js'), 'utf8');
const item = 'a'.repeat(32), alternate = 'b'.repeat(32);
const settle = () => new Promise(resolve => setImmediate(resolve));
function source(id, audio) {
  return { Id: id, RunTimeTicks: 7200e7, DefaultAudioStreamIndex: audio, DefaultSubtitleStreamIndex: audio + 1,
    MediaStreams: [{ Index: audio, Type: 'Audio', Language: 'eng' }, { Index: audio + 1, Type: 'Subtitle', Language: 'spa', IsForced: true }] };
}
async function fixture(t, opts = {}) {
  const dom = new JSDOM('<body><video></video></body>', { runScripts: 'outside-only', pretendToBeVisual: true, url: 'https://example.invalid/web/' });
  t.after(() => dom.window.close());
  const w = dom.window, video = w.document.querySelector('video'), plans = [], starts = [], infos = [], timers = new Map();
  let user = 'viewer', now = 100000, n = 0;
  w.setInterval = () => ++n;
  w.setTimeout = (fn, ms) => { timers.set(++n, { fn, at: now + ms }); return n; };
  w.clearTimeout = id => timers.delete(id);
  w.Date.now = () => now;
  w.requestAnimationFrame = fn => { if (w.document) fn(); };
  async function advance(ms) {
    now += ms;
    for (const [key, timer] of Array.from(timers)) if (timer.at <= now && timers.delete(key)) timer.fn();
    await settle();
  }
  const api = w.ApiClient = {
    getCurrentUserId: () => user, serverId: () => 'home', getCurrentUser: async () => ({ Policy: {} }),
    accessToken: () => 'fixture', serverAddress: () => 'https://example.invalid',
    getPlaybackInfo: async (id, data) => {
      infos.push(data);
      if (data.MediaSourceId === alternate) return { PlaySessionId: 'replacement', MediaSources: [source(alternate, 7)] };
      return { PlaySessionId: 'original', MediaSources: [source(item, 1)] };
    }
  };
  const manager = {
    play: async options => {
      const playback = await api.getPlaybackInfo(options.ids[0], { DeviceProfile: {}, StartTimeTicks: options.startPositionTicks });
      starts.push({ options, playback });
    },
    getCurrentPlayer: () => ({ isLocalPlayer: true }), currentItem: () => ({ Id: item }),
    audioStreamIndex: () => 1, subtitleStreamIndex: () => 2, playMethod: () => opts.method || 'DirectStream'
  };
  if (opts.sdk) {
    const player = { isLocalPlayer: true };
    const media = source(opts.pick || item, 1);
    media.TranscodingSubProtocol = 'hls';
    const guid = item.replace(/(.{8})(.{4})(.{4})(.{4})(.{12})/, '$1-$2-$3-$4-$5');
    media.TranscodingUrl = '/Videos/' + (opts.mode === 'different item' ? alternate : guid) + '/master.m3u8?PlaySessionId=original&TranscodeReasons=' + (opts.reason || 'DirectPlayError');
    const movie = { Id: item, Type: 'Movie', ServerId: 'home' };
    manager.currentItem = () => movie;
    manager.getCurrentPlayer = () => player;
    manager.getPlayerState = () => ({ PlayState: {
      PlaySessionId: 'original', MediaSourceId: media.Id, PlayMethod: opts.method || 'Transcode',
      AudioStreamIndex: 1, SubtitleStreamIndex: 2, SecondarySubtitleStreamIndex: opts.mode === 'secondary' ? 3 : -1
    } });
    manager.currentMediaSource = p => { assert.equal(p, player); return media; };
    manager.playMethod = p => { assert.equal(p, player); return 'Transcode'; };
    manager.getPlaybackInfo = async (current, options) => {
      assert.equal(current.Id, item);
      infos.push(options);
      const next = source(opts.wrongSource ? item : options.mediaSourceId, 7);
      if (opts.wrongLanguage) next.MediaStreams[0].Language = 'fra';
      return { playSessionId: opts.reused ? 'original' : 'replacement', mediaSource: next };
    };
    manager.play = async options => {
      const chosen = options.items[0].PresetMediaSource;
      if (opts.copyQueue) {
        const copy = { ...options.items[0] };
        if (opts.switched) copy.PresetMediaSource = { ...chosen, Id: item };
        manager.currentItem = () => copy;
      }
      starts.push({ id: chosen.Id, ticks: options.startPositionTicks });
    };
  }
  if (opts.state) {
    delete manager.audioStreamIndex; delete manager.subtitleStreamIndex;
    manager.getPlayerState = () => ({ PlayState: opts.state });
  }
  w.fetch = async (url, options) => {
    if (url.endsWith('Playback/Recovery')) {
      const body = JSON.parse(options.body); plans.push(body);
      if (opts.wait) await opts.wait;
      return { ok: !opts.denied && !(body.OfferId && opts.revoked), json: async () => ({ offerId: 'offer', mediaSourceId: alternate, startTimeTicks: body.PositionTicks,
        audioStreamIndex: 7, subtitleStreamIndex: 8, height: 1080, automatic: !!opts.auto }) };
    }
    const result = url.includes('ClientCatalog') ? { items: { [item]: 'Home' } } : {};
    return { ok: true, json: async () => result };
  };
  w.eval(script('adaptive'));
  const Bridge = await w.FederationRecoveryBridge(); new Bridge({ playbackManager: manager });
  w.eval(script('badge')); w.eval(script('badge'));
  await settle(); await settle();
  assert.ok(api.__federationLoadingHook);
  const event = type => video.dispatchEvent(new w.Event(type));
  Object.defineProperties(video, { paused: { value: false, configurable: true }, readyState: { value: 2, configurable: true },
    currentSrc: { value: opts.url || 'https://example.invalid/Videos/' + item + '/stream.mp4' } });
  if (!opts.sdk) await api.getPlaybackInfo(item, { DeviceProfile: {}, MediaSourceId: opts.pick });
  await settle();
  event('playing'); video.currentTime = 123.25; event('timeupdate');
  return { w, api, video, event, advance, plans, starts, infos, switchUser: () => { user = 'other'; },
    resume: () => w.document.querySelector('#federation-recovery button') };
}

test('direct and relayed Web error: one click consumes one fresh negotiation, not the errored timestamp', async t => {
  const h = await fixture(t);
  h.video.currentTime = 0; h.event('error'); h.event('error'); await h.advance(2500);
  assert.equal(h.plans.length, 1);
  assert.equal(h.plans[0].PositionTicks, 1232500000);
  const button = h.resume(); assert.match(button.textContent, /2:03/);
  button.click(); button.click(); await settle();
  assert.equal(h.starts.length, 1); assert.equal(h.starts[0].options.startPositionTicks, 1232500000);
  assert.equal(h.starts[0].playback.MediaSources[0].Id, alternate);
  assert.equal(h.starts[0].playback.PlaySessionId, 'replacement');
  assert.deepEqual([h.infos[1].AudioStreamIndex, h.infos[1].SubtitleStreamIndex], [7, 8]);
  assert.equal(h.infos.length, 2);
  h.event('playing'); h.event('error'); await h.advance(30000);
  assert.equal(h.plans.length, 2); assert.equal(h.plans[1].OfferId, 'offer');
});

test('Web 12 SDK: hard failure survives queued pause and uses one fresh manager negotiation', async t => {
  const h = await fixture(t, { sdk: true, url: 'blob:https://example.invalid/video' });
  h.event('waiting'); await h.advance(18000); assert.equal(h.plans.length, 0);
  Object.defineProperty(h.video, 'paused', { value: true });
  h.event('error'); h.event('pause'); await h.advance(2000);
  assert.equal(h.plans.length, 1); assert.equal(h.plans[0].Slow, false); assert.equal(h.plans[0].WebPlaylist, true);
  h.resume().click(); await settle();
  assert.equal(h.plans.length, 2); assert.equal(h.plans[1].OfferId, 'offer');
  assert.deepEqual(h.starts, [{ id: alternate, ticks: 1232500000 }]);
  assert.equal(h.infos.length, 1);
  assert.equal(h.infos[0].mediaSourceId, alternate);
  assert.equal(h.w.__federationRecoveryManager.currentItem().PresetMediaSource, undefined);
});

test('Web SDK: actual DirectPlay and DirectStream originals keep slow recovery separate from HLS', async t => {
  for (const method of ['DirectPlay', 'DirectStream']) {
    const h = await fixture(t, { sdk: true, method, auto: true });
    h.event('waiting'); await h.advance(15000);
    assert.equal(h.plans[0].Slow, true);
    assert.equal(h.plans[0].WebPlaylist, false);
    assert.deepEqual(h.starts, [{ id: alternate, ticks: 1232500000 }]);
  }
});

test('Web SDK: a refused redemption, stale session or changed negotiation never reaches play()', async t => {
  for (const failure of ['revoked', 'reused', 'wrongSource', 'wrongLanguage']) {
    const h = await fixture(t, { sdk: true, url: 'blob:https://example.invalid/video', [failure]: true });
    h.event('error'); await h.advance(2000);
    h.resume().click(); await settle();
    assert.equal(h.infos.length, 1);
    assert.equal(h.plans.length, failure === 'revoked' ? 2 : 1);
    assert.equal(h.starts.length, 0, failure);
  }
});

test('Web SDK cannot re-arm a dismissed or already launched session on timeupdate', async t => {
  for (const action of ['dismiss', 'resume']) {
    const h = await fixture(t, { sdk: true, url: 'blob:https://example.invalid/video' });
    h.event('error'); await h.advance(2000);
    if (action === 'resume') h.resume().click();
    else h.resume().nextElementSibling.click();
    await settle();
    const count = h.plans.length;
    h.event('playing'); h.video.currentTime = 129; h.event('timeupdate'); h.event('error'); await h.advance(3000);
    assert.equal(h.plans.length, count);
  }
});

test('Web SDK rejects an unrelated playlist and a track change while the offer is pending', async t => {
  for (const mode of ['different item', 'changed track', 'secondary']) {
    const h = await fixture(t, { sdk: true, url: 'blob:https://example.invalid/video', mode });
    h.event('error'); await h.advance(2000);
    if (mode === 'changed track') {
      const m = h.w.__federationRecoveryManager;
      const previous = m.getPlayerState().PlayState;
      m.getPlayerState = () => ({ PlayState: { ...previous, SubtitleStreamIndex: -1 } });
      h.resume().click(); await settle();
    } else assert.equal(h.plans.length, 0);
    assert.equal(h.starts.length, 0);
  }
});

test('Web SDK: arbitrary blobs, actual conversions and explicit selections stay with Web', async t => {
  for (const opts of [{ reason: 'VideoCodecNotSupported' }, { pick: alternate }]) {
    const h = await fixture(t, { sdk: true, url: 'blob:https://example.invalid/video', ...opts });
    h.event('error'); await h.advance(2000); assert.equal(h.plans.length, 0);
  }
});

test('stalls are debounced; sustained starvation auto-recovers only with server permission', async t => {
  const h = await fixture(t, { auto: true, method: 'DirectPlay' });
  h.event('waiting'); await h.advance(10000); assert.equal(h.plans.length, 0);
  h.event('playing'); await h.advance(6000); assert.equal(h.plans.length, 0);
  h.event('stalled'); h.event('waiting'); await h.advance(14500);
  assert.equal(h.starts.length, 1); assert.equal(h.plans[0].Slow, true);
  h.event('waiting'); h.event('error'); await h.advance(60000); assert.equal(h.starts.length, 1);
});

test('no start after delayed revocation, user change, or denial', async t => {
  for (const mode of ['denied', 'revoked', 'switch']) {
    const h = await fixture(t, { [mode]: true });
    h.event('error'); await h.advance(2000);
    if (mode === 'switch') h.switchUser();
    h.resume()?.click(); await settle();
    assert.equal(h.starts.length, 0, mode);
  }
});

test('native retries and real progress during a slow check cancel the old offer', async t => {
  for (const mode of ['retry', 'progress', 'pause']) {
    let release; const wait = new Promise(resolve => { release = resolve; });
    const h = await fixture(t, { wait, auto: true });
    h.event('waiting'); await h.advance(14500);
    if (mode === 'retry') await h.api.getPlaybackInfo(item, { DeviceProfile: {} });
    if (mode === 'pause') { Object.defineProperty(h.video, 'paused', { value: true }); h.event('pause'); }
    if (mode === 'progress') { h.video.currentTime = 126; h.event('timeupdate'); }
    release(); await settle(); assert.equal(h.starts.length, 0, mode);
  }
});

test('explicit choice, HLS/Adaptive, seek, canceled load and completed item never arm a replay', async t => {
  for (const mode of ['pick', 'hls', 'adaptive', 'seek', 'abort', 'ended']) {
    const h = await fixture(t, { pick: mode === 'pick' ? alternate : null,
      url: mode === 'hls' ? 'blob:https://example.invalid/123' : null });
    if (mode === 'adaptive') h.video.parentElement.classList.add('federation-adaptive-surface');
    if (mode === 'seek') h.event('seeking');
    if (mode === 'abort') Object.defineProperty(h.video, 'error', { value: { code: 1 } });
    if (mode === 'ended') h.event('ended');
    h.event('error'); await h.advance(15000); assert.equal(h.plans.length, 0, mode);
  }
});

test('Web reads live Jellyfin PlayState, not only defaults, and refuses an unrelated current session', async t => {
  const state = { PlaySessionId: 'original', MediaSourceId: item, AudioStreamIndex: 1, SubtitleStreamIndex: -1 };
  const h = await fixture(t, { state });
  h.event('error'); await h.advance(2000);
  assert.equal(h.plans[0].SubtitleStreamIndex, -1);
  state.PlaySessionId = 'other'; h.resume().click(); await settle();
  assert.equal(h.starts.length, 0);
});

test('a Web retry with an old timestamp does not consume the confirmed offer', async t => {
  const h = await fixture(t);
  h.event('error'); await h.advance(2000);
  h.w.__federationRecoveryManager.play = async () => h.api.getPlaybackInfo(item, { DeviceProfile: {}, StartTimeTicks: 1 });
  h.resume().click(); await settle();
  assert.equal(h.infos.length, 2);
});

function preparedSource(id) {
  const s = source(id, 1);
  return { ...s, Streams: s.MediaStreams, TimelineName: 'Film', TimelineId: 'evidence', Score: 90 };
}
async function adaptive(t) {
  const dom = new JSDOM('<body></body>', { runScripts: 'outside-only' });
  t.after(() => dom.window.close());
  dom.window.eval(script('adaptive'));
  const Player = await dom.window.FederationAdaptivePlayer();
  const player = new Player({ playbackManager: { getMaxStreamingBitrate: () => 80000000 } });
  player.policy = { currentId: 'a', reference: preparedSource('a'), audio: 1, subtitle: 2, rejected: {} };
  player.active = { video: { currentTime: 0, paused: true }, error: true, confirmed: 91.5, offset: 0 };
  player.sources = async () => [preparedSource('a'), preparedSource('b')];
  return { player, core: dom.window.__federationAdaptiveCore };
}

test('adaptive rejects missing or mismatched provider evidence, pinned starts and pinned mid-play', async t => {
  const { player, core } = await adaptive(t);
  for (const key of ['', 'other']) assert.equal(core.compatible(player.policy.reference, { ...preparedSource('b'), TimelineId: key }, 1, 2), null);
  player.policy.pinned = true;
  const actions = [];
  player.prepare = async next => actions.push(next.Id);
  player.playbackInfo = async id => { actions.push(id); throw new Error(); };
  await player.evaluate(); await assert.rejects(player.recoverStartup(await player.sources(), {}));
  assert.deepEqual(actions, []);
});

test('adaptive fatal error chooses one other host, not same-host quality retries or parallel starts', async t => {
  const { player } = await adaptive(t);
  const actions = [];
  player.prepare = async next => actions.push(next.Id);
  await Promise.all([player.evaluate(), player.evaluate()]);
  await player.evaluate();
  assert.deepEqual(actions, ['b']);
});

test('adaptive startup rechecks membership after buffering and never reuses a session', async t => {
  for (const mode of ['denied', 'same', 'changed']) {
    const { player } = await adaptive(t);
    const opened = [], disposed = [];
    const candidate = preparedSource('b');
    player.api = { getUrl: () => 'https://example.invalid/master.m3u8' };
    player.playbackInfo = async () => ({ MediaSources: [{ ...candidate, TranscodingUrl: 'master.m3u8' }],
      PlaySessionId: mode === 'same' ? 'old' : 'new' });
    player.openSource = async () => { opened.push('b'); return { session: 'new' }; };
    player.disposeSource = e => disposed.push(e.session);
    player.sources = async () => mode === 'denied' ? [] : [{ ...candidate, TimelineId: 'another cut' }];
    await assert.rejects(player.recoverStartup([candidate], { playSessionId: 'old' }), undefined, mode);
    assert.deepEqual(opened, mode === 'same' ? [] : ['b']);
    assert.deepEqual(disposed, mode === 'same' ? [] : ['new']);
  }
});

test('adaptive starvation chooses a lower bitrate ahead of a higher-rated 4K source', async t => {
  const { player } = await adaptive(t);
  player.active.error = false; player.active.video.paused = false;
  player.active.video.buffered = { length: 0 }; player.waitingAt = Date.now() - 15000;
  player.sources = async () => [ { ...preparedSource('a'), Bitrate: 40000000 },
    { ...preparedSource('uhd'), Bitrate: 51000000, Score: 99 }, { ...preparedSource('hd'), Bitrate: 8000000, Score: 74 } ];
  const actions = [];
  player.prepare = async next => actions.push(next.Id);
  await player.evaluate();
  assert.deepEqual(actions, ['hd']);
});

test('adaptive does not start another source after the Web user changes during ranking', async t => {
  const { player } = await adaptive(t);
  let user = 'viewer';
  player.api = { getCurrentUserId: () => user }; player.viewer = user;
  player.sources = async () => { user = 'another'; return [preparedSource('a'), preparedSource('b')]; };
  const actions = [];
  player.prepare = async next => actions.push(next.Id);
  await player.evaluate();
  assert.deepEqual(actions, []);
});

test('adaptive startup has a hard retry budget even on large catalogues', async t => {
  const { player } = await adaptive(t);
  let attempts = 0;
  player.playbackInfo = async () => { attempts++; throw new Error('unavailable'); };
  await assert.rejects(player.recoverStartup(['b','c','d','e'].map(preparedSource), {}));
  assert.equal(attempts, 2);
});

test('slow seeks show only the latest target and disappear on resume or abandonment', async t => {
  const h = await fixture(t, { sdk: true, method: 'DirectPlay' });
  const label = () => h.w.document.getElementById('federation-seek');
  Object.defineProperty(h.video, 'seeking', { value: true });
  h.event('seeking');
  await h.advance(350);
  assert.equal(label(), null);
  h.event('seeked');
  await h.advance(1000);
  assert.equal(label(), null);
  h.video.currentTime = 3670;
  h.event('seeking');
  await h.advance(950);
  assert.equal(label()?.textContent, 'Seeking to 1:01:10');
  h.video.currentTime = 35;
  h.event('seeking');
  assert.equal(label()?.textContent, 'Seeking to 0:35');
  h.event('playing');
  assert.equal(label(), null);
  h.event('seeking');
  h.event('emptied');
  await h.advance(1000);
  assert.equal(label(), null);
  assert.equal(h.plans.length, 0);
});

test('manual Web picker uses the exact selector once and preserves audio, subtitles and resume', async t => {
  const h = await fixture(t, { sdk: true });
  const manager = h.w.__federationRecoveryManager;
  const row = { Id: item, ServerId: 'home', MediaSources: [{ Id: alternate, Type: 'Grouping' }] };
  const options = { items: [row], mediaSourceId: alternate, audioStreamIndex: 7, subtitleStreamIndex: 8, startPositionTicks: 234000000 };
  await manager.play(options);
  assert.deepEqual(h.starts, [{ id: alternate, ticks: 234000000 }]);
  assert.equal(h.infos.length, 1);
  assert.equal(h.infos[0].audioStreamIndex, 7);
  assert.equal(h.infos[0].subtitleStreamIndex, 8);
  assert.equal(row.PresetMediaSource, undefined);
  assert.equal(options.mediaSourceId, alternate);
  assert.equal(h.plans.length, 0);
});

test('manual Web picker refuses a different source or a user change while opening', async t => {
  const choice = { items: [{ Id: item, ServerId: 'home', MediaSources: [{ Id: alternate, Type: 'Grouping' }] }], mediaSourceId: alternate };
  for (const wrongSource of [true, false]) {
    const h = await fixture(t, { sdk: true, wrongSource });
    const opening = h.w.__federationRecoveryManager.play(choice);
    if (!wrongSource) h.switchUser();
    await assert.rejects(opening, /no longer available/);
    assert.equal(h.starts.length, 0);
  }
});


test('a copied queue row releases its one-play preset without changing a later selection', async t => {
  for (const switched of [false, true]) {
    const h = await fixture(t, { sdk: true, copyQueue: true, switched });
    const manager = h.w.__federationRecoveryManager;
    const row = { Id: item, ServerId: 'home', MediaSources: [{ Id: alternate, Type: 'Grouping' }] };
    await manager.play({ items: [row], mediaSourceId: alternate });
    const active = manager.currentItem(manager.getCurrentPlayer());
    assert.equal(active.PresetMediaSource?.Id, switched ? item : undefined);
  }
});
