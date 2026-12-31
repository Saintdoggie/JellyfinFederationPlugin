'use strict';

const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const test = require('node:test');
const { JSDOM } = require('jsdom');

const root = path.resolve(__dirname, '../..');
// The source extractors below use LF boundaries, including on Windows checkouts.
const badgeScript = fs.readFileSync(path.join(root, 'Web/client/federation-badge.js'), 'utf8').replace(/\r\n/g, '\n');
const configPage = fs.readFileSync(path.join(root, 'Web/admin/configPage.html'), 'utf8').replace(/\r\n/g, '\n');
const plexPage = fs.readFileSync(path.join(root, 'Plex/Web/admin/plexPage.html'), 'utf8');
const itemId = '11111111111111111111111111111111';

function settle() {
  return new Promise((resolve) => setTimeout(resolve, 0));
}

function makeWindow(isAdmin, showCloudBadge = true, serverAddress = null) {
  const dom = new JSDOM(
    '<!doctype html><html><head></head><body>'
      + '<div class="card" data-id="' + itemId + '"><div class="cardScalable"><div class="cardImageContainer"></div></div><div class="cardText"></div></div>'
      + '<div class="itemMiscInfo-primary"></div><button class="btnMoreCommands"></button><div class="actionSheetScroller"></div>'
      + '</body></html>',
    { runScripts: 'outside-only', url: 'http://localhost/web/index.html#!/details?id=' + itemId }
  );
  const calls = [];
  const requests = [];
  const intervals = [];
  let badgeEnabled = showCloudBadge;
  dom.window.ApiClient = {
    getCurrentUser: () => Promise.resolve({ Policy: { IsAdministrator: isAdmin } }),
    ...(serverAddress ? { serverAddress: () => serverAddress } : {}),
    accessToken: () => 'test-token'
  };
  dom.window.fetch = (url, options) => {
    requests.push({ url: String(url), options });
    calls.push(String(url));
    let data = {};
    if (String(url).includes('ClientCatalog')) data = { items: { [itemId]: 'Friend' }, unavailableIds: [] };
    if (String(url).includes('ClientSettings')) data = { showFederatedCloudBadges: badgeEnabled };
    if (String(url).includes('DisabledIds') || String(url).endsWith('/Downloads')) data = [];
    return Promise.resolve({ ok: true, json: () => Promise.resolve(data) });
  };
  dom.window.setInterval = (callback) => {
    intervals.push(callback);
    return intervals.length;
  };
  dom.window.requestAnimationFrame = (callback) => dom.window.setTimeout(callback, 0);
  dom.window.eval(badgeScript);
  return {
    dom,
    calls,
    requests,
    intervals,
    setCloudBadge: (enabled) => { badgeEnabled = enabled; }
  };
}

const localItemId = '22222222222222222222222222222222';

function makeLibraryWindow() {
  const calls = [];
  const requests = [];
  const intervals = [];
  const getItemsCalls = [];
  const itemId = '11111111111111111111111111111111';
  const localItemId = '22222222222222222222222222222222';
  const dom = new JSDOM(
    '<!doctype html><html><head></head><body>'
      + '<div class="page libraryPage">'
      + '<div class="itemsViewSettingsContainer"><button class="btnFilter">Filter</button></div>'
      + '<div class="itemsContainer">'
      + '<div class="card" data-id="' + itemId + '"><div class="cardImageContainer"></div></div>'
      + '<div class="card" data-id="' + localItemId + '"><div class="cardImageContainer"></div></div>'
      + '</div></div></body></html>',
    { runScripts: 'outside-only', url: 'http://localhost/web/index.html#!/movies.html?tab=0' }
  );
  dom.window.ApiClient = {
    getCurrentUser: () => Promise.resolve({ Policy: { IsAdministrator: false } }),
    accessToken: () => 'test-token',
    getItems: (userId, options) => {
      getItemsCalls.push(options || {});
      return Promise.resolve({ Items: [] });
    }
  };
  dom.window.fetch = (url, options) => {
    requests.push({ url: String(url), options });
    calls.push(String(url));
    let data = {};
    if (String(url).includes('ClientCatalog')) data = { items: { [itemId]: 'Friend' }, unavailableIds: [] };
    if (String(url).includes('ClientSettings')) data = { showFederatedCloudBadges: true };
    return Promise.resolve({ ok: true, json: () => Promise.resolve(data) });
  };
  dom.window.setInterval = (callback) => {
    intervals.push(callback);
    return intervals.length;
  };
  dom.window.requestAnimationFrame = (callback) => dom.window.setTimeout(callback, 0);
  try {
    dom.window.sessionStorage.clear();
  } catch (e) { /* jsdom storage may already be empty */ }
  dom.window.eval(badgeScript);
  return { dom, calls, requests, intervals, getItemsCalls };
}

test('badge styling is solid and crisp, with no gradients', () => {
  const styleBlock = badgeScript.match(/\.federation-badge-corner\{[^}]+\}/);
  assert.ok(styleBlock, 'federation-badge-corner rule not found');
  assert.equal(styleBlock[0].includes('linear-gradient'), false);
  assert.equal(styleBlock[0].includes('radial-gradient'), false);
  assert.equal(styleBlock[0].includes('backdrop-filter'), false);
  // Solid backing plate and hairline border, both from the theme tokens.
  assert.match(styleBlock[0], /background:var\(--fed-osd-surface\);/);
  assert.match(styleBlock[0], /border:1px solid var\(--fed-osd-border\);/);
  assert.equal(badgeScript.slice(0, badgeScript.indexOf('.federation-download-ring')).includes('gradient'), false);
});

test('federated copies use one Video dropdown and keep native audio, subtitles and mediaSourceId wiring', async () => {
  const { dom } = makeWindow(false);
  await settle();
  await settle();
  const doc = dom.window.document;
  const best = '33333333333333333333333333333333';
  const lower = '44444444444444444444444444444444';
  const form = doc.createElement('form');
  form.className = 'trackSelections';
  form.innerHTML = '<div class="selectSourceContainer"><select class="selectSource">'
    + '<option value="' + best + '">2160p · 45.2 Mbps · HEVC · VPS</option>'
    + '<option value="' + lower + '">1080p · 8 Mbps · H264 · LOCAL</option>'
    + '</select></div>'
    + '<div class="selectVideoContainer"><select class="selectVideo" disabled><option>2160p HEVC SDR</option></select></div>'
    + '<select class="selectAudio"><option>English - Dolby Digital+ - 5.1</option></select>'
    + '<select class="selectSubtitles"><option>Off</option></select>';
  doc.body.appendChild(form);
  const source = form.querySelector('.selectSource');
  const video = form.querySelector('.selectVideo');
  const audio = form.querySelector('.selectAudio');
  const subtitles = form.querySelector('.selectSubtitles');
  let sourceChanges = 0;
  source.addEventListener('change', () => {
    sourceChanges += 1;
    // This is jellyfin-web's native selectSource contract: all track lists are
    // rebuilt for the selected source before PlaybackInfo sends its id.
    audio.innerHTML = '<option>Commentary</option>';
    subtitles.innerHTML = '<option>English</option>';
    video.innerHTML = '<option>' + (source.value === best ? '2160p HEVC' : '1080p H264') + '</option>';
    video.setAttribute('disabled', 'disabled');
  });
  await settle();
  await settle();

  assert.ok(form.querySelector('.selectSourceContainer').classList.contains('hide'), 'the duplicate Version row is hidden');
  assert.equal(video.disabled, false);
  assert.deepEqual(Array.from(video.options, option => option.textContent), [
    '2160p · 45.2 Mbps · HEVC · VPS',
    '1080p · 8 Mbps · H264 · LOCAL'
  ], 'the higher-quality linked copy is first');
  assert.equal(video.value, best);
  assert.equal(video.getAttribute('data-federation-copy-picker'), '1');
  assert.equal(form.querySelector('.federation-version-count').textContent, '2 versions');
  const summary = form.querySelector('.federation-copy-summary');
  assert.equal(summary.previousElementSibling.className, 'selectVideoContainer');
  assert.equal(summary.querySelector('span').textContent, '2160p · 45.2 Mbps · HEVC · VPS');

  video.value = lower;
  video.dispatchEvent(new dom.window.Event('change', { bubbles: true }));
  await settle();
  await settle();
  assert.equal(sourceChanges, 1, 'one selection crosses the native boundary once');
  assert.equal(form.querySelectorAll('.federation-copy-summary').length, 1);
  assert.equal(summary.querySelector('span').textContent, '1080p · 8 Mbps · H264 · LOCAL');
  assert.match(summary.querySelector('small').textContent, /2 of 2/);
  assert.equal(source.value, lower, 'Jellyfin receives the exact lower-copy mediaSourceId');
  assert.equal(audio.textContent, 'Commentary');
  assert.equal(subtitles.textContent, 'English');
  assert.equal(video.value, lower, 'the re-render preserves the visible copy choice');
  assert.equal(video.options.length, 2, 'the Video choices survive the native track refresh');
  assert.equal(video.disabled, false);
  dom.window.close();
});

test('Auto is selectable but does not inflate the file count or shift manual version numbers', async () => {
  const { dom } = makeWindow(false);
  const doc = dom.window.document;
  const form = doc.createElement('form');
  form.className = 'trackSelections';
  form.innerHTML = '<div class="selectSourceContainer"><select class="selectSource">'
    + '<option value="automatic">Auto</option>'
    + '<option value="one">720p · H264 · A</option><option value="two">480p · H264 · B</option>'
    + '</select></div><div class="selectVideoContainer"><select class="selectVideo" disabled></select></div>';
  doc.body.appendChild(form);
  await settle();
  await settle();
  const video = form.querySelector('.selectVideo');
  const text = () => form.querySelector('.federation-copy-summary small').textContent;
  assert.equal(form.querySelector('.federation-version-count').textContent, '2 versions');
  assert.equal(video.value, 'automatic');
  assert.equal(text(), '2 versions available');
  for (const [id, n] of [['one', 1], ['two', 2]]) {
    video.value = id;
    video.dispatchEvent(new dom.window.Event('change', { bubbles: true }));
    assert.equal(form.querySelector('.selectSource').value, id);
    assert.equal(text(), 'Selected version · ' + n + ' of 2');
  }
  dom.window.close();
});

test('ordinary local native version pickers stay unchanged', async () => {
  const { dom } = makeWindow(false);
  await settle();
  await settle();
  const doc = dom.window.document;
  const form = doc.createElement('form');
  form.className = 'trackSelections';
  form.innerHTML = '<div class="selectSourceContainer"><select class="selectSource">'
    + '<option value="44444444444444444444444444444444">The Movie</option>'
    + '<option value="55555555555555555555555555555555">The Movie - Extended</option></select></div>'
    + '<select class="selectVideo" disabled><option>1080p H264</option></select>';
  doc.body.appendChild(form);
  await settle();
  await settle();
  const video = form.querySelector('.selectVideo');
  assert.equal(video.getAttribute('data-federation-copy-picker'), null);
  assert.equal(form.querySelector('.federation-copy-summary'), null);
  assert.equal(video.disabled, true);
  assert.equal(video.options.length, 1);
  assert.equal(form.querySelector('.selectSourceContainer').classList.contains('hide'), false);
  dom.window.close();
});

test('cloud badge is anchored to artwork rather than the outer card', async () => {
  const { dom } = makeWindow(false);
  await settle();
  await settle();
  const image = dom.window.document.querySelector('.cardImageContainer');
  assert.ok(image.querySelector(':scope > .federation-badge-corner'));
  assert.equal(dom.window.document.querySelector('.card > .federation-badge-corner'), null);
  dom.window.close();
});

test('cloud badge can be disabled without disabling federated item discovery', async () => {
  const { dom } = makeWindow(false, false);
  await settle();
  await settle();
  assert.equal(dom.window.document.querySelector('.federation-badge-corner'), null);
  assert.equal(dom.window.document.querySelector('.card').getAttribute('data-federation-badge'), '0');
  dom.window.close();
});

test('cloud badge setting reconciles existing cards without a page reload', async () => {
  const { dom, intervals, setCloudBadge } = makeWindow(false, false);
  await settle();
  await settle();
  const card = dom.window.document.querySelector('.card');
  assert.equal(dom.window.document.querySelector('.federation-badge-corner'), null);

  setCloudBadge(true);
  await intervals[1]();
  await settle();
  await settle();
  assert.ok(dom.window.document.querySelector('.federation-badge-corner'));
  assert.equal(card.getAttribute('data-federation-badge'), '1');

  setCloudBadge(false);
  await intervals[1]();
  await settle();
  await settle();
  assert.equal(dom.window.document.querySelector('.federation-badge-corner'), null);
  assert.equal(card.getAttribute('data-federation-badge'), '0');
  dom.window.close();
});

test('repeated SPA mutations keep exactly one badge and one source label', async () => {
  const { dom } = makeWindow(false);
  await settle();
  await settle();
  const document = dom.window.document;
  const card = document.querySelector('.card');
  card.appendChild(document.createElement('span'));
  card.setAttribute('data-refresh', '1');
  await settle();
  await settle();

  assert.equal(document.querySelectorAll('.federation-badge-corner').length, 1);
  assert.equal(document.querySelectorAll('.federation-source-tag').length, 1);
  dom.window.close();
});

test('ordinary viewers never poll admin-only download or sharing state', async () => {
  const { dom, calls, requests } = makeWindow(false);
  await settle();
  await settle();
  assert.equal(calls.some((url) => url.endsWith('/Downloads')), false);
  assert.equal(calls.some((url) => url.includes('Sharing/DisabledIds')), false);
  const federated = requests.find((r) => String(r.url).includes('/ClientCatalog'));
  assert.ok(federated);
  assert.equal(federated.options.headers.Authorization, 'MediaBrowser Token="test-token"');
  dom.window.close();
});

test('inventory map endpoints require a Jellyfin login', () => {
  const controller = fs.readFileSync(path.join(root, 'Configuration/FederationPluginController.cs'), 'utf8');
  const federated = controller.match(/\[HttpGet\("FederatedIds"\)\][\s\S]*?public ActionResult<object> GetFederatedIds\(/);
  assert.ok(federated, 'GetFederatedIds not found');
  assert.match(federated[0], /\[Authorize\]/);
  assert.doesNotMatch(federated[0], /AllowAnonymous/);
  assert.doesNotMatch(federated[0], /RequiresElevation/);

  const catalog = controller.match(/\[HttpGet\("ClientCatalog"\)\][\s\S]*?public ActionResult<object> GetClientCatalog\(/);
  assert.ok(catalog, 'GetClientCatalog not found');
  assert.match(catalog[0], /\[Authorize\]/);
  assert.doesNotMatch(catalog[0], /AllowAnonymous/);

  const disabled = controller.match(/\[HttpGet\("Sharing\/DisabledIds"\)\][\s\S]*?public ActionResult<object> GetGloballyDisabledIds\(/);
  assert.ok(disabled, 'GetGloballyDisabledIds not found');
  assert.match(disabled[0], /\[Authorize\(Policy = "RequiresElevation"\)\]/);
  assert.doesNotMatch(disabled[0], /AllowAnonymous/);
});

test('a separately hosted client sends federation requests to its configured server and base path', async () => {
  const { dom, calls } = makeWindow(true, true, 'https://media.example/jellyfin/');
  await settle();
  await settle();
  assert.ok(calls.length >= 3);
  assert.ok(calls.every(url => url.startsWith('https://media.example/jellyfin/Plugins/Federation/')));
  dom.window.close();
});

test('admin action sheet offers download to this server for federated items', async () => {
  const { dom } = makeWindow(true);
  await settle();
  await settle();
  dom.window.document.querySelector('.btnMoreCommands').click();
  await settle();
  await settle();
  const labels = [...dom.window.document.querySelectorAll('.federation-actionsheet-item')].map((btn) => btn.textContent.trim());
  assert.ok(labels.includes('Download to this server'));
  // Device downloads are jellyfin-web's own Download entry now (CanDownload).
  assert.equal(labels.includes('Download to device'), false);
  assert.equal(labels.includes('Cancel server download'), false);
  assert.ok(badgeScript.includes("federationFetch('/Plugins/Federation/Download'"));
  assert.equal(badgeScript.includes('temporarily disabled'), false);
  dom.window.close();
});

test('injected action buttons have independent SVG icons and accessible text', async () => {
  const { dom } = makeWindow(true);
  await settle();
  await settle();
  dom.window.document.querySelector('.btnMoreCommands').click();
  await settle();
  await settle();
  const buttons = [...dom.window.document.querySelectorAll('.federation-actionsheet-item')];
  assert.ok(buttons.length > 0);
  buttons.forEach(button => {
    assert.equal(button.querySelector('.federation-action-icon svg')?.getAttribute('viewBox'), '0 0 24 24');
    assert.equal(button.querySelector('.material-icons'), null);
    assert.ok(button.textContent.trim().length > 0);
  });
  dom.window.close();
});

test('library origin tabs list this server and each federated friend', async () => {
  const { dom } = makeLibraryWindow();
  await settle();
  await settle();
  const tabs = [...dom.window.document.querySelectorAll('.federation-origin-tab')].map((tab) => tab.textContent.trim());
  assert.deepEqual(tabs, ['All', 'This server', 'Friend']);
  assert.equal(dom.window.document.querySelector('.federation-origin-filter').getAttribute('role'), 'tablist');
  assert.equal(dom.window.document.querySelector('.federation-origin-tab[aria-selected="true"]').textContent.trim(), 'All');
  dom.window.close();
});

test('this-server origin tab hides federated cards and tags item queries', async () => {
  const { dom, getItemsCalls, calls } = makeLibraryWindow();
  await settle();
  await settle();
  const friendCard = dom.window.document.querySelector('.card[data-id="' + itemId + '"]');
  const localCard = dom.window.document.querySelector('.card[data-id="' + localItemId + '"]');
  const thisServer = [...dom.window.document.querySelectorAll('.federation-origin-tab')].find((tab) => tab.textContent.trim() === 'This server');
  thisServer.click();
  await settle();
  await settle();
  assert.equal(friendCard.classList.contains('federation-origin-hidden'), true);
  assert.equal(localCard.classList.contains('federation-origin-hidden'), false);
  assert.equal(dom.window.document.querySelector('.federation-origin-tab[aria-selected="true"]').textContent.trim(), 'This server');
  await dom.window.fetch('/Users/abc/Items?ParentId=1');
  assert.ok(calls.some((url) => url.includes('ExcludeItemTags=Federated')));
  await dom.window.ApiClient.getItems('abc', { ParentId: '1' });
  assert.equal(getItemsCalls.at(-1).ExcludeItemTags, 'Federated');
  dom.window.close();
});

test('friend origin tab asks the server for that friend and hides nothing in a library grid', async () => {
  const { dom, getItemsCalls, calls } = makeLibraryWindow();
  await settle();
  await settle();
  const friendTab = [...dom.window.document.querySelectorAll('.federation-origin-tab')].find((tab) => tab.textContent.trim() === 'Friend');
  friendTab.click();
  await settle();
  await settle();
  assert.equal(dom.window.document.querySelector('.card[data-id="' + itemId + '"]').classList.contains('federation-origin-hidden'), false);
  // The server answers a library grid for that friend, and its answer holds
  // titles owned here that the friend has too: the browser hides nothing there.
  assert.equal(dom.window.document.querySelector('.card[data-id="' + localItemId + '"]').classList.contains('federation-origin-hidden'), false);
  await dom.window.ApiClient.getItems('abc', {});
  assert.equal(getItemsCalls.at(-1).federationOrigin, 'Friend');
  assert.equal(getItemsCalls.at(-1).Tags, undefined);
  await dom.window.fetch('/Users/abc/Items?ParentId=1');
  assert.ok(calls.at(-1).includes('federationOrigin=Friend'));
  // The home page's rows carry the tab too; the server narrows their answers.
  for (const row of ['/Items/Latest?userId=abc&limit=16', '/Users/abc/Items/Latest?limit=16', '/UserItems/Resume?userId=abc', '/Users/abc/Items/Resume', '/Shows/NextUp?userId=abc']) {
    await dom.window.fetch(row);
    assert.ok(calls.at(-1).includes('federationOrigin=Friend'), row);
  }
  await dom.window.fetch('/Items/abc/PlaybackInfo?userId=abc');
  assert.equal(calls.at(-1).includes('federationOrigin'), false);
  // The server names are kept for the next page load, tied to this sign-in, without the token itself.
  const kept = JSON.parse(dom.window.localStorage.getItem('federationOriginNames'));
  assert.deepEqual(kept.names, ['Friend']);
  assert.equal(JSON.stringify(kept).includes('test-token'), false);
  dom.window.close();
});

test('switching source resets only the current grid and never rewrites unrelated browser storage', async t => {
  const { dom } = makeLibraryWindow();
  const w = dom.window, doc = w.document;
  t.after(() => w.close());
  w.history.replaceState({}, '', '#/movies?topParentId=lib1');
  w.ApiClient.getCurrentUserId = () => 'viewer';
  await settleMany();
  const store = w.localStorage;
  const saved = ['movies - lib1', 'series - lib2', 'other-viewer - movies - lib1', 'unrelated'];
  for (const key of saved) store.setItem(key, JSON.stringify({ ViewMode: 'grid', StartIndex: 200 }));

  const state = { ViewMode:'grid', StartIndex:200, SortBy:['SortName'] };
  const updates = [], otherUpdates = [], refreshed = [], invalidated = [];
  const grid = doc.querySelector('.itemsContainer');
  const hidden = doc.createElement('div');
  hidden.className = 'page libraryPage hide';
  hidden.innerHTML = '<div class="itemsContainer"></div>';
  doc.body.appendChild(hidden);
  grid.notifyRefreshNeeded = () => refreshed.push('current');
  hidden.firstChild.notifyRefreshNeeded = () => refreshed.push('other');
  function hook(value, output) {
    return { memoizedState:value, queue:{ dispatch:update => output.push(update) } };
  }
  const unrelated = hook({ StartIndex: 250 }, otherUpdates);
  // DOM can reference a previous render. The updater sees the current offset.
  unrelated.next = hook({ ...state, StartIndex:0 }, updates);
  grid['__reactFiber$test'] = { return:{ memoizedState:unrelated } };
  hidden.firstChild['__reactFiber$test'] = { memoizedState:hook(state, otherUpdates) };
  const keys = [
    ['User', 'viewer', 'Items', 'lib1', 'ViewByType', 'movies', { libraryViewSettings: state }],
    ['User', 'viewer', 'Items', 'lib2', 'ViewByType', 'movies'],
    ['User', 'other', 'Items', 'lib1', 'ViewByType', 'movies'],
    ['User', 'viewer', 'Items', 'lib1'],
    ['User', 'viewer', 'Views'], ['SystemInfo'], ['SyncPlay', 'Groups']
  ];
  const queries = keys.map(queryKey => ({ queryKey, isActive:() => true }));
  const client = {
    getQueryCache:() => ({ getAll:() => queries }),
    invalidateQueries: opts => invalidated.push(queries.filter(opts.predicate).map(q => q.queryKey))
  };
  hidden['__reactContainer$test'] = { memoizedProps:{ client }, memoizedState:hook(state, otherUpdates) };
  const tab = name => [...doc.querySelectorAll('.federation-origin-tab')].find(el => el.textContent === name);
  tab('Friend').click();
  await settleMany();
  for (const key of saved) assert.equal(JSON.parse(store.getItem(key)).StartIndex, key === 'movies - lib1' ? 0 : 200, key);
  assert.deepEqual(refreshed, ['current']);
  assert.deepEqual(invalidated, [[keys[0]]]);
  assert.equal(otherUpdates.length, 0);
  assert.equal(updates.length, 1);
  assert.deepEqual({ ...updates[0](state) }, { ...state, StartIndex:0 });
  assert.equal(state.StartIndex, 200, 'the page state is not mutated');
  tab('Friend').click();
  assert.equal(updates.length, 1, 'selecting the same tab is a no-op');
  tab('This server').click();
  assert.equal(updates.length, 2);
  assert.equal(otherUpdates.length, 0);
});

test('home and search refresh just the viewer’s feeds or the active search term', async t => {
  const { dom } = makeLibraryWindow();
  t.after(() => dom.window.close());
  const w = dom.window, doc = w.document;
  w.ApiClient.getCurrentUserId = () => 'viewer';
  const keys = [
    ['User', 'viewer', 'LatestMedia', {}], ['User', 'viewer', 'NextUp', {}],
    ['User', 'viewer', 'ResumeItems', {}], ['User', 'other', 'NextUp', {}],
    ['User', 'viewer', 'Views'], ['Search', 'Items', null, null, 'One two'],
    ['Search', 'Items', null, null, 'Old'], ['Search', 'Video', null, null, 'One two']
  ];
  const queries = keys.map((queryKey, i) => ({ queryKey, isActive:() => i === 5 || i === 6 }));
  const invalidated = [];
  const client = {
    getQueryCache:() => ({ getAll:() => queries }),
    invalidateQueries: filters => invalidated.push(queries.filter(filters.predicate).map(q => q.queryKey))
  };
  doc.querySelector('.page')['__reactContainer$test'] = { memoizedProps:{ client } };
  w.history.replaceState({}, '', '#/home');
  await settleMany();
  doc.querySelector('[data-origin="local"]').click();
  w.history.replaceState({}, '', '#/search?query=One%20two');
  await settleMany();
  doc.querySelector('[data-origin="all"]').click();
  assert.deepEqual(invalidated, [keys.slice(0, 3), [keys[5]]]);
});

test('server tab reaches the server through XMLHttpRequest too, and sits above the grid', async () => {
  const { dom } = makeLibraryWindow();
  const opened = [];
  await settle();
  await settle();
  // Stand in for the browser's own open(); the next render hooks it again.
  dom.window.XMLHttpRequest.prototype.open = function (method, url) { opened.push(String(url)); };
  dom.window.__federationOriginXhrHook = false;
  const bar = dom.window.document.querySelector('.federation-origin-filter');
  assert.equal(bar.nextElementSibling.classList.contains('itemsContainer'), true);
  [...dom.window.document.querySelectorAll('.federation-origin-tab')].find((tab) => tab.textContent.trim() === 'Friend').click();
  await settle();
  new dom.window.XMLHttpRequest().open('GET', 'http://localhost/Items?parentId=1&includeItemTypes=Movie');
  assert.ok(opened.at(-1).startsWith('http://localhost/Items?'));
  assert.ok(opened.at(-1).includes('federationOrigin=Friend'));
  new dom.window.XMLHttpRequest().open('GET', '/Items/abc/PlaybackInfo');
  assert.equal(opened.at(-1), '/Items/abc/PlaybackInfo');
  [...dom.window.document.querySelectorAll('.federation-origin-tab')].find((tab) => tab.textContent.trim() === 'This server').click();
  await settle();
  new dom.window.XMLHttpRequest().open('GET', '/Items?parentId=1');
  assert.ok(opened.at(-1).includes('ExcludeItemTags=Federated'));
  dom.window.close();
});

test('origin filter never touches a details page, so a friend\'s show keeps its episodes', async () => {
  const { dom, getItemsCalls, calls } = makeLibraryWindow();
  await settle();
  await settle();
  [...dom.window.document.querySelectorAll('.federation-origin-tab')].find((tab) => tab.textContent.trim() === 'This server').click();
  await settle();
  dom.window.location.hash = '#/details?id=' + itemId;
  await dom.window.fetch('/Users/abc/Items?ParentId=season1');
  assert.equal(calls.at(-1).includes('ExcludeItemTags'), false);
  await dom.window.ApiClient.getItems('abc', { ParentId: 'season1' });
  assert.equal(getItemsCalls.at(-1).ExcludeItemTags, undefined);
  dom.window.document.querySelectorAll('.page').forEach((page) => page.classList.add('hide'));
  const episodes = dom.window.document.createElement('div');
  episodes.className = 'page itemDetailPage';
  episodes.innerHTML = '<div class="itemsContainer"><div class="card" data-id="' + itemId + '"></div></div>';
  dom.window.document.body.appendChild(episodes);
  await new Promise((resolve) => dom.window.setTimeout(resolve, 5));
  dom.window.eval('void 0');
  await settle();
  assert.equal(episodes.querySelector('.card').classList.contains('federation-origin-hidden'), false);
  dom.window.close();
});

test('origin query hooks are in place before the catalog finishes loading', async () => {
  const dom = new JSDOM('<!doctype html><html><body></body></html>', { runScripts: 'outside-only', url: 'http://localhost/web/index.html#/movies?topParentId=1' });
  const calls = [];
  dom.window.sessionStorage.setItem('federation-origin-filter', 'local');
  dom.window.ApiClient = { getCurrentUser: () => new Promise(() => {}), accessToken: () => 't' };
  dom.window.fetch = (url) => {
    calls.push(String(url));
    return new Promise(() => {});
  };
  dom.window.setInterval = () => 0;
  dom.window.requestAnimationFrame = (callback) => dom.window.setTimeout(callback, 0);
  dom.window.eval(badgeScript);
  dom.window.fetch('/Users/abc/Items?ParentId=1');
  assert.ok(calls.at(-1).includes('ExcludeItemTags=Federated'));
  dom.window.close();
});

test('origin filter CSS is a tab strip, not a floating overlay', () => {
  assert.match(badgeScript, /\.federation-origin-filter\{/);
  assert.match(badgeScript, /Library source/);
  assert.match(badgeScript, /This server/);
  assert.equal(badgeScript.includes('ExcludeItemTags'), true);
});

test('admin sessions initialize admin-only download and sharing state', async () => {
  const { dom, calls } = makeWindow(true);
  await settle();
  await settle();
  assert.equal(calls.some((url) => url.endsWith('/Downloads')), true);
  assert.equal(calls.some((url) => url.includes('Sharing/DisabledIds')), true);
  dom.window.close();
});

test('log tab is routable and routine errors use a quiet notice', () => {
  assert.match(configPage, /data-tab="log"/);
  assert.match(configPage, /id="fedPanelLog"/);
  assert.match(configPage, /id="fedLogList"/);
  assert.match(configPage, /function isRoutineNotice/);
  assert.match(configPage, /class="fed-notice"/);
  assert.match(configPage, /\/Plugins\/Federation\/Logs/);
  assert.match(configPage, /loadLogs\(\); \} \}, 10000\)/);
  assert.match(configPage, /fed-log-warning/);
  assert.match(configPage, /fed-log-information/);
  assert.equal(configPage.includes("Last sync skipped an unreachable friend"), true);
});

test('all rendered tabs are routable and the inline configuration script parses', () => {
  const tabNames = [...new Set([...configPage.matchAll(/data-tab="([a-z]+)"/g)].map((match) => match[1]))];
  const routerMatch = configPage.match(/var TAB_NAMES = \[([^\]]+)\]/);
  assert.ok(routerMatch);
  const routed = [...routerMatch[1].matchAll(/'([a-z]+)'/g)].map((match) => match[1]);
  assert.deepEqual(routed, tabNames);

  const scriptMatch = configPage.match(/<script type="text\/javascript">([\s\S]*?)<\/script>/);
  assert.ok(scriptMatch);
  assert.doesNotThrow(() => new Function(scriptMatch[1]));

  const dom = new JSDOM(configPage);
  const ids = [...dom.window.document.querySelectorAll('[id]')].map((element) => element.id);
  assert.equal(new Set(ids).size, ids.length, 'configuration page contains duplicate element ids');
  dom.window.document.querySelectorAll('[role="tab"]').forEach((tab) => {
    const panel = dom.window.document.getElementById(tab.getAttribute('aria-controls'));
    assert.ok(panel, tab.textContent.trim() + ' has no matching panel');
    assert.equal(panel.getAttribute('aria-labelledby'), tab.id);
  });
  dom.window.close();
});

test('Plex add-in script parses, has unique ids, and wires every rendered action', () => {
  const scriptMatch = plexPage.match(/<script type="text\/javascript">([\s\S]*?)<\/script>/);
  assert.ok(scriptMatch);
  assert.doesNotThrow(() => new Function(scriptMatch[1]));

  const dom = new JSDOM(plexPage);
  const ids = [...dom.window.document.querySelectorAll('[id]')].map((element) => element.id);
  assert.equal(new Set(ids).size, ids.length, 'Plex add-in contains duplicate element ids');
  dom.window.close();

  const actions = new Set([...plexPage.matchAll(/data-plex-action="([a-z0-9-]+)"/g)].map((match) => match[1]));
  const cases = new Set([...scriptMatch[1].matchAll(/case '([^']+)'/g)].map((match) => match[1]));
  assert.ok(actions.size > 0);
  assert.deepEqual([...actions].filter((action) => !cases.has(action)), []);
  assert.match(configPage, /data-fed-action="open-plex-addin"/);
  assert.doesNotMatch(configPage, /PlexSetup|PlexOffers|data-fed-action="connect-plex-source"/);
});

test('add-in loader authenticates the named page and initializes its injected scripts', async () => {
  const addinPage = fs.readFileSync(path.join(root, 'Web/admin/addinPage.html'), 'utf8');
  const loaderScript = addinPage.match(/<script type="text\/javascript">([\s\S]*?)<\/script>/);
  assert.ok(loaderScript);
  const dom = new JSDOM('<!doctype html><html><body></body></html>', {
    runScripts: 'dangerously',
    url: 'http://localhost/web/index.html#!/configurationpage?name=FederationPlex'
  });
  const requests = [];
  const errors = [];
  dom.window.addEventListener('error', (event) => errors.push(event.error || event.message));
  dom.window.ApiClient = { accessToken: () => 'synthetic-browser-token' };
  dom.window.fetch = (url, options) => {
    const address = String(url);
    requests.push({ url: address, options });
    if (address.includes('/AddInPages/FederationPlex')) {
      return Promise.resolve({ ok: true, status: 200, text: () => Promise.resolve(plexPage) });
    }
    let data = {};
    if (address.endsWith('/Configuration')) data = { RemoteServers: [], LibraryMappings: [] };
    if (address.endsWith('/PlexOffers') || address.endsWith('/LocalLibraries')) data = [];
    return Promise.resolve({ ok: true, status: 200, text: () => Promise.resolve(JSON.stringify(data)) });
  };
  dom.window.document.body.innerHTML = addinPage;
  dom.window.eval(loaderScript[1]);
  for (let i = 0; i < 20; i++) { await settle(); }

  const resource = requests.find((entry) => entry.url.includes('/AddInPages/FederationPlex'));
  assert.ok(resource);
  assert.equal(resource.options.headers.Authorization, 'MediaBrowser Token="synthetic-browser-token"');
  assert.equal(resource.options.headers['X-Emby-Token'], undefined);
  assert.ok(dom.window.document.getElementById('federationPlexPage'));
  assert.equal(typeof dom.window.__federationPlexDisposePage, 'function');
  assert.ok(requests.some((entry) => entry.url.endsWith('/PlexSetup/Status')));
  assert.deepEqual(errors, []);
  dom.window.__federationPlexDisposePage();
  dom.window.close();
});

test('Plex add-in keeps credentials in authenticated request bodies and headers, not URLs', () => {
  assert.match(plexPage, /headers\.Authorization = 'MediaBrowser Token="' \+ encodeURIComponent\(token\) \+ '"'/);
  assert.match(plexPage, /response\.status === 401 \|\| response\.status === 403/);
  assert.match(plexPage, /plexMetaCall\('POST', 'Manual', \{ Url: url, Token: token \}\)/);
  assert.match(plexPage, /id="fedPlexManualToken" class="emby-input" type="password"|type="password" id="fedPlexManualToken"/);
  assert.match(plexPage, /id="fedPlexMetaToken" class="emby-input" type="password"|type="password" id="fedPlexMetaToken"/);
  assert.doesNotMatch(plexPage, /[?&](?:api_key|access_token|token)=/i);
  assert.doesNotMatch(plexPage, /X-Plex-Token=/i);
  assert.doesNotMatch(plexPage, /JSON\.parse\(atob/);
});

function configResponseParser() {
  const match = configPage.match(/function readJson\(response\) \{([\s\S]*?)\n {20}\}\n\n {20}function q/);
  assert.ok(match, 'readJson response parser not found');
  return new Function('response', match[1]);
}

test('settings response parser turns JSON validation details into a concise message', async () => {
  const readJson = configResponseParser();
  const response = {
    ok: false,
    status: 400,
    text: () => Promise.resolve('{"error":"Invalid configuration","details":["Plex receiver entries do not need a server address."]}')
  };

  await assert.rejects(
    readJson(response),
    { message: 'Plex receiver entries do not need a server address.' }
  );
});

test('settings response parser hides JSON syntax jargon for plain-text server failures', async () => {
  const readJson = configResponseParser();
  const response = {
    ok: false,
    status: 500,
    text: () => Promise.resolve('Error processing request.')
  };

  await assert.rejects(
    readJson(response),
    { message: 'Jellyfin could not complete this request. Check the server log for details.' }
  );
});

test('settings response parser accepts successful JSON and explains malformed success bodies', async () => {
  const readJson = configResponseParser();
  assert.deepEqual(
    await readJson({ ok: true, status: 200, text: () => Promise.resolve('{"success":true}') }),
    { success: true }
  );
  await assert.rejects(
    readJson({ ok: true, status: 200, text: () => Promise.resolve('not json') }),
    { message: 'Jellyfin returned an unreadable response. Reload the page and try again.' }
  );
});

test('catalog and downloads tabs expose distinct local/remote workflows', () => {
  const dom = new JSDOM(configPage);
  const document = dom.window.document;
  assert.equal(document.querySelector('#fedTabCatalog').textContent.trim(), 'Hide titles');
  assert.equal(document.querySelector('#fedTabBrowse').textContent.trim(), 'Downloads');
  assert.deepEqual(
    [...document.querySelectorAll('#fedCatalogType option')].map((option) => option.textContent.trim()),
    ['Movies', 'TV shows']
  );
  assert.deepEqual(
    [...document.querySelectorAll('#fedBrowseType option')].map((option) => option.textContent.trim()),
    ['Movies', 'TV shows']
  );
  dom.window.close();
});

test('storage cleanup is delete-only, grouped by show and season, with exact bulk confirmation', () => {
  assert.equal(configPage.includes('data-fed-action="quality-select-all"'), true);
  assert.equal(configPage.includes('data-fed-action="quality-select-show"'), true);
  assert.equal(configPage.includes('data-fed-action="quality-select-season"'), true);
  assert.equal(configPage.includes('data-fed-action="quality-apply-selected"'), true);
  assert.equal(configPage.includes('data-fed-action="quality-apply-one"'), false);
  assert.match(configPage, /QualityUpgrades\/RemoveLocal/);
  assert.match(configPage, /ItemIds:\s*ids,\s*Confirm:\s*true/);
  assert.equal(configPage.includes('QualityUpgrades/Apply\', {'), false);
  assert.equal(configPage.includes('class="fed-show-folder"'), true);
  assert.equal(configPage.includes('class="fed-season-folder"'), true);
  assert.equal(configPage.includes('class="fed-episode-poster"'), true);
  assert.match(configPage, /type="checkbox" class="fed-check[^"]*" data-fed-action="quality-select"/);
  assert.match(configPage, /function selectedQualityBytes\(\)/);
  assert.match(configPage, /function qualityBytes\(/);
  assert.match(configPage, /Estimated space freed/);
  assert.equal(configPage.includes('fed-selection-toggle'), false, 'storage and downloads must use native checkboxes, not fake toggle buttons');

  const applyFn = configPage.match(/function applySelectedQualityUpgrades\(\) \{[\s\S]*?\n {20}\}/);
  assert.ok(applyFn, 'applySelectedQualityUpgrades function body not found');
  const confirmCalls = applyFn[0].match(/window\.confirm\(/g) || [];
  assert.equal(confirmCalls.length, 2, 'expected exactly two confirmations before local files are removed');
  assert.match(applyFn[0], /No replacement will be downloaded/);
});

test('storage size calculator totals eligible, selected, show, season, and episode bytes', () => {
  assert.match(configPage, /available to reclaim/);
  assert.match(configPage, /selected to reclaim/);
  assert.match(configPage, /Remove selected · /);
  assert.match(configPage, /formatBytes\(qualityBytes\(show\.episodes\)\)/);
  assert.match(configPage, /formatBytes\(qualityBytes\(episodes\)\)/);
  assert.match(configPage, /formatBytes\(ep\.localSizeBytes \|\| 0\)/);
  assert.match(configPage, /reclaimedBytes/);
  assert.match(configPage, /localSizeBytes/);
});

test('download activity always shows live speed and a strip while transferring', () => {
  assert.match(configPage, /fedDownloadLiveStrip/);
  assert.match(configPage, /Transfers resume automatically after a restart/);
  assert.match(configPage, /function formatSpeed\(bytesPerSecond, always\)/);
  assert.match(configPage, /if \(!always && \(bytesPerSecond == null \|\| bytesPerSecond <= 0\)\)/);
  assert.match(configPage, /return '0 KB\/s'/);
  assert.match(configPage, /d\.paused && !d\.isComplete/);
  assert.match(configPage, /setInterval\(function \(\) \{ if \(pageIsVisible\(\)\) \{ loadDownloads\(\); \} \}, 1000\)/);
});

test('downloads separate selection from activity and require bulk source consent', () => {
  const dom = new JSDOM(configPage);
  const document = dom.window.document;
  assert.equal(document.querySelector('#fedDownloadSelectView').getAttribute('role'), 'tabpanel');
  assert.equal(document.querySelector('#fedDownloadActivityView').getAttribute('role'), 'tabpanel');
  assert.ok(document.querySelector('[data-fed-action="browse-download-selected"]'));
  assert.match(configPage, /Browse\/DownloadBatch/);
  assert.match(configPage, /items\.length > 3/);
  assert.match(configPage, /Bulk permission required from the source server/);
  assert.equal(configPage.includes('fedAllowBulkDownloads'), true);
  dom.window.close();
});

test('Downloads server dropdown refreshes on every config load, not just once', () => {
  // Regression: loadBrowseServers() used to run only the first time the
  // Downloads tab was opened (guarded by a "browseLoaded" flag). If that
  // first open raced ahead of the initial config fetch, the dropdown was
  // populated from the still-empty currentConfig placeholder and then
  // never touched again for the rest of the page's life - "no servers
  // available" even though friends existed. It must now run every time
  // loadConfiguration() resolves, and there must be no once-only gate left
  // on the tab-switch call.
  assert.equal(configPage.includes('var browseLoaded'), false);
  assert.equal(/if \(tab === 'browse'[^)]*\)\s*\{\s*loadBrowseServers\(\);/.test(configPage), true);

  const configScript = configPage.match(/function loadConfiguration\(silent\) \{[\s\S]*?\n {20}\}/);
  assert.ok(configScript, 'loadConfiguration function body not found');
  assert.match(configScript[0], /loadBrowseServers\(\);/);
});

test('Plex friends can be invited into pools; Companion receivers and Flex servers cannot', () => {
  assert.match(configPage, /Plex Companion \/ Federation v/);
  assert.match(configPage, /if \(server\.Kind !== 2 && server\.Kind !== 3 && currentPools\.length > 0\) \{ html \+= renderFriendPoolsBlock\(server\); \}/);
  assert.match(configPage, /\/api\/pools\/invite/);
});

test('library picker merges friend sections into existing Movies and Shows', () => {
  assert.match(configPage, /Movies and shows appear in your usual Jellyfin libraries/);
  assert.equal(configPage.includes('Each library you check appears on this server as a virtual library'), false);
  assert.match(configPage, /function localDestinationName\(/);
  assert.match(configPage, /function buildAutoMappings\(\) \{[\s\S]*localDestinationName\(lib\.mediaType\)/);
  assert.match(configPage, /destinationPicker\(lib, idx, false\)/);
  assert.equal(configPage.includes("lib.libraryName.trim().toLowerCase() + '|' + lib.mediaType"), false);
});

test('Plex share requests can be accepted from the add-in without pasting a code', () => {
  assert.match(plexPage, /fedPlexOffersIncoming/);
  assert.match(plexPage, /PlexOffers\/' \+ encodeURIComponent\(id\) \+ '\/Accept/);
  assert.match(plexPage, /accept-plex-offer/);
  assert.match(plexPage, /this<\/em> server's public address/);
  assert.match(plexPage, /Funnel opens Plex/);
  assert.match(plexPage, /explicitly choose Plex Remote Access/);
});

test('Plex connect-code posts the raw code to the server-side claim endpoint', () => {
  // Regression: the add-in must not base64-decode the Companion code in the
  // browser and POST {url, token} to ExternalServers as if they were Plex
  // credentials. That saves Companion's Funnel URL + a one-time claim token,
  // which only works when both machines share a Tailscale tailnet. The plugin
  // must claim the code server-to-server instead.
  const fn = plexPage.match(/function connectPlexSource\(\) \{[\s\S]*?\n {20}\}/);
  assert.ok(fn, 'connectPlexSource not found');
  assert.equal(fn[0].includes('JSON.parse(atob'), false);
  assert.match(fn[0], /ExternalServers\/ConnectCode/);
  assert.match(fn[0], /Code:\s*raw/);
});

test('fed-check checkboxes render with a visible native box, not the unupgraded emby-checkbox style', () => {
  // Regression: every checkbox on this page is class="emby-checkbox fed-check"
  // with no is="emby-checkbox", so jellyfin-web's checkbox custom element
  // never upgrades them, and the dashboard's own .emby-checkbox rule (which
  // hides the native box expecting that element to draw a replacement) left
  // every checkbox on the page fully invisible while still toggling on click.
  assert.equal(/is="emby-checkbox"/.test(configPage), false, 'no checkbox uses the emby-checkbox upgrade');
  assert.match(configPage, /#federationConfigPage input\.fed-check\s*\{[^}]*appearance:\s*auto/);
  assert.match(configPage, /#federationConfigPage input\.fed-check\s*\{[^}]*opacity:\s*1/);
});

function browseHarness(options) {
  return pagingHarness('browse', options);
}

test('Downloads ignores an old server response after the selected server changes', async () => {
  const h = browseHarness();
  h.api.state.serverId = 'A'; h.api.load(true);
  h.api.state.serverId = 'B'; h.api.load(true);
  h.respond(1, [{id:'b',name:'Owned by B',sourceServerId:'B'}], '7');
  await settle();
  h.respond(0, [{id:'a',name:'Owned by A',sourceServerId:'A'}]);
  await settle();
  assert.equal(h.api.state.items.length, 1);
  assert.equal(h.api.state.items[0].id, 'b');
  assert.equal(h.api.state.startIndex, 7);
  h.api.select({id:'a',sourceServerId:'A'});
  assert.equal(h.api.selected().length, 0);
});

test('Downloads library picker cannot be replaced by a slow previous server', async () => {
  const h = browseHarness();
  h.q('#fedBrowseServer').value = 'A'; h.api.changeServer();
  h.q('#fedBrowseServer').value = 'B'; h.api.changeServer();
  h.respond(1, [{id:'b',name:'B library'}]); await settle();
  h.respond(0, [{id:'a',name:'A library'}]); await settle();
  assert.match(h.q('#fedBrowseLibrary').innerHTML, /B library/);
  assert.doesNotMatch(h.q('#fedBrowseLibrary').innerHTML, /A library/);
});

test('catalog and downloads load more via scroll sentinels instead of a Load more button', () => {
  assert.equal(configPage.includes('data-fed-action="catalog-more"'), false);
  assert.equal(configPage.includes('data-fed-action="browse-more"'), false);
  const dom = new JSDOM(configPage);
  for (const id of ['fedCatalogSentinel', 'fedBrowseSentinel']) {
    const sentinel = dom.window.document.getElementById(id);
    assert.ok(sentinel.classList.contains('fed-lazy-sentinel'));
    assert.equal(sentinel.getAttribute('aria-hidden'), 'true');
    assert.equal(dom.window.getComputedStyle(sentinel).height, '1px');
  }
  dom.window.close();
});

function catalogHarness(options) {
  return pagingHarness('catalog', options);
}

function pagingHarness(kind, { fallback = false } = {}) {
  const names = ['catalogUrl', 'loadCatalog', 'armCatalogSentinel', 'observePagingSentinel', 'retryCatalog', 'retryBrowse',
    'loadBrowseItems', 'armBrowseSentinel', 'resetBrowseSeriesState', 'browseSelectionItems',
    'browseServerOffline', 'onBrowseServerChange', 'onBrowseLibraryChange', 'openBrowseSeries', 'closeBrowseSeries',
    'switchTab', 'setDownloadView', 'stopPagePolling', 'pageIsVisible', 'readJson'];
  const source = names.map(name => {
    const start = configPage.indexOf('                    function ' + name + '(');
    assert.notEqual(start, -1, name);
    const end = configPage.indexOf('\n                    }', start) + '\n                    }'.length;
    return configPage.slice(start, end);
  }).join('\n');
  const pending = [], observers = [], nodes = new Map(), listeners = new Map(), timers = new Map();
  let timerId = 0;
  const q = id => {
    if (!nodes.has(id)) nodes.set(id, { value: '', style: {}, innerHTML: '', isConnected: true,
      top: 2000, getClientRects() { return this.isConnected ? [1] : []; },
      getBoundingClientRect() { return { top: this.top, bottom: this.top + 1 }; } });
    return nodes.get(id);
  };
  class FakeIntersectionObserver {
    constructor(callback, options) { this.callback = callback; this.options = options; this.observing = []; observers.push(this); }
    observe(element) { this.observing.push(element); }
    disconnect() { this.disconnected = true; this.observing = []; }
    fire(entries = [{ isIntersecting: true }]) { this.callback(entries); }
  }
  const window = {
    innerHeight: 800,
    setTimeout(callback) { timers.set(++timerId, callback); return timerId; },
    clearTimeout(id) { timers.delete(id); },
    addEventListener(type, callback, capture) { if (!listeners.has(type)) listeners.set(type, new Map()); listeners.get(type).set(callback, capture); },
    removeEventListener(type, callback) { if (listeners.has(type)) listeners.get(type).delete(callback); },
    ...(fallback ? {} : { IntersectionObserver: FakeIntersectionObserver })
  };
  const api = new Function('fedFetch', 'q', 'window', 'kind', `
    var catalogItems = [], catalogQuery = '', catalogType = 'Movie', catalogStartIndex = 0, catalogScope = 'outgoing';
    var catalogTotal = 0, catalogLoaded = false, catalogSelected = {}, catalogLoading = false, catalogSentinelObserver = null;
    var catalogRequestEpoch = 0, catalogHasMore = false, catalogFailed = false;
    var browseState = {serverId:'A',libraryId:'lib',mediaType:'Movie',startIndex:0,pageSize:60,items:[],seriesEpisodes:[]};
    var browseRequestEpoch = 0, browseLoading = false, browseSelected = {}, browseSentinelObserver = null, browseFailed = false;
    var activeTab = kind, downloadView = 'select', document = {hidden:false};
    var activePage = {isConnected:true,classList:{contains:()=>false}};
    var downloadsPollInterval, watchingPollInterval, healthPollInterval, logPollInterval, syncStatusPollInterval;
    var TAB_NAMES = ['friends','catalog','browse'], TAB_STORAGE_KEY = 'test', localStorage = {setItem:()=>{}};
    function qa() {return [];} function stopWatchdog() {} function startPairingPoll() {} function stopPairingPoll() {} function syncPairingPoll() {} function loadDownloads() {} function loadLogs() {} function clearLogBadge() {}
    function loadBrowseServers() {} function populateCatalogFriendPick() {}
    function renderCatalogGrid() {} function setCatalogStatus(msg) {q('#fedCatalogStatus').textContent = msg;}
    function renderBrowseList() {} function updateBrowseSelectionBar() {} function setBrowseStatus(msg) {q('#fedBrowseStatus').textContent = msg;}
    function renderSeriesHeader() {} function renderSeriesEpisodes() {}
    function escapeHtml(x) { return x; }
    ${source}
    return {
      load: kind === 'catalog' ? loadCatalog : loadBrowseItems,
      state: kind === 'catalog' ? () => ({items:catalogItems,total:catalogTotal,start:catalogStartIndex,loaded:catalogLoaded,loading:catalogLoading,failed:catalogFailed}) : browseState,
      changeServer:onBrowseServerChange, changeLibrary:onBrowseLibraryChange, selected:browseSelectionItems,
      select: item => {browseSelected[item.id] = item;}, retry:kind === 'catalog' ? retryCatalog : retryBrowse,
      query: (query,type) => {catalogQuery=query;catalogType=type;loadCatalog(true);},
      tab:switchTab, view:setDownloadView, open:openBrowseSeries, back:closeBrowseSeries,
      hide:stopPagePolling, show:() => {activePage={isConnected:true,classList:{contains:()=>false}};switchTab(kind);},
      loading:() => kind === 'catalog' ? catalogLoading : browseLoading
    };
  `)(url => new Promise((resolve, reject) => pending.push({ url, resolve, reject })), q, window, kind);
  return { api, pending, observers, nodes, q, listeners, timers,
    fire() { observers.at(-1).fire(); },
    flush() { const callbacks = [...timers.values()]; timers.clear(); callbacks.forEach(callback => callback()); },
    scroll() { for (const callback of (listeners.get('scroll') || new Map()).keys()) callback(); },
    respond(index, items, totalOrCursor = null, ok = true) {
      const data = kind === 'catalog' ? {totalRecordCount:totalOrCursor,items} : items;
      pending[index].resolve({ok,status:ok ? 200 : 503,headers:{get:()=>kind === 'browse' ? totalOrCursor : null},text:async()=>JSON.stringify(data)});
    }
  };
}

const catalogBatch = (offset, count) => Array.from({ length: count }, (_, i) => ({ id: 'id' + (offset + i), name: 'Item ' + (offset + i) }));

function bulkCatalogHarness(fetch) {
  const dom = new JSDOM(configPage);
  const doc = dom.window.document;
  const q = selector => doc.querySelector(selector);
  const source = configPage.slice(configPage.indexOf('                    var catalogItems = []'),
    configPage.indexOf('                    function populateCatalogFriendPick('));
  const api = new Function('document', 'window', 'q', 'fedFetch', `
    const qa = selector => document.querySelectorAll(selector);
    const activeTab = 'catalog', pageIsVisible = () => false;
    const cssEscape = s => s, apiBase = '';
    ${extractConfigFunction('escapeHtml')}
    ${extractConfigFunction('readJson')}
    ${source}
    return { load: loadCatalog, ids: catalogSelectedIds, clear: clearCatalogSelection,
      click: (id, card) => toggleCatalogSelect(id, card),
      scope(value) { catalogScope = value; catalogSelected = catalogSelections[value]; return loadCatalog(true); },
      filter(value) { catalogQuery = value; q('#fedCatalogSearch').value = value; return loadCatalog(true); },
      rerender: renderCatalogGrid,
      all: () => selectCatalogMatches(), loaded: () => selectLoadedCatalog(),
      review: () => renderCatalogReview(), remove: removeCatalogSelection };
  `)(doc, dom.window, q, fetch);
  return { api, q, dom };
}

const catalogResponse = (items, totalRecordCount = items.length) => ({ ok: true,
  text: async () => JSON.stringify({ items, totalRecordCount }) });

test('Bulk catalog adds loaded titles or every filtered movie, preserving exceptions and scoped picks', async () => {
  const movies = catalogBatch(0, 427);
  const requests = [];
  const { api, q, dom } = bulkCatalogHarness(async url => {
    requests.push(url);
    const params = new URL(url, 'http://localhost').searchParams;
    const offset = Number(params.get('startIndex'));
    const rows = !params.has('incoming') ? [{id:'local',name:'Local'}]
      : params.has('query') ? movies.slice(1) : movies;
    return catalogResponse(params.has('selectionOnly') ? rows : rows.slice(offset, offset+60), rows.length);
  });
  await api.load(true);
  assert.match(q('[data-fed-action="catalog-select-all"]').textContent, /427/);
  api.loaded();
  assert.equal(api.ids().length, 60);
  await api.load(false);
  api.loaded();
  assert.equal(api.ids().length, 120);
  await api.filter('A & B');
  await api.all();
  assert.equal(requests.length, 4);
  assert.match(requests.at(-1), /selectionOnly=true/);
  assert.match(requests.at(-1), /incoming=true/);
  assert.match(requests.at(-1), /type=Movie/);
  assert.match(requests.at(-1), /query=A%20%26%20B/);
  assert.equal(api.ids().length, 427, 'union with previously selected movie outside this filter');
  assert.equal(q('#fedCatalogGrid').children.length, 60, 'no off-screen posters rendered');
  assert.equal(q('#fedCatalogSelectedCount').textContent, '427 selected');
  api.click('id1', q('#fedCatalogGrid [data-id="id1"]'));
  api.remove('id311');
  assert.equal(api.ids().length, 425);
  await api.filter('');
  assert.equal(q('#fedCatalogGrid [data-id="id1"]').getAttribute('aria-pressed'), 'false');
  assert.equal(q('#fedCatalogGrid [data-id="id2"]').getAttribute('aria-pressed'), 'true');
  await api.scope('outgoing');
  assert.deepEqual(api.ids(), []);
  api.loaded();
  assert.deepEqual(api.ids(), ['local']);
  await api.scope('incoming');
  assert.equal(api.ids().length, 425);
  api.clear();
  assert.equal(api.ids().length, 0);
  dom.window.close();
});

test('Bulk catalog rejects incomplete or stale result sets and never replaces a previous selection', async () => {
  let finish;
  const { api, q, dom } = bulkCatalogHarness(url => url.includes('selectionOnly=true')
    ? new Promise(resolve => { finish = resolve; }) : Promise.resolve(catalogResponse(catalogBatch(0, 2), 4)));
  await api.load(true);
  api.loaded();
  const short = api.all();
  finish(catalogResponse(catalogBatch(1, 2), 4));
  await short;
  assert.deepEqual(api.ids(), ['id0', 'id1']);
  assert.match(q('#fedCatalogStatus').textContent, /try again|reload|changed/i);
  const stale = api.all();
  await api.filter('new');
  finish(catalogResponse(catalogBatch(0, 4)));
  await stale;
  assert.deepEqual(api.ids(), ['id0', 'id1']);
  assert.equal(q('[data-fed-action="catalog-clear-selection"]').disabled, false);
  dom.window.close();
});

test('Bulk catalog refuses stale cards when the last page shrinks to the number already loaded', async () => {
  const original = catalogBatch(0, 61);
  const remaining = original.slice(1);
  const { api, q, dom } = bulkCatalogHarness(async url => {
    const params = new URL(url, 'http://localhost').searchParams;
    if (params.has('selectionOnly')) return catalogResponse(remaining);
    return Number(params.get('startIndex')) === 0
      ? catalogResponse(original.slice(0, 60), original.length) : catalogResponse([], remaining.length);
  });
  await api.load(true);
  api.click('id4', q('#fedCatalogGrid [data-id="id4"]'));
  await api.load(false);
  await api.all();
  assert.deepEqual(api.ids(), ['id4'], 'neither the stale set nor a partial replacement may be added');
  assert.match(q('#fedCatalogStatus').textContent, /changed|refresh/i);
  dom.window.close();
});

test('Bulk catalog checks membership even when every result fits on one page', async () => {
  let changed = true;
  const { api, q, dom } = bulkCatalogHarness(async url => catalogResponse(
    url.includes('selectionOnly=true') && changed ? catalogBatch(1, 3) : catalogBatch(0, 3)));
  await api.load(true);
  await api.all();
  assert.deepEqual(api.ids(), []);
  assert.match(q('#fedCatalogStatus').textContent, /changed|refresh/i);
  changed = false;
  await api.load(true);
  await api.all();
  assert.deepEqual(api.ids(), ['id0', 'id1', 'id2']);
  dom.window.close();
});

test('Bulk catalog hides large selections in bounded batches and keeps only unconfirmed IDs', async () => {
  const ids = catalogBatch(0, 427).map(row => row.id);
  for (const incoming of [true, false]) {
    const complete = [], chunks = [];
    const send = new Function('fedFetch', `const readJson = r => r; ${extractConfigFunction('sendCatalogHide')}; return sendCatalogHide;`)(async (url, options) => {
      assert.equal(url, incoming ? '/Plugins/Federation/HiddenItems/HideBatch' : '/Plugins/Federation/Sharing/DisableBatch');
      const chunk = JSON.parse(options.body).ItemIds;
      chunks.push(chunk.length);
      if (chunks.length === 2) throw new Error('interrupted');
      return { hiddenItemIds: chunk.filter(id => id !== 'id2') };
    });
    await send(ids, incoming, id => complete.push(id));
    assert.deepEqual(chunks, [200, 200, 27]);
    assert.deepEqual(complete, ids.filter((id,i) => (i<200 || i>=400) && id !== 'id2'));
  }
});

test('Hide titles keeps its action bar before the infinite grid and exposes an incoming scope', () => {
  const dom = new JSDOM(configPage);
  const document = dom.window.document;
  const scope = document.getElementById('fedCatalogScope');
  assert.deepEqual(Array.from(scope.options, option => option.value), ['incoming', 'outgoing']);
  const bar = document.getElementById('fedCatalogActionBar');
  const grid = document.getElementById('fedCatalogGrid');
  assert.ok(bar.compareDocumentPosition(grid) & dom.window.Node.DOCUMENT_POSITION_FOLLOWING);
  assert.equal(document.getElementById('fedCatalogSelectedCount').getAttribute('role'), 'status');
  dom.window.close();
});

test('Hide titles submits one incoming batch across result pages and keeps failed IDs for retry', async () => {
  const posts = [];
  const writes = [];
  const source = ['catalogSelectedIds', 'sendCatalogHide', 'applyCatalogHideBatch'].map(extractConfigFunction).join('\n');
  const state = new Function('fedFetch', 'writes', `
    var catalogScope = 'incoming', catalogBusy = false;
    var catalogSelected = {'earlier-page': true, 'current-page': true, 'failed-page': true};
    function readJson(r) { return r.json(); }
    function setCatalogStatus(message) { writes.push(message); }
    function updateCatalogActionBar() {}
    function loadHiddenItems() {}
    function loadCatalog() { return Promise.resolve(); }
    ${source}
    return { apply: applyCatalogHideBatch, selection: catalogSelectedIds };
  `)((url, options) => {
    const { ItemIds } = JSON.parse(options.body);
    posts.push([url, ItemIds]);
    return Promise.resolve({ json: async () => ({ hiddenItemIds: (ItemIds || []).filter(id => id !== 'failed-page') }) });
  }, writes);
  await state.apply('incoming');
  assert.deepEqual(posts, [['/Plugins/Federation/HiddenItems/HideBatch', ['earlier-page', 'current-page', 'failed-page']]]);
  assert.deepEqual(state.selection(), ['failed-page']);
  assert.match(writes.at(-1), /2 hidden.*1.*retry/i);
});

test('Hide titles offers a review and a manual next batch without replacing the selection', () => {
  const dom = new JSDOM(configPage);
  const document = dom.window.document;
  assert.equal(document.querySelector('#fedCatalogScope').value, 'incoming');
  assert.ok(document.querySelector('#fedCatalogReview summary'));
  assert.ok(document.querySelector('#fedCatalogReview ul'));
  assert.ok(document.querySelector('[data-fed-action="catalog-load-more"]'));
  const source = ['catalogSelectedIds', 'toggleCatalogSelect', 'catalogReviewHtml'].map(extractConfigFunction).join('\n');
  const state = new Function(`
    var catalogBusy = false, catalogSelected = Object.create(null), catalogItems = [];
    function updateCatalogActionBar() {}
    function escapeHtml(value) {return String(value).replace(/</g, '&lt;');}
    ${source}
    return { page: items => { catalogItems = items; }, pick: toggleCatalogSelect, ids: catalogSelectedIds,
      review: catalogReviewHtml };
  `)();
  const card = document.createElement('button');
  state.page([{id: 'first', name: 'First <movie>', year: 2001}]);
  state.pick('first', card);
  state.page([{id: 'next', name: 'Next movie'}]);
  state.pick('next', card);
  assert.deepEqual(state.ids(), ['first', 'next']);
  assert.match(state.review(), /First &lt;movie> \(2001\)/);
  assert.match(state.review(), /Next movie/);
  dom.window.close();
});

for (const kind of ['catalog', 'browse']) {
  test(kind + ' rearms for multiple bounded pages and stops on exhaustion', async () => {
    const h = pagingHarness(kind);
    h.api.load(true);
    for (let page = 0; page < 3; page++) {
      assert.match(h.pending[page].url, new RegExp('startIndex=' + page * 60 + '&limit=60(?:&|$)'));
      h.respond(page, catalogBatch(page * 60, 60), kind === 'catalog' ? 180 : null);
      await settle();
      if (page < 2 || kind === 'browse') {
        const observer = h.observers.at(-1);
        assert.equal(observer.options.rootMargin, '480px 0px');
        observer.fire([{isIntersecting:false}]);
        assert.equal(h.pending.length, page + 1);
        observer.fire();
        observer.fire();
        assert.equal(h.pending.length, page + 2);
        assert.equal(observer.disconnected, true);
      }
    }
    if (kind === 'browse') { h.respond(3, []); await settle(); }
    const count = h.pending.length;
    h.fire(); h.api.load(false);
    assert.equal(h.pending.length, count);
    assert.equal(h.api.loading(), false);
  });

  test(kind + ' ignores stale success and failure without unlocking the current request', async () => {
    const h = pagingHarness(kind);
    h.api.load(true);
    h.api.load(true);
    h.respond(0, catalogBatch(0, 60), kind === 'catalog' ? 300 : '60');
    await settle();
    assert.equal(h.api.loading(), true);
    assert.equal(h.observers.length, 0);
    h.api.load(false);
    assert.equal(h.pending.length, 2);
    h.api.load(true);
    h.pending[1].reject(new Error('Old failure'));
    await settle();
    assert.equal(h.api.loading(), true);
    h.respond(2, catalogBatch(120, 60), kind === 'catalog' ? 300 : '180');
    await settle();
    const items = kind === 'catalog' ? h.api.state().items : h.api.state.items;
    assert.equal(items[0].id, 'id120');
    assert.equal(items.length, 60);
    assert.equal(h.api.loading(), false);
    assert.equal(h.observers.length, 1);
  });

  test(kind + ' stops after an error until explicit retry, preserving the failed cursor', async () => {
    const h = pagingHarness(kind);
    h.api.load(true);
    h.respond(0, catalogBatch(0, 60), kind === 'catalog' ? 300 : '80');
    await settle(); h.fire();
    const failedUrl = h.pending[1].url;
    h.pending[1].reject(new Error('Offline'));
    await settle();
    h.fire(); h.api.load(false); h.api.tab('friends'); h.api.tab(kind);
    assert.equal(h.pending.length, 2);
    assert.equal(h.q(kind === 'catalog' ? '#fedCatalogRetry' : '#fedBrowseRetry').style.display, '');
    h.api.retry(); h.api.retry();
    assert.equal(h.pending.length, 3);
    assert.equal(h.pending[2].url, failedUrl);
    h.respond(2, catalogBatch(60, 60), kind === 'catalog' ? 300 : '140');
    await settle();
    assert.equal(h.observers.at(-1).disconnected, undefined);
  });

  test(kind + ' pauses on tab and page exit, ignores queued callbacks and rearms on return', async () => {
    const h = pagingHarness(kind);
    h.api.load(true);
    h.respond(0, catalogBatch(0, 60), kind === 'catalog' ? 300 : '60');
    await settle();
    const old = h.observers.at(-1);
    h.api.tab('friends'); old.fire();
    assert.equal(old.disconnected, true);
    assert.equal(h.pending.length, 1);
    h.api.tab(kind); h.fire();
    assert.equal(h.pending.length, 2);
    h.api.hide();
    h.respond(1, catalogBatch(60, 60), kind === 'catalog' ? 300 : '120');
    await settle();
    h.api.show(); h.fire();
    assert.equal(h.pending.length, 3);
    assert.equal(h.pending[2].url, h.pending[1].url);
  });

  test(kind + ' scroll fallback fills short pages, captures nested scrolls and cleans up', async () => {
    const h = pagingHarness(kind, {fallback:true});
    const sentinel = h.q(kind === 'catalog' ? '#fedCatalogSentinel' : '#fedBrowseSentinel');
    h.api.load(true);
    h.respond(0, catalogBatch(0, 60), kind === 'catalog' ? 300 : '60');
    await settle(); h.flush();
    assert.equal(h.pending.length, 1);
    assert.deepEqual([...h.listeners.get('scroll').values()], [true]);
    sentinel.top = 900;
    h.scroll(); h.scroll();
    assert.equal(h.timers.size, 1);
    h.flush();
    assert.equal(h.pending.length, 2);
    assert.equal(h.listeners.get('scroll').size, 0);
    h.respond(1, catalogBatch(60, 60), kind === 'catalog' ? 300 : '120');
    await settle(); h.flush();
    assert.equal(h.pending.length, 3, 'still-visible sentinel continues without another scroll event');
    h.pending[2].reject(new Error('Offline'));
    await settle(); h.scroll(); h.flush();
    assert.equal(h.pending.length, 3);
    h.api.retry();
    h.respond(3, catalogBatch(120, 60), kind === 'catalog' ? 300 : '180');
    await settle();
    h.api.hide(); h.flush();
    assert.equal(h.timers.size, 0);
    assert.equal(h.listeners.get('scroll').size, 0);
    assert.equal(h.listeners.get('resize').size, 0);
  });

  test(kind + ' stops repeated pages without duplicating cards', async () => {
    const h = pagingHarness(kind);
    h.api.load(true);
    h.respond(0, catalogBatch(0, 60), kind === 'catalog' ? 300 : '60');
    await settle(); h.fire();
    h.respond(1, catalogBatch(0, 60), kind === 'catalog' ? 300 : '120');
    await settle(); h.fire(); h.api.load(false);
    assert.equal(h.pending.length, 2);
    assert.equal((kind === 'catalog' ? h.api.state().items : h.api.state.items).length, 60);
  });
}

test('Downloads follows forward cursors through short and empty filtered pages, stopping on no progress', async () => {
  const h = browseHarness();
  h.api.load(true);
  h.respond(0, [{id:'first'}], '80');
  await settle(); h.fire();
  assert.match(h.pending[1].url, /startIndex=80&limit=60/);
  h.respond(1, [], '140');
  await settle(); h.fire();
  assert.match(h.pending[2].url, /startIndex=140&limit=60/);
  h.respond(2, [], '140');
  await settle(); h.fire(); h.api.load(false);
  assert.equal(h.pending.length, 3);
  assert.equal(h.api.state.startIndex, 140);
});

test('Downloads rejects invalid cursors and server mismatches without automatic retries', async () => {
  for (const [items, cursor] of [[[], 'NaN'], [[], '9007199254740992'], [[{id:'wrong',sourceServerId:'B'}], '60']]) {
    const h = browseHarness();
    h.api.load(true); h.respond(0, items, cursor);
    await settle(); h.api.load(false);
    assert.equal(h.pending.length, 1);
    assert.equal(h.api.state.items.length, 0);
    assert.equal(h.q('#fedBrowseRetry').style.display, '');
  }
});

test('Downloads activity and series drill-down disconnect and rearm the list sentinel', async () => {
  const h = browseHarness();
  h.api.load(true); h.respond(0, catalogBatch(0, 60), '60');
  await settle();
  h.api.view('activity'); h.fire();
  assert.equal(h.pending.length, 1);
  h.api.view('select'); h.fire();
  assert.equal(h.pending.length, 2);
  h.api.open(0);
  assert.match(h.pending[2].url, /\/Series\/id0\/Episodes/);
  h.respond(1, catalogBatch(60, 60), '120');
  await settle();
  assert.equal(h.api.state.items.length, 60);
  h.api.back(); h.fire();
  assert.equal(h.pending[3].url, h.pending[1].url);
  h.respond(2, [{id:'late-episode'}]);
  await settle();
  assert.equal(h.api.state.seriesEpisodes.length, 0);
});

test('catalog search and media resets replace in-flight results with the newest query', async () => {
  const h = catalogHarness();
  h.api.load(true);
  h.api.query('new title', 'Series');
  assert.match(h.pending[1].url, /startIndex=0&limit=60&type=Series&query=new%20title/);
  h.respond(1, [{id:'new'}], 1); await settle();
  h.respond(0, catalogBatch(0, 60), 300); await settle();
  assert.deepEqual(h.api.state().items, [{id:'new'}]);
  assert.equal(h.api.state().total, 1);
});

test('catalog lazily loads the next page when the sentinel scrolls into view', async () => {
  const h = catalogHarness();
  h.api.load(true);
  h.respond(0, catalogBatch(0, 60), 120);
  await settle(); await settle();
  assert.equal(h.api.state().items.length, 60);

  assert.equal(h.observers.length, 1, 'sentinel arms after the first full page');
  const sentinel = h.nodes.get('#fedCatalogSentinel');
  assert.deepEqual(h.observers[0].observing, [sentinel]);

  h.observers[0].fire([{ isIntersecting: false }]);
  assert.equal(h.pending.length, 1, 'off-screen sentinel does not fetch');

  h.observers[0].fire([{ isIntersecting: true }]);
  assert.equal(h.pending.length, 2, 'visible sentinel fetches the next page');
  assert.match(h.pending[1].url, /startIndex=60/);

  h.observers[0].fire([{ isIntersecting: true }]);
  assert.equal(h.pending.length, 2, 'in-flight page is not requested twice');

  h.respond(1, catalogBatch(60, 60), 120);
  await settle(); await settle();
  assert.equal(h.api.state().items.length, 120);
  assert.ok(h.observers[0].disconnected, 'observer releases when the list is exhausted');
});

// Jellyfin 12 disables X-Emby-Token by default. Exercise actual browser requests.
test('refresh now reports whether the background sync started and surfaces failures', () => {
  const refresh = configPage.match(/case 'refresh-cache':[\s\S]*?break;/);
  assert.ok(refresh, 'refresh-cache handler not found');
  assert.match(refresh[0], /res\.started/);
  assert.match(refresh[0], /res\.message/);
  assert.match(refresh[0], /showError\('Sync could not start: '/);
  assert.match(refresh[0], /setSaveMsg\('Sync could not start', true\)/);
  assert.match(refresh[0], /loadSyncStatus\(\)/);
});

function pickerHarness() {
  const start = configPage.indexOf('                    function friendlyType(');
  const endStart = configPage.indexOf('                    function buildAutoMappings(');
  assert.notEqual(start, -1, 'friendlyType not found');
  assert.notEqual(endStart, -1, 'buildAutoMappings not found');
  const end = configPage.indexOf('\n                    }', endStart) + '\n                    }'.length;
  const source = configPage.slice(start, end);
  assert.match(source, /retainUnavailableAutoSources/);

  const pending = [];
  const nodes = new Map();
  const q = (id) => {
    if (!nodes.has(id)) {
      nodes.set(id, { value: '', style: {}, innerHTML: '', textContent: '' });
    }
    return nodes.get(id);
  };
  const api = new Function('fedFetch', 'q', `
    var COLLECTION_TYPE_MAP = {
      movies: { mediaType: 'Movie', label: 'Movies' },
      tvshows: { mediaType: 'Series', label: 'TV Shows' }
    };
    var PICKER_TYPES = ['Movie', 'Series'];
    var pickerLibs = [];
    var pickerLoaded = false;
    var pickerUnavailableServerIds = [];
    var currentConfig = { RemoteServers: [], LibraryMappings: [] };
    var localLibrariesCache = [];
    var savedAuto = null;
    var saveCalls = 0;
    function loadLocalLibraries() { return Promise.resolve(localLibrariesCache); }
    function escapeHtml(x) { return String(x); }
    function readJson(r) { return r.json(); }
    function saveConfiguration() { saveCalls += 1; savedAuto = buildAutoMappings(); }
    function saveLibraries() { saveConfiguration(); }
    ${source}
    return {
      get pickerLoaded() { return pickerLoaded; },
      get pickerLibs() { return pickerLibs; },
      get unavailable() { return pickerUnavailableServerIds.slice(); },
      get savedAuto() { return savedAuto; },
      get saveCalls() { return saveCalls; },
      setConfig: function (c) { currentConfig = c; },
      load: loadLibraryPicker,
      mappings: buildAutoMappings
    };
  `)((url) => new Promise((resolve) => pending.push({ url, resolve })), q);

  return {
    api,
    pending,
    q,
    respond(index, body) {
      pending[index].resolve({ ok: true, json: async () => body });
    }
  };
}

function movieMapping(sources) {
  return {
    LocalLibraryName: 'Movies',
    MediaType: 'Movie',
    RemoteServerIds: sources.map((s) => s.ServerId),
    RemoteLibrarySources: sources,
    Enabled: true,
    AutoProvision: true,
    AutoManaged: true
  };
}

test('save keeps auto mappings for a friend whose libraries failed to load', async () => {
  const h = pickerHarness();
  h.api.setConfig({
    RemoteServers: [
      { Id: 'online', Name: 'Online', Enabled: true },
      { Id: 'offline', Name: 'Offline', Enabled: true }
    ],
    LibraryMappings: [movieMapping([
      { ServerId: 'online', ServerName: 'Online', RemoteLibraryId: 'lib-a', RemoteLibraryName: 'Films' },
      { ServerId: 'offline', ServerName: 'Offline', RemoteLibraryId: 'lib-b', RemoteLibraryName: 'Cinema' }
    ])]
  });

  h.api.load();
  assert.equal(h.pending[0].url, '/Plugins/Federation/GetRemoteLibraries');
  h.respond(0, {
    success: true,
    servers: [
      {
        serverId: 'online',
        serverName: 'Online',
        libraries: [{ id: 'lib-a', name: 'Films', collectionType: 'movies', itemCount: 3 }]
      },
      {
        serverId: 'offline',
        serverName: 'Offline',
        error: 'Failed to connect: timeout',
        libraries: []
      }
    ]
  });
  await settle();

  assert.equal(h.api.pickerLoaded, true);
  assert.deepEqual(h.api.unavailable, ['offline']);
  assert.equal(h.api.pickerLibs.length, 1);
  assert.equal(h.api.pickerLibs[0].serverId, 'online');
  assert.equal(h.api.pickerLibs[0].selected, true);

  const sources = h.api.mappings().flatMap((m) => m.RemoteLibrarySources);
  assert.ok(sources.some((s) => s.ServerId === 'online' && s.RemoteLibraryId === 'lib-a'));
  assert.ok(sources.some((s) => s.ServerId === 'offline' && s.RemoteLibraryId === 'lib-b'));

  h.api.pickerLibs[0].selected = false;
  const afterClear = h.api.mappings().flatMap((m) => m.RemoteLibrarySources);
  assert.equal(afterClear.some((s) => s.ServerId === 'online'), false);
  assert.ok(afterClear.some((s) => s.ServerId === 'offline' && s.RemoteLibraryId === 'lib-b'));
});

test('a newly connected friend is not auto-selected; the prompt save keeps offline auto mappings', async () => {
  const h = pickerHarness();
  h.api.setConfig({
    RemoteServers: [
      { Id: 'new', Name: 'New', Enabled: true },
      { Id: 'offline', Name: 'Offline', Enabled: true }
    ],
    LibraryMappings: [movieMapping([
      { ServerId: 'offline', ServerName: 'Offline', RemoteLibraryId: 'lib-b', RemoteLibraryName: 'Cinema' }
    ])]
  });

  let prompted = 0;
  h.api.load(() => { prompted += 1; });
  h.respond(0, {
    success: true,
    servers: [
      {
        serverId: 'new',
        serverName: 'New',
        libraries: [{ id: 'lib-c', name: 'New Films', collectionType: 'movies', itemCount: 1 }]
      },
      {
        serverId: 'offline',
        serverName: 'Offline',
        error: 'Failed to connect: timeout',
        libraries: []
      }
    ]
  });
  await settle();

  // The prompt is shown, but nothing is pulled in or saved until the user chooses.
  assert.equal(prompted, 1);
  assert.equal(h.api.saveCalls, 0);
  assert.equal(h.api.pickerLibs.find((l) => l.serverId === 'new').selected, false);
  const before = h.api.mappings().flatMap((m) => m.RemoteLibrarySources);
  assert.equal(before.some((s) => s.ServerId === 'new'), false);

  // Ticking their library in the prompt and saving adds it without wiping the offline friend.
  h.api.pickerLibs.find((l) => l.serverId === 'new').selected = true;
  const after = h.api.mappings().flatMap((m) => m.RemoteLibrarySources);
  assert.ok(after.some((s) => s.ServerId === 'new' && s.RemoteLibraryId === 'lib-c'));
  assert.ok(after.some((s) => s.ServerId === 'offline' && s.RemoteLibraryId === 'lib-b'));
});

test('new-friend prompt saves what to share and what to receive', async () => {
  const start = configPage.indexOf('                    function finishOnboarding(');
  assert.notEqual(start, -1, 'finishOnboarding not found');
  const end = configPage.indexOf('\n                    }\n', start) + '\n                    }'.length;
  const source = configPage.slice(start, end);

  const checked = (attrs, on) => ({ checked: on, getAttribute: (k) => attrs[k] });
  const boxes = {
    '.fedOnbRecv': [checked({ 'data-library': 'first' }, true), checked({ 'data-library': 'second' }, false)],
    '.fedOnbShare': [checked({ 'data-lib': 'movies', 'data-privacy-revision': 'opened' }, true), checked({ 'data-lib': 'music' }, false)]
  };
  const root = { innerHTML: '<x/>', querySelectorAll: (sel) => boxes[sel] || [] };
  const calls = [];
  const state = { saved: 0, loaded: 0, next: 0 };
  const pickerLibs = [{ serverId:'srv', libraryId:'first', selected:false }, { serverId:'srv', libraryId:'second', selected:true }];
  const server = { Id: 'srv', Name: 'Friend', ExcludedItemIds: ['x'] };

  const api = new Function('q', 'fedFetch', 'readJson', 'showError', 'pickerLibs', 'currentConfig', 'state', `
    var pickerLoaded = true;
    var onboardCurrentId = 'srv', onboardRevision=0, libraryRevision=0, librariesDirty=false, savingLibraries=false, pendingLibrarySave=null;
    function dashboardActive() { return true; }
    function saveConfiguration() { state.saved += 1; }
    function saveLibraries() { state.saved += 1; }
    function loadConfiguration() { state.loaded += 1; }
    function setLibrariesDirty(dirty) { librariesDirty = dirty; state.dirty = dirty; }
    function renderPicker() { state.redrawn = true; }
    function showNextOnboarding() { state.next += 1; }
    ${source}
    return finishOnboarding;
  `)(
    () => root,
    (url, opts) => { calls.push({ url, body: JSON.parse(opts.body) }); return Promise.resolve({ json: async () => ({ success: true }) }); },
    (r) => r.json(),
    (m) => { throw new Error(m); },
    pickerLibs,
    { RemoteServers: [server] },
    state
  );

  api(true);
  await settle();

  assert.equal(calls.length, 1);
  assert.match(calls[0].url, /Friends\/srv\/Sharing$/);
  assert.deepEqual(calls[0].body, { SharingRevision: 'opened', ShareAll: false, FolderIds: ['movies'], ExcludedItemIds: ['x'] });
  assert.equal(pickerLibs[0].selected, true);
  assert.equal(pickerLibs[1].selected, false);
  assert.ok(state.dirty && state.redrawn);
  assert.equal(state.saved, 1);
  assert.equal(state.next, 1);

  // "Decide later" changes nothing and just moves on.
  api(false);
  await settle();
  assert.equal(calls.length, 1);
  assert.equal(state.saved, 1);
  assert.equal(state.next, 2);
});

test('config page asks about every new friend instead of silently adopting their libraries', () => {
  assert.equal(configPage.includes('autoAdopt'), false);
  assert.match(configPage, /id="fedOnboardRoot"/);
  assert.match(configPage, /data-fed-action="onboard-save"/);
  assert.match(configPage, /data-fed-action="onboard-skip"/);
  assert.match(configPage, /loadLibraryPicker\(function \(\) \{[^]*?startOnboarding\(newlyConnectedIds\);/);
});

test('accepting a friend does not auto-save when the new friend failed to load', async () => {
  const h = pickerHarness();
  h.api.setConfig({
    RemoteServers: [
      { Id: 'new', Name: 'New', Enabled: true },
      { Id: 'online', Name: 'Online', Enabled: true }
    ],
    LibraryMappings: [movieMapping([
      { ServerId: 'online', ServerName: 'Online', RemoteLibraryId: 'lib-a', RemoteLibraryName: 'Films' }
    ])]
  });

  h.api.load();
  h.respond(0, {
    success: true,
    servers: [
      { serverId: 'new', serverName: 'New', error: 'Failed to connect: timeout', libraries: [] },
      {
        serverId: 'online',
        serverName: 'Online',
        libraries: [{ id: 'lib-a', name: 'Films', collectionType: 'movies', itemCount: 3 }]
      }
    ]
  });
  await settle();

  assert.equal(h.api.saveCalls, 0);
  assert.deepEqual(h.api.unavailable, ['new']);
  const sources = h.api.mappings().flatMap((m) => m.RemoteLibrarySources);
  assert.ok(sources.some((s) => s.ServerId === 'online' && s.RemoteLibraryId === 'lib-a'));
  assert.equal(sources.some((s) => s.ServerId === 'new'), false);
});

test('a reachable friend with zero libraries is not treated as a failed fetch', async () => {
  const h = pickerHarness();
  h.api.setConfig({
    RemoteServers: [{ Id: 'empty', Name: 'Empty', Enabled: true }],
    LibraryMappings: [movieMapping([
      { ServerId: 'empty', ServerName: 'Empty', RemoteLibraryId: 'lib-old', RemoteLibraryName: 'Gone' }
    ])]
  });

  h.api.load();
  h.respond(0, {
    success: true,
    servers: [{ serverId: 'empty', serverName: 'Empty', libraries: [] }]
  });
  await settle();

  assert.deepEqual(h.api.unavailable, []);
  assert.equal(h.api.pickerLibs.length, 0);
  assert.equal(h.api.mappings().length, 0);
});

function extractConfigFunction(name) {
  const start = configPage.indexOf('                    function ' + name + '(');
  assert.notEqual(start, -1, name + ' not found');
  const end = configPage.indexOf('\n                    }', start) + '\n                    }'.length;
  return configPage.slice(start, end);
}

function catalogHideUserHarness(options) {
  const source = ['existingUserRule', 'catalogSelectedIds', 'mergeItemIds', 'applyCatalogHideUser']
    .map((name) => extractConfigFunction(name))
    .join('\n');
  const posts = [];
  const nodes = new Map();
  const q = (id) => {
    if (!nodes.has(id)) {
      nodes.set(id, { value: '', style: {}, innerHTML: '', disabled: false, textContent: '' });
    }
    return nodes.get(id);
  };
  q('#fedCatalogFriendPick').value = 'friend-1';
  q('#fedCatalogUserPick').value = 'kid';
  const selected = {};
  (options.selectedIds || ['new-id']).forEach((id) => { selected[id] = true; });
  const api = new Function('fedFetch', 'q', `
    var catalogSelected = ${JSON.stringify(selected)}, catalogScope = 'outgoing', catalogBusy = false;
    function updateCatalogActionBar() {}
    var currentConfig = ${JSON.stringify(options.currentConfig)};
    var remoteUsersCache = { 'friend-1': { users: [{ id: 'kid', name: 'Kiddo' }] } };
    var catalogBlockedItemIdsByUser = ${JSON.stringify(options.cache || {})};
    function setCatalogStatus() {}
    function clearCatalogSelection() { catalogSelected = {}; }
    function loadCatalog() {}
    function loadConfiguration() { return Promise.resolve(); }
    function readJson(r) { return r.json(); }
    ${source}
    return {
      hide: applyCatalogHideUser,
      merge: mergeItemIds,
      cache: function () { return catalogBlockedItemIdsByUser; },
      select: function (ids) {
        catalogSelected = {};
        ids.forEach(function (id) { catalogSelected[id] = true; });
      }
    };
  `)((url, request) => {
    posts.push({ url, body: JSON.parse(request.body) });
    return Promise.resolve({ ok: true, json: async () => ({ success: true, message: 'Saved.' }) });
  }, q);
  return { api, posts };
}

test('catalog hide-from-user unions new ids with GET BlockedItemIds', async () => {
  const h = catalogHideUserHarness({
    selectedIds: ['item-new'],
    currentConfig: {
      RemoteServers: [{
        Id: 'friend-1',
        RemoteUserAccessRules: [{
          RemoteUserId: 'kid',
          Mode: 0,
          LibraryFolderIds: [],
          ItemIds: [],
          MaxAllowedRating: '',
          AllowDownload: true,
          BlockedItemIds: ['item-old']
        }]
      }]
    }
  });
  h.api.hide();
  await settle();
  assert.equal(h.posts.length, 1);
  assert.deepEqual(h.posts[0].body.BlockedItemIds, ['item-old', 'item-new']);
  assert.match(h.posts[0].url, /Friends\/friend-1\/RemoteUserRule/);
});

test('catalog hide-from-user keeps prior ids when GET omits BlockedItemIds', async () => {
  const h = catalogHideUserHarness({
    selectedIds: ['item-new'],
    cache: { 'friend-1::kid': ['item-old'] },
    currentConfig: {
      RemoteServers: [{
        Id: 'friend-1',
        RemoteUserAccessRules: [{
          RemoteUserId: 'kid',
          Mode: 0,
          LibraryFolderIds: [],
          ItemIds: [],
          AllowDownload: true
        }]
      }]
    }
  });
  h.api.hide();
  await settle();
  assert.deepEqual(h.posts[0].body.BlockedItemIds, ['item-old', 'item-new']);

  h.api.select(['item-newer']);
  h.api.hide();
  await settle();
  assert.deepEqual(h.posts[1].body.BlockedItemIds, ['item-old', 'item-new', 'item-newer']);
});

function poolMembershipHarness(success) {
  const source = ['addFriendToPool', 'invitePool'].map(extractConfigFunction).join('\n');
  const fetches = [];
  const nodes = new Map();
  const q = (sel) => {
    if (!nodes.has(sel)) {
      nodes.set(sel, { value: '', style: {}, innerHTML: '', textContent: '' });
    }
    return nodes.get(sel);
  };
  q('.fedPoolPick[data-friend="friend-1"]').value = 'pool-1';
  q('#fedPoolInvite-pool-1').value = 'https://friend.example';
  const api = new Function('fedFetch', 'q', `
    function cssEscape(value) { return value; }
    function setFriendPoolStatus() {}
    function setPoolStatus() {}
    function readJson(r) { return r.json(); }
    var loadPoolsCalls = 0;
    var loadInvitesCalls = 0;
    function loadPools() { loadPoolsCalls += 1; }
    function loadPoolInvites() { loadInvitesCalls += 1; }
    ${source}
    return {
      add: addFriendToPool,
      invite: invitePool,
      counts: function () { return { pools: loadPoolsCalls, invites: loadInvitesCalls }; }
    };
  `)((url, request) => {
    fetches.push({ url, body: request && request.body ? JSON.parse(request.body) : null });
    return Promise.resolve({ ok: true, json: async () => ({ success, message: 'ok' }) });
  }, q);
  return { api, fetches, q };
}

test('adding a friend to a pool and sending an invite refresh pool lists', async () => {
  const ok = poolMembershipHarness(true);
  ok.api.add('friend-1');
  ok.api.invite('pool-1');
  await settle();
  assert.equal(ok.fetches.length, 2);
  assert.match(ok.fetches[0].url, /Pools\/pool-1\/AddFriend/);
  assert.match(ok.fetches[1].url, /Pools\/pool-1\/Invite/);
  assert.deepEqual(ok.api.counts(), { pools: 2, invites: 2 });
  assert.equal(ok.q('#fedPoolInvite-pool-1').value, '');

  const fail = poolMembershipHarness(false);
  fail.api.add('friend-1');
  fail.api.invite('pool-1');
  await settle();
  assert.deepEqual(fail.api.counts(), { pools: 0, invites: 0 });
  assert.equal(fail.q('#fedPoolInvite-pool-1').value, 'https://friend.example');
});

test('badge requests authenticate with the supported Jellyfin 12 header', async () => {
  const { dom, requests } = makeWindow(true);
  await settle();
  await settle();
  assert.ok(requests.length > 0);
  for (const { url, options } of requests) {
    assert.equal(options.headers.Authorization, 'MediaBrowser Token="test-token"');
    assert.equal(options.headers['X-Emby-Token'], undefined);
    assert.ok(!url.includes('test-token'));
  }
  dom.window.close();
});

// ---------------------------------------------------------------------------
// Loading bar for slow federated starts
// ---------------------------------------------------------------------------

function makeLoadingWindow(options = {}) {
  const opts = Object.assign({
    overlay: true,
    estimate: { federated: true, seconds: 70, reason: 'This file is 93 Mbps but the connection to Friend runs at about 8 Mbps.', serverName: 'Friend' },
    fact: { text: 'Peter Falk had a glass eye.' },
    serverLabel: true,
    connection: null,
    federatedIds: { [itemId]: 'Friend' }
  }, options);
  const dom = new JSDOM(
    '<!doctype html><html><head></head><body></body></html>',
    { runScripts: 'outside-only', url: 'http://localhost/web/index.html#!/details?id=' + itemId }
  );
  const w = dom.window;
  let now = 1_000_000;
  const timeouts = [];
  const intervals = [];
  let nextId = 1;
  const fetched = [];
  const playbackInfoCalls = [];

  w.Date.now = () => now;
  w.setTimeout = (fn, ms) => { const id = nextId++; timeouts.push({ id, fn, at: now + (ms || 0) }); return id; };
  w.clearTimeout = (id) => { const i = timeouts.findIndex((t) => t.id === id); if (i >= 0) timeouts.splice(i, 1); };
  w.setInterval = (fn) => { const id = nextId++; intervals.push({ id, fn }); return id; };
  w.clearInterval = (id) => { const i = intervals.findIndex((t) => t.id === id); if (i >= 0) intervals.splice(i, 1); };
  w.requestAnimationFrame = (cb) => { cb(); return 1; };
  w.ApiClient = {
    getCurrentUser: () => Promise.resolve({ Policy: { IsAdministrator: false } }),
    accessToken: () => 'test-token',
    getPlaybackInfo: (...args) => { playbackInfoCalls.push(args); return Promise.resolve({ MediaSources: [] }); }
  };
  w.fetch = (url) => {
    const u = String(url);
    fetched.push(u);
    let data = {};
    if (u.includes('ClientCatalog')) data = { items: opts.federatedIds, unavailableIds: [] };
    if (u.includes('ClientSettings')) data = { showFederatedCloudBadges: false, loadingOverlay: opts.overlay, playbackServerLabel: opts.serverLabel };
    if (u.includes('Playback/Connection')) data = opts.connection || { federated: true, friend: 'Friend', itemId: itemId };
    if (u.includes('StartEstimate')) data = opts.estimate;
    if (u.includes('FunFact')) data = opts.fact;
    if (u.includes('DisabledIds') || u.endsWith('/Downloads')) data = [];
    return Promise.resolve({ ok: true, json: () => Promise.resolve(data) });
  };
  w.eval(badgeScript);

  // Moves the virtual clock forward one second at a time, running due timers and the
  // once-a-second tick, exactly as the browser would.
  function advance(ms) {
    let left = ms;
    while (left > 0) {
      const step = Math.min(1000, left);
      now += step;
      left -= step;
      timeouts.filter((t) => t.at <= now).forEach((t) => {
        timeouts.splice(timeouts.indexOf(t), 1);
        t.fn();
      });
      intervals.slice().forEach((t) => t.fn());
    }
  }

  return {
    dom,
    fetched,
    playbackInfoCalls,
    advance,
    overlay: () => w.document.getElementById('federation-loading-overlay'),
    label: () => w.document.getElementById('federation-server-label'),
    play: (video) => video.dispatchEvent(new w.Event('playing')),
    move: () => w.document.dispatchEvent(new w.Event('mousemove')),
    closePlayer: (video) => { video.dispatchEvent(new w.Event('emptied')); video.remove(); },
    text: (selector) => { const n = w.document.querySelector('#federation-loading-overlay ' + selector); return n ? n.textContent : null; },
    press: (id = itemId) => w.ApiClient.getPlaybackInfo(id, { UserId: 'u' }),
    addVideo: (state = {}) => {
      const v = w.document.createElement('video');
      Object.defineProperty(v, 'paused', { value: state.paused !== false, configurable: true });
      Object.defineProperty(v, 'currentTime', { value: state.currentTime || 0, configurable: true });
      Object.defineProperty(v, 'readyState', { value: state.readyState || 0, configurable: true });
      w.document.body.appendChild(v);
      return v;
    }
  };
}

async function ready(h) {
  await settle(); await settle(); await settle(); await settle();
  return h;
}

test('loading bar stays hidden for the first 1.5 s, then shows the projection, reason and a fun fact', async () => {
  const h = await ready(makeLoadingWindow());
  h.press();
  await settle(); await settle();
  assert.equal(h.overlay(), null);

  h.advance(1500);
  await settle(); await settle();

  assert.ok(h.overlay());
  assert.match(h.text(".fl-time"), /^Starting in about 1 min \d+ s$/);
  assert.match(h.text('.fl-reason'), /93 Mbps/);
  assert.equal(h.text('.fl-fact'), 'Fun fact: Peter Falk had a glass eye.');
});

test('loading bar counts down, then admits it is taking longer than projected', async () => {
  const h = await ready(makeLoadingWindow({ estimate: { federated: true, seconds: 30, reason: 'r', serverName: 'Friend' } }));
  h.press();
  h.advance(1500); await settle(); await settle();
  h.addVideo();
  assert.match(h.text('.fl-time'), /^Starting in about 2\d s$/);

  h.advance(10000);
  assert.match(h.text('.fl-time'), /^Starting in about 1\d s$/);

  h.advance(25000);
  assert.match(h.text('.fl-time'), /Almost there/);
  const fill = h.dom.window.document.querySelector('#federation-loading-overlay .fl-fill');
  assert.ok(parseFloat(fill.style.width) <= 95);
});

test('loading bar formats long waits in minutes', async () => {
  const h = await ready(makeLoadingWindow({ estimate: { federated: true, seconds: 130, reason: 'r', serverName: 'Friend' } }));
  h.press();
  h.advance(1500); await settle(); await settle();
  assert.match(h.text('.fl-time'), /^Starting in about 2 min \d+ s$/);
});

test('loading bar disappears as soon as the video is actually playing', async () => {
  const h = await ready(makeLoadingWindow());
  h.press();
  const video = h.addVideo();
  h.advance(1500); await settle(); await settle();
  assert.ok(h.overlay());

  video.dispatchEvent(new h.dom.window.Event('playing'));

  assert.equal(h.overlay(), null);
});

test('loading bar is never shown when video is already playing at the 1.5 s mark', async () => {
  const h = await ready(makeLoadingWindow());
  h.press();
  h.addVideo({ paused: false, currentTime: 3, readyState: 4 });
  h.advance(1500); await settle(); await settle();
  assert.equal(h.overlay(), null);
});

test('loading bar is removed when the player is closed before playback starts', async () => {
  const h = await ready(makeLoadingWindow());
  h.press();
  const video = h.addVideo();
  h.advance(2000); await settle(); await settle();
  assert.ok(h.overlay());

  video.remove();
  h.advance(1000);

  assert.equal(h.overlay(), null);
});

test('loading bar gives up if no player ever appears', async () => {
  const h = await ready(makeLoadingWindow());
  h.press();
  h.advance(2000); await settle(); await settle();
  assert.ok(h.overlay());

  h.advance(30000);

  assert.equal(h.overlay(), null);
});

test('loading bar ignores titles that are not federated, without asking the server for an estimate', async () => {
  const h = await ready(makeLoadingWindow());
  h.press('22222222222222222222222222222222');
  h.advance(3000); await settle(); await settle();
  assert.equal(h.overlay(), null);
  assert.equal(h.fetched.filter((u) => u.includes('StartEstimate')).length, 0);
});

test('loading bar can be switched off by the server setting', async () => {
  const h = await ready(makeLoadingWindow({ overlay: false }));
  h.press();
  h.advance(3000); await settle(); await settle();
  assert.equal(h.overlay(), null);
  assert.equal(h.fetched.filter((u) => u.includes('StartEstimate')).length, 0);
});

test('loading bar without a measurement shows an indeterminate bar, not a made-up number', async () => {
  const h = await ready(makeLoadingWindow({ estimate: { federated: true, seconds: null, reason: 'Speed not measured yet.', serverName: 'Friend' } }));
  h.press();
  h.advance(1500); await settle(); await settle();
  h.addVideo();
  assert.match(h.text('.fl-time'), /^Getting things ready/);
  assert.ok(h.dom.window.document.querySelector('#federation-loading-overlay .fl-fill').classList.contains('fl-indeterminate'));
});

test('loading bar shows server text as text, never as markup', async () => {
  const hostile = '<img src=x onerror="window.__pwned=1">';
  const h = await ready(makeLoadingWindow({
    estimate: { federated: true, seconds: 20, reason: hostile, serverName: 'Friend' },
    fact: { text: hostile }
  }));
  h.press();
  h.advance(1500); await settle(); await settle();
  assert.equal(h.dom.window.document.querySelectorAll('#federation-loading-overlay img').length, 0);
  assert.equal(h.text('.fl-reason'), hostile);
  assert.equal(h.text('.fl-fact'), 'Fun fact: ' + hostile);
});

test('repeated playback-info requests for one play keep a single bar and a single estimate request', async () => {
  const h = await ready(makeLoadingWindow());
  h.press(); h.press(); h.press();
  h.advance(1500); await settle(); await settle();
  assert.equal(h.dom.window.document.querySelectorAll('#federation-loading-overlay').length, 1);
  assert.equal(h.fetched.filter((u) => u.includes('StartEstimate')).length, 1);
});

test('loading bar rotates the fun fact every 12 seconds', async () => {
  const h = await ready(makeLoadingWindow());
  h.press();
  h.addVideo();
  h.advance(1500); await settle(); await settle();
  const before = h.fetched.filter((u) => u.includes('FunFact')).length;
  h.advance(12000); await settle();
  assert.ok(h.fetched.filter((u) => u.includes('FunFact')).length > before);
});

test('loading bar never blocks the player and leaves the original playback request untouched', async () => {
  const h = await ready(makeLoadingWindow());
  const result = h.press();
  assert.equal(h.playbackInfoCalls.length, 1);
  assert.equal(h.playbackInfoCalls[0][0], itemId);
  assert.deepEqual(await result, { MediaSources: [] });

  h.advance(1500); await settle(); await settle();
  const style = h.dom.window.document.getElementById('federation-loading-style').textContent;
  assert.match(style, /#federation-loading-overlay\{[^}]*pointer-events:none/);
});

test('a failing estimate or fun-fact request still leaves a working bar', async () => {
  const h = await ready(makeLoadingWindow());
  h.dom.window.fetch = () => Promise.reject(new Error('offline'));
  h.press();
  h.addVideo();
  h.advance(1500); await settle(); await settle();
  assert.ok(h.overlay());
  assert.match(h.text('.fl-time'), /^Getting things ready/);
});

test('settings page exposes the loading bar and fast-start switches and wires them to load and save', () => {
  for (const [id, property] of [
    ['fedChkLoadingOverlay', 'LoadingOverlay'],
    ['fedChkLoadingFunFacts', 'LoadingFunFacts'],
    ['fedChkFastStart', 'FastStartProbing']
  ]) {
    assert.match(configPage, new RegExp('<input type="checkbox" id="' + id + '"'), id + ' checkbox is on the page');
    assert.match(configPage, new RegExp("q\\('#" + id + "'\\)\\.checked = currentConfig\\." + property + ' !== false'), property + ' is loaded, defaulting on');
    assert.match(configPage, new RegExp(property + ": q\\('#" + id + "'\\)\\.checked"), property + ' is saved');
  }
});

test('the fun-fact setting says plainly that nothing about the viewer or their media is sent', () => {
  assert.match(configPage, /sends nothing about you or your media/);
});

test('admin page and web scripts use solid colours only (owner preference: no gradients)', () => {
  assert.doesNotMatch(configPage, /gradient\(/i);
  assert.doesNotMatch(badgeScript, /gradient\(/i);
});

test('admin tab row is one scrollable row and switchTab keeps the active tab in view', () => {
  const tabRules = configPage.match(/#federationConfigPage \.fed-tabs \{[^}]*\}/g);
  assert.equal(tabRules.length, 1, 'exactly one .fed-tabs rule');
  assert.match(tabRules[0], /flex-wrap:\s*nowrap/);
  assert.match(tabRules[0], /overflow-x:\s*auto/);
  assert.equal((configPage.match(/\.fed-tab-btn\.fed-tab-btn-active \{ opacity/g) || []).length, 1, 'one active-tab rule outside forced-colors');
  assert.ok(!configPage.includes('gradient('));

  const start = configPage.indexOf('                    function switchTab(');
  const end = configPage.indexOf('\n                    }', start) + '\n                    }'.length;
  const dom = new JSDOM('<div id="p"><button class="fed-tab-btn fed-tab-btn-active" data-tab="friends"></button>' +
    '<button class="fed-tab-btn" data-tab="log"></button><div class="fed-tabpanel" data-tab-panel="log"></div></div>');
  const doc = dom.window.document;
  const calls = [];
  doc.querySelectorAll('.fed-tab-btn').forEach(btn => {
    btn.scrollIntoView = function (opts) { calls.push([this.getAttribute('data-tab'), opts]); };
  });
  const switchTab = new Function('document', `
    var TAB_NAMES = ['friends','log'], activeTab = 'friends', catalogLoaded = true, catalogLoading = false, catalogFailed = false;
    var downloadView = 'select', TAB_STORAGE_KEY = 'k', localStorage = {setItem(){}};
    function q(s) { return document.querySelector(s); }
    function qa(s) { return Array.prototype.slice.call(document.querySelectorAll(s)); }
    function armCatalogSentinel() {} function armBrowseSentinel() {} function noop() {}
    var loadDownloads = noop, loadLogs = noop, clearLogBadge = noop, loadBrowseServers = noop, populateCatalogFriendPick = noop,
      loadCatalog = noop, stopWatchdog = noop, startPairingPoll = noop, stopPairingPoll = noop, syncPairingPoll = noop, setDownloadView = noop, loadBrowseItems = noop;
    ${configPage.slice(start, end)}
    return switchTab;
  `)(doc);
  try { switchTab('log'); } catch (e) { /* later lazy-load steps may need more globals */ }
  assert.equal(doc.querySelector('.fed-tab-btn-active').getAttribute('data-tab'), 'log');
  assert.deepEqual(calls, [['log', { block: 'nearest', inline: 'nearest' }]]);
  dom.window.close();
});

function plexGuidedImport() {
  const block = plexPage.match(/(var plexStateText = \{[\s\S]*?)\n {20}function loadConfiguration/);
  assert.ok(block, 'guided Plex import script not found');
  const dom = new JSDOM(plexPage);
  const doc = dom.window.document;
  const posts = [];
  const helpers = {
    q: (sel) => doc.querySelector(sel),
    qa: (sel) => Array.from(doc.querySelectorAll(sel)),
    escapeHtml: (v) => String(v).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;'),
    setFedStatus: () => {},
    setPlexStep: () => {},
    loadPlexSetup: () => {},
    plexMetaCall: (method, apiPath, body) => { posts.push({ method, apiPath, body }); return Promise.resolve({ Results: [] }); }
  };
  const state = 'var plexImportPlanData = null; var plexMapRows = [];';
  const api = new Function(...Object.keys(helpers), state + block[1] + '\nreturn { renderPlexPlan, plexImport, renderPlexMapRows, setRows: (r) => { plexMapRows = r; }, updatePlexImportButton };');
  return { doc, posts, ...api(...Object.values(helpers)) };
}

test('guided Plex import lists each library, escapes Plex names, and only offers usable ones', () => {
  const ui = plexGuidedImport();
  ui.renderPlexPlan({ Sections: [
    { Key: '1', Title: '<img src=x onerror=alert(1)>', Type: 'movie', State: 'Ready', Folders: [{ PlexPath: 'D:\\Movies', LocalPath: '/mnt/movies', Found: true }] },
    { Key: '2', Title: 'TV', Type: 'show', State: 'Missing', Folders: [{ PlexPath: '/tv', LocalPath: '/tv', Found: false }] },
    { Key: '3', Title: 'Kids', Type: 'movie', State: 'Linked', LibraryName: 'Family', Folders: [{ PlexPath: '/kids', LocalPath: '/kids', Found: true }] }
  ] });

  assert.equal(ui.doc.querySelector('#fedPlexImportList img'), null);
  const picks = [...ui.doc.querySelectorAll('.fedPlexImportPick')];
  assert.deepEqual(picks.map((c) => [c.getAttribute('data-value'), c.checked, c.disabled]), [['1', true, false], ['2', false, true], ['3', true, false]]);
  assert.equal(ui.doc.querySelector('#fedPlexImportBtn').textContent, 'Bring 2 libraries into Jellyfin');
  assert.ok(ui.doc.querySelector('#fedPlexMapBox').open, 'folder rewrites open when a library is missing');
  assert.match(ui.doc.querySelector('#fedPlexImportList').textContent, /D:\\Movies → \/mnt\/movies/);
  assert.match(ui.doc.querySelector('#fedPlexImportIntro').textContent, /1 of your Plex libraries/);

  picks[0].checked = false;
  ui.updatePlexImportButton();
  assert.equal(ui.doc.querySelector('#fedPlexImportBtn').textContent, 'Bring 1 library into Jellyfin');
});

test('guided Plex import posts the chosen libraries with only complete folder rewrites', () => {
  const ui = plexGuidedImport();
  ui.setRows([{ From: 'D:\\Media', To: '/mnt/media' }, { From: '/half', To: '' }]);
  ui.renderPlexMapRows();
  ui.renderPlexPlan({ Sections: [{ Key: '7', Title: 'Movies', Type: 'movie', State: 'Ready', Folders: [] }] });
  ui.plexImport();

  const post = ui.posts.find((p) => p.apiPath === 'Import');
  assert.deepEqual(post.body, { SectionKeys: ['7'], PathMappings: [{ From: 'D:\\Media', To: '/mnt/media' }] });
});

function syncStatusFunctions() {
  const block = configPage.match(/\/\* sync-status:start \*\/([\s\S]*?)\/\* sync-status:end \*\//);
  assert.ok(block, 'sync status block not found');
  const helpers = ['escapeHtml', 'formatBytes'].map((name) => {
    const fn = configPage.match(new RegExp('function ' + name + '\\([\\s\\S]*?\\n {20}\\}\\n'));
    assert.ok(fn, name + ' not found');
    return fn[0];
  }).join('\n');
  return new Function('document', helpers + block[1] + '\nreturn { describeLibrarySync, renderSyncStatusHtml, syncRunSummary, nextStep };')(new JSDOM('').window.document);
}

test('sync status shows per-library plan, progress, outcome and plain-language failures', () => {
  const { describeLibrarySync, renderSyncStatusHtml, syncRunSummary } = syncStatusFunctions();
  const now = Date.parse('2026-10-16T12:00:00Z');
  const base = { key: 'k', serverName: 'Anna', remoteLibraryName: 'Movies', localLibraryName: 'Movies', toRemove: 0, bytesReceived: 0 };

  const downloading = describeLibrarySync({ ...base, state: 'downloading', mode: 'changes', total: 12400, toDownload: 230, downloaded: 115, toRemove: 3 }, now);
  assert.equal(downloading.label, 'Downloading 115 of 230');
  assert.equal(downloading.progress, 0.5);
  assert.deepEqual(downloading.facts, ['12,400 items', '115 left', '3 to remove']);

  const done = describeLibrarySync({ ...base, state: 'done', mode: 'changes', total: 12400, toDownload: 0, downloaded: 0, bytesReceived: 2048, lastSuccessUtc: '2026-10-16T11:55:00Z' }, now);
  assert.equal(done.label, 'Up to date');
  const reused = describeLibrarySync({ ...base, state: 'done', mode: 'external', reused: true, total: 30, downloaded: 0, lastSuccessUtc: '2026-10-16T11:55:00Z' }, now);
  assert.equal(reused.label, 'Using saved catalog');
  assert.deepEqual(reused.facts, ['30 items', 'last synced 5 min ago']);
  assert.match(configPage, /Flex.{1,60}six hours/i);
  assert.equal(done.tone, 'ok');
  assert.deepEqual(done.facts, ['12,400 items', 'no changes', '2.0 KB received', 'last synced 5 min ago']);
  const doneWithWork = describeLibrarySync({ ...base, state: 'done', mode: 'changes', total: 50, toDownload: 7, downloaded: 7, toRemove: 2, removed: 2 }, now);
  assert.deepEqual(doneWithWork.facts, ['50 items', '7 downloaded', '2 removed']);

  const failed = describeLibrarySync({ ...base, state: 'failed', error: "Couldn't reach Anna, or it didn't answer as a Federation server. Titles already here were kept." }, now);
  assert.equal(failed.tone, 'bad');
  assert.match(failed.error, /Couldn't reach Anna/);
  assert.ok(failed.facts.includes('never synced successfully'));

  const legacy = describeLibrarySync({ ...base, state: 'downloading', mode: 'legacy', downloaded: 400, toDownload: 0 }, now);
  assert.equal(legacy.label, 'Downloading all titles · 400 so far');
  assert.match(legacy.note, /older Federation version/);

  const checking = describeLibrarySync({ ...base, state: 'checking', toDownload: 0, downloaded: 0 }, now);
  assert.equal(checking.label, 'Checking what Anna has…');

  const ready = describeLibrarySync({ ...base, state: 'ready', mode: 'changes', total: 50, toDownload: 4, downloaded: 0 }, now);
  assert.equal(ready.label, 'Checked · queued');
  assert.deepEqual(ready.facts, ['50 items', '4 to download']);
  assert.equal(describeLibrarySync({ ...base, state: 'ready', mode: 'changes', total: 50, toDownload: 0, downloaded: 0 }, now).label, 'Checked · no changes');

  const waiting = describeLibrarySync({ ...base, state: 'done', mode: 'changes', total: 50, toDownload: 0, downloaded: 0, waitingRemovals: 3 }, now);
  assert.match(waiting.note, /^3 titles are missing on Anna's server and will be removed at the next sync/);
  const heldLib = { ...base, state: 'done', mode: 'changes', total: 500, toDownload: 0, downloaded: 0, heldRemovals: 120 };
  assert.match(describeLibrarySync(heldLib, now).held, /^120 titles are no longer on Anna's server/);
  const heldHtml = renderSyncStatusHtml({ libraries: [heldLib] }, now);
  assert.match(heldHtml, /data-fed-action="confirm-removal" data-sync-key="k" data-count="120">Remove 120 titles<\/button>/);

  const html = renderSyncStatusHtml({ libraries: [{ ...base, serverName: '<b>Anna</b>', state: 'done', mode: 'changes', total: 1, toDownload: 0, downloaded: 0 }] }, now);
  assert.ok(html.includes('&lt;b&gt;Anna&lt;/b&gt;'), 'friend names are escaped');
  assert.match(renderSyncStatusHtml({ libraries: [] }, now), /No friend libraries are picked yet/);

  // One full resync button per local library, even when several friends feed it.
  const merged = renderSyncStatusHtml({ libraries: [
    { ...base, key: 'a', state: 'done', mode: 'changes', total: 1, toDownload: 0, downloaded: 0 },
    { ...base, key: 'b', serverName: 'Ben', state: 'done', mode: 'changes', total: 1, toDownload: 0, downloaded: 0 },
    { ...base, key: 'c', localLibraryName: 'Music', state: 'done', mode: 'changes', total: 1, toDownload: 0, downloaded: 0 }
  ] }, now);
  assert.equal((merged.match(/data-fed-action="full-resync"/g) || []).length, 2);
  assert.match(merged, /data-fed-action="full-resync" data-library="Movies">Full resync of Movies<\/button>/);
  assert.match(merged, /data-library="Music">Full resync of Music</);
  assert.match(renderSyncStatusHtml({ running: true, libraries: [{ ...base, state: 'downloading', mode: 'changes', toDownload: 2, downloaded: 1 }] }, now), /data-fed-action="full-resync" data-library="Movies" disabled/);

  assert.equal(
    syncRunSummary({ libraries: [
      { ...base, state: 'done', toDownload: 10, downloaded: 10 },
      { ...base, state: 'downloading', toDownload: 30, downloaded: 5 }
    ] }),
    'Syncing · 1 of 2 libraries finished · 15 of 40 titles downloaded');
});

test('refresh starts a background sync and the page polls per-library status', () => {
  assert.match(configPage, /\/Plugins\/Federation\/Refresh\?background=true/);
  assert.match(configPage, /\/Plugins\/Federation\/Sync\/Status/);
  assert.match(configPage, /id="fedSyncStatusList"/);
  assert.match(configPage, /clearInterval\(syncStatusPollInterval\)/);
});

test('friend requests choose shared libraries before sending or accepting', () => {
  assert.match(configPage, /data-fed-action="new-friend-open"[^>]*>Add a friend</);
  assert.match(configPage, /id="fedNewFriend" class="fed-subcard" style="display:none;"/);
  const send = configPage.match(/function sendFriendRequest\(\) \{[\s\S]*?\n {20}\}/);
  assert.ok(send, 'sendFriendRequest not found');
  assert.match(send[0], /readShareChooser\('new'\)/);
  assert.match(send[0], /ShareAll: sharing\.ShareAll, FolderIds: sharing\.FolderIds/);
  const accept = configPage.match(/function acceptFriendRequest\(id\) \{[\s\S]*?\n {20}\}/);
  assert.ok(accept, 'acceptFriendRequest not found');
  assert.match(accept[0], /readShareChooser\('accept-' \+ id\)/);
  assert.match(configPage, /data-fed-action="accept-friend-choose"/);
  assert.match(configPage, /function addDiscoveredFriend\(url\) \{[\s\S]*?showNewFriendDialog\(true, url\)/);

  const chooser = configPage.match(/function renderShareChooser\(group\) \{[\s\S]*?\n {20}\}/);
  const reader = configPage.match(/function readShareChooser\(group\) \{[\s\S]*?\n {20}\}/);
  const escape = configPage.match(/function escapeHtml\([\s\S]*?\n {20}\}\n/);
  const fns = new Function('document', 'var shareChoices = {}; var localLibrariesCache = [{ id: "m", name: "Movies" }, { id: "s", name: "Shows" }];\n'
    + escape[0] + chooser[0] + reader[0] + '\nreturn { renderShareChooser, readShareChooser, shareChoices };')(new JSDOM('').window.document);
  const html = fns.renderShareChooser('new');
  assert.equal((html.match(/ checked/g) || []).length, 0, 'nothing is shared by default');
  assert.match(html, /Share all my libraries, including ones added later/);
  assert.match(html, /data-lib="m"[^>]*> Movies/);
  assert.deepEqual(fns.readShareChooser('new'), { ShareAll: false, FolderIds: [] });
  fns.shareChoices['new'].FolderIds.push('s');
  assert.deepEqual(fns.readShareChooser('new'), { ShareAll: false, FolderIds: ['s'] });
});

test('custom library types have readable names, and music is recognisable', () => {
  assert.match(configPage, /MusicAlbum: 'Music \(albums with songs\)'/);
  assert.match(configPage, /Audio: 'Music \(songs, with their albums\)'/);
  assert.match(configPage, /escapeHtml\(CUSTOM_TYPE_LABELS\[t\] \|\| t\)/);
});

function makeFavoritesWindow(sections, items, userId = 'user-1') {
  const dom = new JSDOM(
    '<!doctype html><html><head></head><body>'
      + '<div id="favoritesTab" class="tabContent pageTabContent is-active"><div class="sections"><div class="verticalSection">native</div></div></div>'
      + '</body></html>',
    { runScripts: 'outside-only', url: 'http://localhost/web/index.html#/home?tab=1' }
  );
  const calls = [];
  const itemQueries = [];
  let currentUser = userId;
  dom.window.ApiClient = {
    getCurrentUser: () => Promise.resolve({ Policy: { IsAdministrator: false } }),
    getCurrentUserId: () => currentUser,
    serverId: () => 'srv',
    accessToken: () => 'test-token',
    getScaledImageUrl: (id, opts) => '/Items/' + id + '/Images/Primary?tag=' + opts.tag,
    getItems: (uid, query) => {
      itemQueries.push({ uid, query });
      return Promise.resolve({ Items: items });
    }
  };
  dom.window.fetch = (url) => {
    calls.push(String(url));
    let data = {};
    if (String(url).includes('ClientCatalog')) data = { items: {}, unavailableIds: [] };
    if (String(url).includes('ClientSettings')) data = { showFederatedCloudBadges: false };
    if (String(url).includes('FriendFavorites')) data = { enabled: true, sections };
    return Promise.resolve({ ok: true, json: () => Promise.resolve(data) });
  };
  dom.window.setInterval = () => 0;
  dom.window.requestAnimationFrame = (callback) => dom.window.setTimeout(callback, 0);
  dom.window.eval(badgeScript);
  return { dom, calls, itemQueries, setUser: (id) => { currentUser = id; } };
}

async function settleMany(times = 8) {
  for (let i = 0; i < times; i++) { await settle(); }
}

test("friends' favorites appear as one row per friend below the native favorites", async () => {
  const items = [
    { Id: 'aaa', Name: 'Dune <Part Two>', Type: 'Movie', ProductionYear: 2024, ImageTags: { Primary: 't1' } },
    { Id: 'bbb', Name: 'Pilot', Type: 'Episode', SeriesName: 'Show', ImageTags: {} },
    { Id: 'ccc', Name: 'Song', Type: 'Audio', AlbumArtist: 'Band', ImageTags: { Primary: 't3' } }
  ];
  const { dom, calls, itemQueries } = makeFavoritesWindow([
    { serverId: 'f1', name: 'friend-a', itemIds: ['bbb', 'aaa'] },
    { serverId: 'f2', name: 'slow-peer', itemIds: ['ccc', 'gone'] },
    { serverId: 'f3', name: 'Empty', itemIds: ['gone'] }
  ], items);
  await settleMany();

  assert.ok(calls.some((url) => url.endsWith('/Plugins/Federation/FriendFavorites')));
  assert.equal(itemQueries.length, 1);
  assert.equal(itemQueries[0].uid, 'user-1');
  const doc = dom.window.document;
  const tab = doc.getElementById('favoritesTab');
  assert.equal(tab.querySelector('.sections').textContent, 'native');
  const sections = [...tab.querySelectorAll('.federation-favorites-section')];
  assert.deepEqual(sections.map((s) => s.querySelector('.sectionTitle').textContent), ['Favorites on friend-a', 'Favorites on slow-peer']);
  const first = [...sections[0].querySelectorAll('.federation-fav-card')];
  assert.deepEqual(first.map((a) => a.getAttribute('data-id')), ['bbb', 'aaa']);
  assert.equal(first[1].getAttribute('href'), '#/details?id=aaa&serverId=srv');
  assert.equal(first[1].querySelector('.federation-fav-title').textContent, 'Dune <Part Two>');
  assert.equal(first[1].querySelector('img').getAttribute('src'), '/Items/aaa/Images/Primary?tag=t1');
  assert.ok(first[0].classList.contains('federation-fav-backdrop'));
  assert.ok(first[0].querySelector('.federation-fav-noart'));
  assert.equal(first[0].querySelector('.federation-fav-sub').textContent, 'Show');
  assert.ok(sections[1].querySelector('.federation-fav-square'));
  assert.equal(tab.querySelector('part'), null);
  dom.window.close();
});

test("friends' favorites stay empty and quiet when there is nothing to show", async () => {
  const { dom, itemQueries } = makeFavoritesWindow([], []);
  await settleMany();
  assert.equal(itemQueries.length, 0);
  assert.equal(dom.window.document.querySelectorAll('.federation-favorites-section').length, 0);
  dom.window.close();
});

test("friends' favorites rows use solid colours only", () => {
  const css = badgeScript.slice(badgeScript.indexOf('.federation-favorites-row'), badgeScript.indexOf("].join('');"));
  assert.ok(css.length > 0);
  assert.equal(/gradient/i.test(css), false);
});

test("admin page has the friends' favorites switches wired to their own settings route", () => {
  assert.ok(configPage.includes('id="fedChkShowFriendsFavorites"'));
  assert.ok(configPage.includes('id="fedChkShareFavoritesWithFriends"'));
  // No save button: the card saves itself through its own route.
  assert.match(configPage, /id="fedFavoritesCard" data-fed-save="favorites"/);
  assert.match(configPage, /favorites: function \(\) \{ saveFavoritesSettings\(\); \}/);
  assert.match(configPage, /fedFetch\('\/Plugins\/Federation\/Settings\/Favorites', \{\s*method: 'POST'/);
  assert.match(configPage, /loadRemoteTranscodeSettings\(\);\s*loadFavoritesSettings\(\);/);
});

test('admin page has the direct link switch, per-friend mode and retry wired to their own routes', () => {
  assert.ok(configPage.includes('id="fedChkEnableDirectLink"'));
  // Opt-in and labelled beta: a direct link shows friends this home's address.
  assert.match(configPage, /<input type="checkbox" id="fedChkEnableDirectLink" class="emby-checkbox fed-check" \/>/);
  assert.match(configPage, /Direct links with friends <span class="fed-pill fed-pill-off">Beta<\/span>/);
  assert.match(configPage, /chk\.checked = res\.Enabled === true;/);
  const linkDom = new JSDOM(configPage);
  assert.ok(linkDom.window.document.querySelector('#fedDirectLinkCard').closest('details[data-fed-group="network"]'), 'the switch sits under Settings → Connection');
  linkDom.window.close();
  assert.match(configPage, /id="fedDirectLinkCard" data-fed-save="direct-link"/);
  assert.match(configPage, /'direct-link': function \(\) \{ saveDirectLinkSettings\(\); \}/);
  assert.match(configPage, /case 'direct-link-retry':\s*retryDirectLink\(t\.getAttribute\('data-id'\)\);/);
  assert.match(configPage, /fedFetch\('\/Plugins\/Federation\/Settings\/DirectLink', \{\s*method: 'POST'/);
  assert.match(configPage, /'\/Plugins\/Federation\/Friends\/' \+ encodeURIComponent\(serverId\) \+ '\/DirectLink'/);
  assert.match(configPage, /fedFetch\('\/Plugins\/Federation\/DirectLink\/Status'\)/);
  assert.match(configPage, /classList\.contains\('fedDirectLinkMode'\)/);
  // Re-rendering the Friends list keeps the last status instead of "Checking…".
  assert.match(configPage, /c\.innerHTML = html;\s*renderFriendHealth\(\);\s*applyDirectLinkStatus\(\);/);
  assert.match(configPage, /if \(s\.Id === serverId\) \{ s\.DirectLinkMode = mode; \}/);
});

function makeSyncPlayMenu(menuIds, status, groups = []) {
  const items = menuIds.map((id) => '<button class="listItem actionSheetMenuItem" data-id="' + id + '">' + id + '</button>').join('');
  const dom = new JSDOM(
    '<!doctype html><html><head></head><body>'
      + '<div class="dialog syncPlayGroupMenu"><h1 class="actionSheetTitle">qa-admin\'s group</h1><div class="actionSheetScroller">' + items + '</div></div>'
      + '</body></html>',
    { runScripts: 'outside-only', url: 'http://localhost/web/index.html#/home' }
  );
  const posts = [];
  dom.window.ApiClient = {
    getCurrentUser: () => Promise.resolve({ Policy: { IsAdministrator: false } }),
    getCurrentUserId: () => 'u1',
    accessToken: () => 'test-token',
    getSyncPlayGroups: () => Promise.resolve({ json: () => Promise.resolve(groups) })
  };
  dom.window.fetch = (url, options) => {
    const u = String(url);
    let data = {};
    if (u.includes('ClientCatalog')) data = { items: {}, unavailableIds: [] };
    if (u.includes('ClientSettings')) data = { showFederatedCloudBadges: false };
    if (u.includes('/Party/Status/')) data = status;
    if (options && options.method === 'POST') { posts.push({ url: u, body: JSON.parse(options.body || '{}') }); data = { success: true, message: 'Friends can join from their group list.' }; }
    return Promise.resolve({ ok: true, json: () => Promise.resolve(data) });
  };
  dom.window.setInterval = () => 0;
  dom.window.requestAnimationFrame = (callback) => dom.window.setTimeout(callback, 0);
  dom.window.eval(badgeScript);
  return { dom, posts };
}

test('group menu offers "New group with friends" next to "New group" for viewers who may host', async () => {
  const { dom, posts } = makeSyncPlayMenu(['new-group'], { shared: false, hostedHere: false, friends: [], canHost: true });
  await settleMany();
  const item = dom.window.document.querySelector('.federation-party-item');
  assert.ok(item);
  assert.equal(item.textContent.trim(), 'New group with friends');
  // Empty data-id: the menu's own handler just closes (an unknown id would be "joined").
  assert.equal(item.getAttribute('data-id'), '');
  assert.equal(item.previousElementSibling.getAttribute('data-id'), 'new-group');
  item.click();
  await settleMany();
  assert.equal(posts.length, 1);
  assert.match(posts[0].url, /\/Plugins\/Federation\/Party$/);
  dom.window.close();
});

test('group menu hides the friends entry from viewers who may not host', async () => {
  const { dom } = makeSyncPlayMenu(['new-group'], { shared: false, hostedHere: false, friends: [], canHost: false });
  await settleMany();
  assert.equal(dom.window.document.querySelector('.federation-party-item'), null);
  dom.window.close();
});

test('inside a group the menu offers "Invite friends", or says who it is shared with', async () => {
  const groups = [{ GroupId: 'g1', GroupName: "qa-admin's group", Participants: ['qa-admin'] }];
  const invite = makeSyncPlayMenu(['settings', 'leave-group'], { shared: false, hostedHere: false, friends: [], canHost: true }, groups);
  await settleMany();
  const item = invite.dom.window.document.querySelector('.federation-party-item');
  assert.equal(item.textContent.trim(), 'Invite friends');
  assert.equal(item.nextElementSibling.getAttribute('data-id'), 'leave-group');
  item.click();
  await settleMany();
  assert.deepEqual(invite.posts[0].body, { GroupId: 'g1' });
  invite.dom.window.close();

  const shared = makeSyncPlayMenu(['leave-group'], { shared: true, hostedHere: true, friends: ['friend-a'], canHost: true }, groups);
  await settleMany();
  assert.equal(shared.dom.window.document.querySelector('.federation-party-item').textContent.trim(), 'Watching with friend-a');
  shared.dom.window.close();
});

test("admin page has the watch party switches wired to their own settings route", () => {
  assert.ok(configPage.includes('id="fedChkHostWatchParties"'));
  assert.ok(configPage.includes('id="fedChkJoinWatchParties"'));
  assert.match(configPage, /id="fedWatchPartyCard" data-fed-save="watch-parties"/);
  assert.match(configPage, /'watch-parties': function \(\) \{ saveWatchPartySettings\(\); \}/);
  assert.match(configPage, /fedFetch\('\/Plugins\/Federation\/Settings\/WatchParties', \{\s*method: 'POST'/);
  assert.match(configPage, /loadFavoritesSettings\(\);\s*loadWatchPartySettings\(\);/);
});

function routeFetch(dom, routes) {
  const posts = [];
  dom.window.fetch = (url, options) => {
    const u = String(url);
    if (options && options.method === 'POST') { posts.push({ url: u, body: JSON.parse(options.body || '{}') }); }
    const match = Object.keys(routes).find((key) => u.includes(key));
    const data = match ? routes[match] : {};
    return Promise.resolve({ ok: true, json: () => Promise.resolve(data) });
  };
  return posts;
}

test('server download asks where to save, with the default preselected', async () => {
  const { dom } = makeWindow(true);
  await settleMany();
  const posts = routeFetch(dom, {
    '/Download/Destinations': {
      defaultDestination: 'auto',
      options: [{ id: 'library:Movies', name: 'Movies', path: '/media/movies' }, { id: 'library:Shows', name: 'Shows', path: '/media/tv' }]
    },
    '/Plugins/Federation/Download': { operationId: 'op1', success: true }
  });
  const doc = dom.window.document;
  doc.querySelector('.btnMoreCommands').click();
  await settleMany();
  const item = [...doc.querySelectorAll('.federation-actionsheet-item')].find((b) => b.textContent.trim() === 'Download to this server');
  item.click();
  await settleMany();

  const dialog = doc.querySelector('.federation-dest');
  assert.ok(dialog);
  const values = [...dialog.querySelectorAll('input[name="federation-dest"]')].map((r) => r.value);
  assert.deepEqual(values, ['auto', 'library:Movies', 'library:Shows', 'separate', 'folder:']);
  assert.equal(dialog.querySelector('input[name="federation-dest"]:checked').value, 'auto');
  assert.equal(posts.length, 0);

  dialog.querySelector('input[value="library:Shows"]').checked = true;
  dialog.querySelector('.federation-dest-go').click();
  await settleMany();
  assert.equal(doc.querySelector('.federation-dest'), null);
  assert.equal(posts.length, 1);
  assert.match(posts[0].url, /\/Plugins\/Federation\/Download$/);
  assert.deepEqual(posts[0].body, { ItemId: itemId, Destination: 'library:Shows' });
  dom.window.close();
});

test('server download into a new folder needs a name, and can become the default', async () => {
  const { dom } = makeWindow(true);
  await settleMany();
  const posts = routeFetch(dom, {
    '/Download/Destinations': { defaultDestination: 'library:Movies', options: [{ id: 'library:Movies', name: 'Movies', path: '/media/movies' }] },
    '/Settings/DownloadDestination': { success: true },
    '/Plugins/Federation/Download': { operationId: 'op1', success: true }
  });
  const doc = dom.window.document;
  doc.querySelector('.btnMoreCommands').click();
  await settleMany();
  [...doc.querySelectorAll('.federation-actionsheet-item')].find((b) => b.textContent.trim() === 'Download to this server').click();
  await settleMany();

  const dialog = doc.querySelector('.federation-dest');
  assert.equal(dialog.querySelector('input[name="federation-dest"]:checked').value, 'library:Movies');
  dialog.querySelector('input[value="folder:"]').checked = true;
  dialog.querySelector('.federation-dest-go').click();
  await settleMany();
  assert.ok(doc.querySelector('.federation-dest'));
  assert.match(dialog.querySelector('.federation-dest-error').textContent, /folder name/);

  dialog.querySelector('.federation-dest-new').value = 'From friends';
  dialog.querySelector('.federation-dest-remember input').checked = true;
  dialog.querySelector('.federation-dest-go').click();
  await settleMany();
  assert.deepEqual(posts.map((p) => p.url.replace(/^.*\/Plugins\/Federation\//, '')), ['Settings/DownloadDestination', 'Download']);
  assert.deepEqual(posts[0].body, { Destination: 'folder:From friends' });
  assert.equal(posts[1].body.Destination, 'folder:From friends');
  dom.window.close();
});

test('cancelling the destination dialog starts nothing', async () => {
  const { dom } = makeWindow(true);
  await settleMany();
  const posts = routeFetch(dom, { '/Download/Destinations': { defaultDestination: 'auto', options: [] } });
  const doc = dom.window.document;
  doc.querySelector('.btnMoreCommands').click();
  await settleMany();
  [...doc.querySelectorAll('.federation-actionsheet-item')].find((b) => b.textContent.trim() === 'Download to this server').click();
  await settleMany();
  doc.querySelector('.federation-dest-actions button').click();
  await settleMany();
  assert.equal(doc.querySelector('.federation-dest'), null);
  assert.equal(posts.length, 0);
  dom.window.close();
});

test('dashboard downloads have a "Save to" choice sent with the batch', () => {
  assert.ok(configPage.includes('id="fedDownloadDest"'));
  assert.ok(configPage.includes('id="fedDownloadDestFolder"'));
  assert.match(configPage, /case 'save-download-dest':\s*saveDownloadDestination\(\);/);
  assert.match(configPage, /Destination: destination,\s*Items: items\.map/);
  assert.match(configPage, /Season: item\.parentIndexNumber != null/);
  assert.match(configPage, /loadWatchPartySettings\(\);\s*loadDownloadDestinations\(\);/);
});

function makePlayerStats(connection) {
  const dom = new JSDOM(
    '<!doctype html><html><head></head><body>'
      + '<div class="playerStats"><div class="playerStats-content"><div class="playerStats-stats">'
      + '<div class="playerStats-stat playerStats-stat-header"><div class="playerStats-stat-label">Playback Info</div><div class="playerStats-stat-value"></div></div>'
      + '</div></div></div></body></html>',
    { runScripts: 'outside-only', url: 'http://localhost/web/index.html#/video' }
  );
  const calls = [];
  dom.window.ApiClient = { getCurrentUser: () => Promise.resolve({ Policy: { IsAdministrator: false } }), accessToken: () => 'test-token' };
  const intervals = [];
  dom.window.ApiClient.getPlaybackInfo = () => Promise.resolve({});
  dom.window.fetch = (url, options) => {
    const u = String(url);
    calls.push(u);
    let data = {};
    if (u.includes('ClientCatalog')) data = { items: {}, unavailableIds: [] };
    if (u.includes('ClientSettings')) data = { showFederatedCloudBadges: false };
    if (u.includes('/Playback/Connection')) {
      if (typeof connection === 'function') return connection(options);
      data = connection;
    }
    return Promise.resolve({ ok: true, json: () => Promise.resolve(data) });
  };
  dom.window.setInterval = fn => intervals.push(fn);
  dom.window.requestAnimationFrame = (callback) => dom.window.setTimeout(callback, 0);
  dom.window.eval(badgeScript);
  return { dom, calls, intervals };
}

test('Playback Info gets a Federation block for friends\' titles, and keeps it across re-renders', async () => {
  const { dom, calls } = makePlayerStats({
    federated: true,
    friend: 'friend-a',
    route: 'friend-converts',
    routeText: 'friend-a converts it and sends it straight to this player',
    playMethod: 'Transcode',
    conversion: 'friend-a',
    originalContainer: 'mkv',
    originalVideoCodec: 'hevc',
    originalAudioCodec: 'eac3',
    originalBitrate: 59000000,
    deliveredContainer: 'ts',
    deliveredVideoCodec: 'h264',
    deliveredAudioCodec: 'aac',
    deliveredBitrate: 12000000,
    transcodeReasons: 'VideoCodecNotSupported',
    placement: 'Friend converts (full hardware conversion)',
    latencyMs: 42,
    linkMbps: 87.4,
    capMbps: 20,
    friendHardware: 'RX 6600 + Ryzen 5 (12 threads); hardware encodes H264, HEVC',
    alsoOn: ['slow-peer']
  });
  await settleMany();
  const doc = dom.window.document;
  assert.ok(calls.some((u) => u.endsWith('/Plugins/Federation/Playback/Connection')));
  const block = doc.querySelector('.playerStats-stats .federation-stats');
  assert.ok(block);
  const rows = [...block.querySelectorAll('.playerStats-stat')].map((r) => [r.querySelector('.playerStats-stat-label').textContent, r.querySelector('.playerStats-stat-value').textContent]);
  assert.deepEqual(rows, [
    ['Federation', ''],
    ['Friend', 'friend-a'],
    ['Playback', 'Transcode'],
    ['Route', 'friend-a converts it and sends it straight to this player'],
    ['Conversion', 'friend-a'],
    ['Original', 'mkv / hevc / eac3 · 59 Mbps'],
    ['Delivered', 'ts / h264 / aac · 12 Mbps'],
    ['Conversion reason', 'VideoCodecNotSupported'],
    ['Placement reason', 'Friend converts (full hardware conversion)'],
    ['Round trip', '42 ms'],
    ['Between servers', '87 Mbps'],
    ['Bitrate cap', '20 Mbps'],
    ['friend-a converts with', 'RX 6600 + Ryzen 5 (12 threads); hardware encodes H264, HEVC'],
    ['Also on', 'slow-peer']
  ]);
  assert.ok(block.querySelector('.playerStats-stat-header'));

  // jellyfin-web replaces the panel's contents every second.
  doc.querySelector('.playerStats-stats').innerHTML = '<div class="playerStats-stat"><div class="playerStats-stat-label">Player</div><div class="playerStats-stat-value">Html Video Player</div></div>';
  await settleMany();
  assert.equal(doc.querySelectorAll('.federation-stats').length, 1);
  assert.equal(calls.filter((u) => u.includes('/Playback/Connection')).length, 1);
  dom.window.close();
});

test('route telemetry sends bounded numeric observations without media URLs or tokens', async () => {
  const { dom } = makePlayerStats({
    federated: true,
    itemId: '11111111111111111111111111111111',
    serverId: 'friend-a',
    remoteItemId: '22222222222222222222222222222222',
    route: 'friend-converts',
    routeText: 'friend-a converts it'
  });
  await settleMany();
  const originalFetch = dom.window.fetch;
  const bodies = [];
  dom.window.fetch = (url, options) => {
    if (String(url).includes('/Playback/Metrics')) bodies.push(options.body);
    return originalFetch(url, options);
  };
  dom.window.__federationRouteTelemetry.observe([
    { name: 'https://owner.example/Plugins/Federation/Peer/Play/secret-token/videos/22222222222222222222222222222222/main.m3u8?api_key=secret', encodedBodySize: 1000000, duration: 500 },
    { name: 'https://owner.example/Plugins/Federation/Peer/Play/other-secret/videos/33333333333333333333333333333333/main.m3u8', encodedBodySize: 9000000, duration: 500 }
  ]);
  await dom.window.__federationRouteTelemetry.flush();
  assert.equal(bodies.length, 1);
  const body = JSON.parse(bodies[0]);
  assert.equal(body.bytes, 1000000);
  assert.equal(body.durationMs, 500);
  assert.equal(body.itemId, '11111111111111111111111111111111');
  assert.equal(body.serverId, 'friend-a');
  assert.doesNotMatch(bodies[0], /owner\.example|secret|m3u8|api_key/);
  assert.equal(dom.window.__federationRouteTelemetry.matches('https://owner.example/Plugins/Federation/DirectStream/33333333333333333333333333333333?token=secret', { serverId: 'friend-a', remoteItemId: '22222222222222222222222222222222', route: 'direct' }), false);
  dom.window.close();
});

test('Playback Info stays untouched for this server\'s own titles and when the panel is closed', async () => {
  const own = makePlayerStats({ federated: false });
  await settleMany();
  assert.equal(own.dom.window.document.querySelector('.federation-stats'), null);
  own.dom.window.close();

  const closed = makePlayerStats({ federated: true, friend: 'x', routeText: 'y' });
  closed.dom.window.document.querySelector('.playerStats').classList.add('hide');
  await settleMany();
  assert.equal(closed.calls.some((u) => u.includes('/Playback/Connection')), false);
  closed.dom.window.close();
});

test('destination dialog and Playback Info block use solid colours only', () => {
  const css = badgeScript.slice(badgeScript.indexOf('.federation-dest-backdrop'), badgeScript.indexOf("].join('');"));
  assert.ok(css.length > 0);
  assert.equal(/gradient/i.test(css), false);
});

test('admin page has the viewer and hardware cards wired to their own settings routes', () => {
  assert.ok(configPage.includes('id="fedChkShowFriendsViewers"'));
  assert.ok(configPage.includes('id="fedChkShareViewersWithFriends"'));
  assert.ok(configPage.includes('id="fedChkSmartPlacement"'));
  assert.ok(configPage.includes('id="fedSelHardwareMode"'));
  assert.match(configPage, /viewers: function \(\) \{ saveViewerSettings\(\); \}/);
  assert.match(configPage, /hardware: function \(\) \{ saveHardwareSettings\(\); \}/);
  assert.match(configPage, /fedFetch\('\/Plugins\/Federation\/Settings\/Hardware', \{\s*method: 'POST'/);
  assert.match(configPage, /loadViewerSettings\(\);\s*loadHardwareSettings\(\);/);
});

test('friend-to-friend viewer and hardware routes check the friend; panel route needs a login', () => {
  const controller = fs.readFileSync(path.join(root, 'Configuration/FederationPluginController.cs'), 'utf8');
  for (const [route, method] of [['Peer/Viewers', 'PeerViewers'], ['Peer/Hardware', 'PeerHardware']]) {
    const block = controller.match(new RegExp('\\[Http(?:Get|Post)\\("' + route.replace('/', '\\/') + '"\\)\\][\\s\\S]*?public [^(]*' + method + '\\([\\s\\S]*?ResolveCaller'));
    assert.ok(block, route + ' not found or does not resolve the calling friend');
  }

  const panel = controller.match(/\[HttpGet\("Playback\/Connection"\)\][\s\S]*?public async Task<IActionResult> GetPlaybackConnection\(/);
  assert.ok(panel);
  assert.match(panel[0], /\[Authorize\]/);
  assert.doesNotMatch(panel[0], /AllowAnonymous/);

  for (const route of ['Settings/Viewers', 'Settings/Hardware', 'Settings/DownloadDestination', 'Download/Destinations']) {
    const block = controller.match(new RegExp('\\[Http(?:Get|Post)\\("' + route.replace('/', '\\/') + '"\\)\\]\\s*\\[Authorize\\(Policy = "RequiresElevation"\\)\\]'));
    assert.ok(block, route + ' must require an administrator');
  }
});

test('download ring skips rewriting when the shown value is unchanged', () => {
  const fn = badgeScript.match(/function applyDownloadRing\(container, pct, sizePx\) \{[\s\S]*?\n  \}\n/);
  assert.ok(fn, 'applyDownloadRing not found');
  assert.match(fn[0], /data-ring-state/);
  assert.ok(fn[0].indexOf("getAttribute('data-ring-state') === shown") < fn[0].indexOf('ring.innerHTML'));
});

test('download progress poll retries non-OK replies with a cap instead of dying', () => {
  const fn = badgeScript.match(/function pollDownloadProgress\([\s\S]*?\n  \}\n/);
  assert.ok(fn, 'pollDownloadProgress not found');
  assert.match(fn[0], /res\.ok \? res\.json\(\) : \{ retry: true \}/);
  assert.match(fn[0], /failures > 8/);
  assert.match(fn[0], /delete pollingOperations\[operationId\]/);
  assert.match(fn[0], /\.catch\(retryOrStop\)/);
});

function makePopularWindow(sections, items, fail = false) {
  const dom = new JSDOM(
    '<!doctype html><html><head></head><body>'
      + '<div id="homeTab" class="tabContent pageTabContent is-active"><div class="sections"><div class="verticalSection">native</div></div></div>'
      + '</body></html>',
    { runScripts: 'outside-only', url: 'http://localhost/web/index.html#/home' }
  );
  const calls = [];
  const itemQueries = [];
  dom.window.ApiClient = {
    getCurrentUser: () => Promise.resolve({ Policy: { IsAdministrator: false } }),
    getCurrentUserId: () => 'user-1',
    serverId: () => 'srv',
    accessToken: () => 'test-token',
    getScaledImageUrl: (id, opts) => '/Items/' + id + '/Images/Primary?tag=' + opts.tag,
    getItems: (uid, query) => {
      itemQueries.push({ uid, query });
      return Promise.resolve({ Items: items });
    }
  };
  dom.window.fetch = (url) => {
    calls.push(String(url));
    let data = {};
    if (String(url).includes('ClientCatalog')) data = { items: {}, unavailableIds: [] };
    if (String(url).includes('ClientSettings')) data = { showFederatedCloudBadges: false };
    if (String(url).includes('FriendPopular')) {
      if (fail) return Promise.resolve({ ok: false, status: 500, json: () => Promise.resolve({}) });
      data = { enabled: true, sections };
    }
    return Promise.resolve({ ok: true, json: () => Promise.resolve(data) });
  };
  dom.window.setInterval = () => 0;
  dom.window.requestAnimationFrame = (callback) => dom.window.setTimeout(callback, 0);
  dom.window.eval(badgeScript);
  return { dom, calls, itemQueries };
}

test("popular titles appear on the Home tab as one row per friend, most popular first", async () => {
  const items = [
    { Id: 'aaa', Name: 'Dune', Type: 'Movie', ProductionYear: 2024, ImageTags: { Primary: 't1' } },
    { Id: 'bbb', Name: 'Show', Type: 'Series', ImageTags: {} }
  ];
  const { dom, calls } = makePopularWindow([
    { serverId: 'f1', name: 'friend-a', itemIds: ['bbb', 'aaa'] },
    { serverId: 'f2', name: 'Empty', itemIds: ['gone'] }
  ], items);
  await settleMany();

  assert.ok(calls.some((url) => url.endsWith('/Plugins/Federation/FriendPopular')));
  const tab = dom.window.document.getElementById('homeTab');
  assert.equal(tab.querySelector('.sections').textContent, 'native');
  const sections = [...tab.querySelectorAll('.federation-popular-section')];
  assert.deepEqual(sections.map((s) => s.querySelector('.sectionTitle').textContent), ['Popular on friend-a']);
  assert.deepEqual([...sections[0].querySelectorAll('.federation-fav-card')].map((a) => a.getAttribute('data-id')), ['bbb', 'aaa']);
  dom.window.close();
});

test("a failed popular load is not retried on every page change", async () => {
  const { dom, calls } = makePopularWindow([], [], true);
  await settleMany();
  for (let i = 0; i < 4; i++) {
    dom.window.document.body.appendChild(dom.window.document.createElement('div'));
    await settleMany();
  }
  assert.equal(calls.filter((url) => url.endsWith('/Plugins/Federation/FriendPopular')).length, 1);
  dom.window.close();
});

test("popular rows stay absent and quiet when there is nothing to show", async () => {
  const { dom, itemQueries } = makePopularWindow([], []);
  await settleMany();
  assert.equal(itemQueries.length, 0);
  assert.equal(dom.window.document.querySelectorAll('.federation-popular-section').length, 0);
  assert.equal(dom.window.document.querySelectorAll('.federation-friend-popular').length, 0);
  dom.window.close();
});

test("admin page has the popular switches saved with the favorites settings", () => {
  assert.ok(configPage.includes('id="fedChkShowFriendsPopular"'));
  assert.ok(configPage.includes('id="fedChkSharePopularWithFriends"'));
  assert.match(configPage, /body: JSON\.stringify\(privacyChanges\('favorites'\)\)/);
});

test('Integrations tab is routable, discovery-only, and escapes catalog metadata', () => {
  // Folded into Settings → Add-ons; the list loads when that section opens.
  assert.match(configPage, /data-fed-group="addons"[\s\S]{0,200}id="fedPanelIntegrations"/);
  assert.match(configPage, /d\.getAttribute\('data-fed-group'\) === 'addons'\) \{\s*loadIntegrations\(false\);/);
  assert.match(configPage, /integrations: 'advanced'/);
  assert.match(configPage, /case 'load-integrations':/);
  assert.match(configPage, /escapeHtml\(entry\.summary\)/);
  assert.match(configPage, /escapeHtml\(entry\.publisher\)/);
  assert.match(configPage, /rel="noopener noreferrer nofollow"/);
  assert.doesNotMatch(configPage, /fetch\(entry\.(package|script|html)/);
});

test('beta features sit beside their settings, and pairing stays off and closed', () => {
  assert.doesNotMatch(configPage, /data-tab="beta"/);
  assert.match(configPage, /<input type="checkbox" id="fedChkEnablePairing" class="emby-checkbox fed-check" disabled \/>/);
  const dom = new JSDOM(configPage);
  const d = dom.window.document;
  assert.equal(d.getElementById('fedChkEnablePairing').checked, false);
  const pairing = d.getElementById('fedPairingCard');
  assert.equal(pairing.tagName, 'DETAILS');
  assert.equal(pairing.open, false, 'unavailable, so closed');
  assert.ok(pairing.closest('details[data-fed-group="network"]'));
  assert.ok(pairing.contains(d.getElementById('fedPairPortFirst')) && pairing.contains(d.getElementById('fedPairPortLast')));
  assert.ok(d.getElementById('fedChkAdaptivePlayback').closest('details[data-fed-group="playback"]'));
  assert.ok(d.getElementById('fedPairingSteps').hidden, 'the steps that cannot be used are not shown');
  dom.window.close();
});


test('pairing actions and routes are wired', () => {
  for (const a of ['pairing-make', 'pairing-answer', 'pairing-complete', 'pairing-confirm', 'pairing-cancel']) {
    assert.ok(configPage.includes("case '" + a + "':"), a);
  }
  assert.match(configPage, /id="fedPairingCard" data-fed-save="pairing"/);
  assert.match(configPage, /pairing: function \(\) \{ savePairingSettings\(\); \}/);
  assert.ok(configPage.includes("'/Plugins/Federation/Settings/Pairing'"));
  assert.ok(configPage.includes("'/Plugins/Federation/Pairing/Offer'"));
  assert.ok(configPage.includes("'/Plugins/Federation/Pairing/Answer'"));
  assert.ok(configPage.includes("'/Plugins/Federation/Pairing/Complete'"));
  assert.ok(configPage.includes("'/Plugins/Federation/Pairing/Status'"));
  assert.ok(configPage.includes("'/Plugins/Federation/Pairing/' + encodeURIComponent(id) + '/Confirm'"));
  assert.ok(configPage.includes("confirmPairing(t.getAttribute('data-id'), t.getAttribute('data-safety-number'))"));
  assert.ok(configPage.includes("'POST', { SafetyNumber: safetyNumber }, '#fedPairingFriendStatus'"));
  assert.ok(configPage.includes("'/Plugins/Federation/Pairing/Offer/' + encodeURIComponent(id), 'DELETE'"));
  // Polled only while the pairing section is open on the Settings tab.
  assert.match(configPage, /activeTab === 'advanced' && card && card\.open && \(!group \|\| group\.open\)\) \{\s*startPairingPoll\(\);\s*\} else \{\s*stopPairingPoll\(\);/);
  assert.ok(configPage.includes('escapeHtml(f.CallsItself)'));
  assert.ok(configPage.includes('escapeHtml(f.SafetyNumber)'));
  assert.equal(/gradient/i.test(configPage.slice(configPage.indexOf('fed-pair-code'), configPage.indexOf('fed-pair-code') + 600)), false);
  assert.equal(/gradient/i.test(configPage), false);
});

test('pairing status renders untrusted text safely and gates the confirm button', () => {
  const block = configPage.match(/(var pairingTimer = null;[\s\S]*?)\n {20}function loadPairingStatus/);
  assert.ok(block, 'pairing render script not found');
  const dom = new JSDOM(configPage);
  const doc = dom.window.document;
  const helpers = {
    q: (sel) => doc.querySelector(sel), autosaveTimers: {},
    escapeHtml: (v) => (v === null || v === undefined ? '' : String(v).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;'))
  };
  const api = new Function(...Object.keys(helpers), block[1] + '\nreturn { renderPairingStatus };')(...Object.values(helpers));
  const friend = (extra) => Object.assign({ ServerId: 'abc', Name: 'Pal', CallsItself: '<img src=x onerror=alert(1)>', State: 'connecting', Detail: '<b>d</b>', SafetyNumber: '12345 <i>6</i>', Confirmed: false, FriendConfirmed: false, Ready: false }, extra);
  api.renderPairingStatus({ HybridVersion: 2, Enabled: true, Available: true, PortFirst: 40000, PortLast: 40010, PendingCodes: [{ Id: 'p1', Expires: '2030-01-01T00:00:00Z', Port: 40001 }], Friends: [friend()] });
  const list = doc.getElementById('fedPairingFriends');
  assert.equal(list.querySelector('img'), null);
  assert.equal(list.querySelector('b'), null);
  assert.equal(list.querySelector('i'), null);
  assert.match(list.textContent, /calls itself <img src=x onerror=alert\(1\)>/);
  assert.equal(list.querySelector('.fedPairConfirmChk'), null, 'an incomplete or malformed number cannot be confirmed');
  api.renderPairingStatus({ HybridVersion: 2, Enabled: true, Available: true, PendingCodes: [{ Id:'p1', Expires:'2030-01-01T00:00:00Z' }],
    Friends: [friend({ SafetyNumber: '12345 12345 12345 12345 12345 12345' })] });
  assert.ok(doc.querySelector('[data-fed-action="pairing-cancel"][data-id="p1"]'));
  assert.equal(doc.getElementById('fedChkEnablePairing').checked, true);
  const btn = list.querySelector('[data-fed-action="pairing-confirm"]');
  assert.equal(btn.disabled, true, 'confirm is disabled until the box is ticked');
  assert.equal(btn.getAttribute('data-id'), 'abc');
  assert.equal(btn.getAttribute('data-safety-number'), '12345 12345 12345 12345 12345 12345');
  list.querySelector('.fedPairConfirmChk').checked = true;
  api.renderPairingStatus({ HybridVersion: 2, Enabled: true, Available: true, Friends: [friend({ SafetyNumber: '98765 43210 12345 12345 12345 12345' })] });
  const refreshed = list.querySelector('[data-fed-action="pairing-confirm"]');
  assert.equal(refreshed.getAttribute('data-safety-number'), '98765 43210 12345 12345 12345 12345');
  assert.equal(refreshed.disabled, true, 'approval does not carry over to a changed safety number');
  assert.equal(list.querySelector('.fedPairConfirmChk').checked, false);
  api.renderPairingStatus({ HybridVersion: 2, Enabled: true, Available: true, Friends: [friend({ Confirmed: true })] });
  assert.match(list.textContent, /Waiting for your friend to confirm/);
  api.renderPairingStatus({ HybridVersion: 2, Enabled: true, Available: true, Friends: [friend({ Confirmed: true, FriendConfirmed: true, Ready: true })] });
  assert.match(list.textContent, /Ready\. Choose what to share/);
  api.renderPairingStatus({ HybridVersion: 2, Available: false, Reason: 'no UDP', Friends: [] });
  assert.match(doc.getElementById('fedPairingSummary').textContent, /Pairing is unavailable on this server/);
});

test('dynamic CSS selectors safely match hostile quote and backslash IDs', () => {
  const dom = new JSDOM('<div class="fedDirectLinkLine"></div><div class="fedDirectLinkLine" data-id="other"></div>');
  const source = configPage.match(/function cssEscape\([\s\S]*?\n {20}\}\n/);
  assert.ok(source, 'cssEscape not found');
  const escape = new Function('window', source[0] + '\nreturn cssEscape;')(dom.window.window);
  const hostile = 'friend\\"] , [data-id="other';
  const expected = dom.window.document.querySelector('.fedDirectLinkLine');
  expected.setAttribute('data-id', hostile);
  const selected = dom.window.document.querySelector('.fedDirectLinkLine[data-id="' + escape(hostile) + '"]');
  assert.equal(selected, expected);
  assert.notEqual(selected.getAttribute('data-id'), 'other');
  dom.window.close();
});

test('HTML helper escapes quoted attribute breakouts and pool icons are escaped', () => {
  const dom = new JSDOM('');
  const source = configPage.match(/function escapeHtml\([\s\S]*?\n {20}\}\n/);
  assert.ok(source, 'escapeHtml not found');
  const escape = new Function('document', source[0] + '\nreturn escapeHtml;')(dom.window.document);
  const hostile = '" onerror="globalThis.compromised=true\' data-x=';
  const html = '<img src="data:image/png;base64,' + escape(hostile) + '" alt="" />';
  const rendered = new JSDOM(html);
  const image = rendered.window.document.querySelector('img');
  assert.equal(image.getAttribute('onerror'), null);
  assert.equal(rendered.window.compromised, undefined);
  assert.match(configPage, /data:image\/png;base64,' \+ escapeHtml\(p\.IconBase64\)/);
  dom.window.close();
  rendered.window.close();
});

// ---------------------------------------------------------------------------
// "Playing from <server>" chip
// ---------------------------------------------------------------------------

test('server label names the server on playing and hides itself again', async () => {
  const h = await ready(makeLoadingWindow());
  h.press();
  await settle(); await settle();
  const video = h.addVideo({ paused: false, currentTime: 5, readyState: 4 });
  h.play(video);
  await settle(); await settle();

  assert.ok(h.label());
  assert.equal(h.label().textContent, 'Playing from Friend');

  h.advance(4100);
  assert.equal(h.label(), null);
});

test('server label comes back when the viewer moves the mouse, without duplicating', async () => {
  const h = await ready(makeLoadingWindow());
  h.press();
  await settle(); await settle();
  const video = h.addVideo({ paused: false, currentTime: 5, readyState: 4 });
  h.play(video);
  await settle(); await settle();
  h.advance(4100);
  assert.equal(h.label(), null);

  h.move();
  assert.ok(h.label());
  h.move();
  h.play(video);
  assert.equal(h.dom.window.document.querySelectorAll('#federation-server-label').length, 1);
});

test('server label uses the live connection server when a title is on several servers', async () => {
  const h = await ready(makeLoadingWindow({
    connection: { federated: true, friend: 'VPS', itemId: itemId }
  }));
  h.press();
  await settle(); await settle();
  const video = h.addVideo({ paused: false, currentTime: 5, readyState: 4 });
  h.play(video);
  await settle(); await settle(); await settle();

  assert.equal(h.label().textContent, 'Playing from VPS');
});

test('server label stays away when the admin turns it off, for local titles, and after the player closes', async () => {
  const off = await ready(makeLoadingWindow({ serverLabel: false }));
  off.press();
  await settle(); await settle();
  const offVideo = off.addVideo({ paused: false, currentTime: 5, readyState: 4 });
  off.play(offVideo);
  await settle(); await settle();
  assert.equal(off.label(), null);

  const local = await ready(makeLoadingWindow());
  local.press('33333333333333333333333333333333');
  await settle(); await settle();
  const localVideo = local.addVideo({ paused: false, currentTime: 5, readyState: 4 });
  local.play(localVideo);
  await settle(); await settle();
  assert.equal(local.label(), null);

  const h = await ready(makeLoadingWindow());
  h.press();
  await settle(); await settle();
  const video = h.addVideo({ paused: false, currentTime: 5, readyState: 4 });
  h.play(video);
  await settle(); await settle();
  assert.ok(h.label());
  h.closePlayer(video);
  assert.equal(h.label(), null);
});

test('server label honours the viewer opt-out and the settings page exposes the new controls', async () => {
  const h = await ready(makeLoadingWindow());
  h.dom.window.localStorage.setItem('federationServerLabelDisabled', '1');
  h.press();
  await settle(); await settle();
  const video = h.addVideo({ paused: false, currentTime: 5, readyState: 4 });
  h.play(video);
  await settle(); await settle();
  assert.equal(h.label(), null);

  assert.match(configPage, /id="fedChkPlaybackServerLabel" class="emby-checkbox fed-check"/);
  assert.match(configPage, /ShowPlaybackServerLabel: q\('#fedChkPlaybackServerLabel'\)\.checked/);
  assert.match(configPage, /id="fedSelLocalTranscodeRestriction" class="emby-select"/);
  assert.match(configPage, /LocalTranscodeRestriction: parseInt\(q\('#fedSelLocalTranscodeRestriction'\)\.value, 10\) \|\| 0/);
});

function settingsFilterFunctions() {
  const block = configPage.match(/\/\* settings-filter:start \*\/([\s\S]*?)\/\* settings-filter:end \*\//);
  assert.ok(block, 'settings filter block not found');
  const dom = new JSDOM(configPage);
  const panel = dom.window.document.querySelector('#fedPanelAdvanced');
  const api = new Function(block[1] + '\nreturn { settingsFilterUnits, applySettingsFilter, settingsFilterMessage };')();
  const visible = (sel) => {
    const el = panel.querySelector(sel);
    assert.ok(el, sel + ' exists');
    return !el.closest('.fed-filter-hide');
  };
  return { dom, panel, visible, ...api };
}

test('Advanced settings are grouped into labelled sections with only the first open', () => {
  const { dom, panel } = settingsFilterFunctions();
  const groups = Array.from(panel.querySelectorAll(':scope > details.fed-settings-group'));
  assert.deepEqual(groups.map((g) => g.getAttribute('data-fed-group')),
    ['playback', 'conversion', 'friends', 'network', 'sync', 'addons', 'maintenance']);
  assert.deepEqual(groups.map((g) => g.open), [true, false, false, false, false, false, false]);
  groups.forEach((g) => assert.ok(g.querySelector(':scope > summary').textContent.trim().length > 5));
  // Every control that was on the tab is still there, exactly once, inside a section.
  ['fedTxtServerUrl', 'fedTxtInternalUrl', 'fedTxtCachePath', 'fedChkAutoProvision', 'fedChkDedup', 'fedChkLoadingOverlay',
    'fedChkLoadingFunFacts', 'fedChkPlaybackServerLabel', 'fedChkFastStart', 'fedChkUseFriendsTranscoders',
    'fedChkEnableRemoteTranscodeForFriends', 'fedSelLocalTranscodeRestriction', 'fedNumMaxRemoteTranscodes',
    'fedChkShareConversionLogs', 'fedChkShowFriendsFavorites', 'fedChkShareFavoritesWithFriends', 'fedChkShowFriendsPopular',
    'fedChkSharePopularWithFriends', 'fedChkHostWatchParties', 'fedChkJoinWatchParties', 'fedChkShowFriendsViewers',
    'fedChkShareViewersWithFriends', 'fedChkShareHardware', 'fedSelHardwareMode', 'fedChkSmartPlacement', 'fedSelMin4k',
    'fedSelMinHd', 'fedNumCpuCountsAsEncode', 'fedChkCloudBadge', 'fedChkFriendsOfFriends', 'fedTxtDedupIds',
    'fedTxtRefreshHours', 'fedDiagnostics', 'fedAdvancedStatus', 'fedConnectivityMode', 'fedChkEnableDirectLink',
    'fedChkAdaptivePlayback'].forEach((id) => {
    const el = panel.querySelector('#' + id);
    assert.ok(el, id + ' is still on the Advanced tab');
    assert.ok(el.closest('details.fed-settings-group'), id + ' sits inside a section');
  });
  // Settings save themselves: no save buttons left on the tab.
  assert.equal(panel.querySelector('button[type="submit"], [data-fed-action^="save-"]'), null);
  assert.ok(panel.querySelector('#fedSettingsFilter').closest('form'), 'filter box is inside the form, so Enter must be guarded');
  assert.match(configPage, /e\.target\.id === 'fedSettingsFilter'[\s\S]{0,200}e\.key === 'Enter'[\s\S]{0,60}preventDefault/);
  dom.window.close();
});

test('settings filter shows only matching settings, opens their section, and restores everything when cleared', () => {
  const { dom, panel, visible, applySettingsFilter, settingsFilterMessage } = settingsFilterFunctions();
  const group = (key) => panel.querySelector('details[data-fed-group="' + key + '"]');

  assert.equal(applySettingsFilter(panel, ''), -1);
  assert.equal(panel.querySelectorAll('.fed-filter-hide').length, 0);

  const count = applySettingsFilter(panel, 'watch part');
  assert.ok(count >= 2);
  assert.ok(visible('#fedChkHostWatchParties') && visible('#fedChkJoinWatchParties'));
  assert.ok(visible('#fedWatchPartyCard h4'), 'the card keeps its heading');
  assert.ok(!visible('#fedChkShowFriendsFavorites'), 'other cards in the same section are hidden');
  assert.ok(!visible('#fedTxtServerUrl'));
  assert.equal(group('friends').open, true);
  assert.ok(group('network').classList.contains('fed-filter-hide'));

  // One switch inside a card: its neighbours go, its help text and the card heading stay.
  applySettingsFilter(panel, 'fun facts');
  assert.ok(visible('#fedChkLoadingFunFacts'));
  assert.ok(!visible('#fedChkFastStart'));
  applySettingsFilter(panel, 'conversion log');
  assert.ok(visible('#fedChkShareConversionLogs'));
  assert.ok(!visible('#fedNumMaxRemoteTranscodes'));
  assert.ok(!visible('#fedHardwareCard'));

  // Words may match in any order, in help text hidden behind "more", and in section titles.
  applySettingsFilter(panel, 'namespace');
  assert.ok(visible('#fedTxtInternalUrl') && !visible('#fedTxtCachePath'));
  applySettingsFilter(panel, 'DIAGNOSTICS');
  assert.ok(visible('#fedDiagnostics'));
  applySettingsFilter(panel, 'rebuild');
  assert.ok(visible('[data-fed-action="provision"]'));
  applySettingsFilter(panel, 'friend features');
  assert.ok(visible('#fedChkHostWatchParties') && visible('#fedChkFriendsOfFriends'), 'a section title match shows the whole section');

  // The filter never touches inline display styles other code owns.
  assert.equal(panel.querySelector('#fedHardwareManual').style.display, 'none');

  assert.equal(applySettingsFilter(panel, 'zzz-no-such-setting'), 0);
  assert.equal(panel.querySelectorAll('details.fed-settings-group:not(.fed-filter-hide)').length, 0);
  assert.match(settingsFilterMessage(0, ' zzz '), /^No setting matches "zzz"/);
  assert.equal(settingsFilterMessage(1, 'x'), '1 match');
  assert.equal(settingsFilterMessage(4, 'x'), '4 matches');
  assert.equal(settingsFilterMessage(-1, ''), '');

  assert.equal(applySettingsFilter(panel, '   '), -1);
  assert.equal(panel.querySelectorAll('.fed-filter-hide').length, 0);
  assert.deepEqual(Array.from(panel.querySelectorAll('details.fed-settings-group')).map((g) => g.open),
    [true, false, false, false, false, false, false], 'sections return to how they were before filtering');
  assert.equal(panel.querySelectorAll('[data-fed-open-before]').length, 0);
  dom.window.close();
});

test('long help text is a one-line summary with the detail behind a native disclosure', () => {
  const { dom, panel } = settingsFilterFunctions();
  const more = Array.from(panel.querySelectorAll('details.fed-more'));
  assert.ok(more.length >= 4);
  more.forEach((d) => {
    assert.equal(d.open, false);
    assert.ok(d.querySelector(':scope > summary').textContent.trim());
    assert.ok(d.previousElementSibling && d.previousElementSibling.matches('p.fieldDescription'), 'follows its summary line');
    assert.ok(d.previousElementSibling.textContent.length < 240, 'summary line stays short');
  });
  assert.ok(panel.querySelector('#fedRequestUrlHint'));
  dom.window.close();
});

test('smart copy choice and quality ladder switches load, save, default off, and Playback Info explains the choice', () => {
  for (const [id, key] of [['fedChkSmartSourceSelection', 'SmartSourceSelection'], ['fedChkAdaptiveLadder', 'AdaptiveQualityLadder']]) {
    assert.match(configPage, new RegExp('<input type="checkbox" id="' + id + '" class="emby-checkbox fed-check" />'));
    assert.ok(configPage.includes("q('#" + id + "').checked = currentConfig." + key + ' === true;'), key + ' loads as off unless saved on');
    assert.ok(configPage.includes(key + ": q('#" + id + "').checked,"), key + ' is saved with the main form');
  }
  const dom = new JSDOM(configPage);
  const group = dom.window.document.querySelector('#fedChkSmartSourceSelection').closest('details.fed-settings-group');
  assert.equal(group.getAttribute('data-fed-group'), 'playback');
  assert.equal(dom.window.document.querySelector('#fedChkAdaptiveLadder').closest('details.fed-settings-group'), group);
  dom.window.close();
  assert.ok(badgeScript.includes("if (data.selection) { rows.push(['Why this copy', data.selection]); }"));
});

test('"Open all" works on the real NodeList the page helper returns', () => {
  const dom = new JSDOM(configPage);
  const doc = dom.window.document;
  const source = ['syncSettingsGroupsToggle', 'toggleSettingsGroups'].map((name) => extractConfigFunction(name)).join('\n');
  const q = (sel) => doc.querySelector(sel);
  const qa = (sel) => doc.querySelectorAll(sel);
  const api = new Function('q', 'qa', source + '\nreturn { syncSettingsGroupsToggle, toggleSettingsGroups };')(q, qa);
  const groups = Array.from(doc.querySelectorAll('#fedPanelAdvanced details.fed-settings-group'));
  const button = q('#fedSettingsGroupsToggle');
  assert.ok(button, 'the toggle button exists');

  api.syncSettingsGroupsToggle();
  assert.equal(button.textContent, 'Open all');
  api.toggleSettingsGroups();
  assert.ok(groups.every((g) => g.open));
  assert.equal(button.textContent, 'Close all');
  assert.equal(button.getAttribute('aria-expanded'), 'true');
  api.toggleSettingsGroups();
  assert.ok(groups.every((g) => !g.open));
  dom.window.close();
});

test('Check support button is on the Advanced tab and renders the report safely', () => {
  const dom = new JSDOM(configPage);
  const doc = dom.window.document;
  const button = doc.querySelector('#fedPanelAdvanced [data-fed-action="check-support"]');
  assert.ok(button && button.closest('details[data-fed-group="conversion"]'), 'the button sits in "Who converts video"');
  assert.match(configPage, /case 'check-support':\s*checkSupport\(\);/);
  assert.match(configPage, /fedFetch\('\/Plugins\/Federation\/PlaySupport\/Start', \{ method: 'POST' \}\)/);

  const source = extractConfigFunction('renderSupport') + '\n' + extractConfigFunction('escapeHtml');
  const render = new Function('q', 'document', source + '\nreturn renderSupport;')((sel) => doc.querySelector(sel), doc);
  render({
    thisServerConverts: false,
    report: {
      filesChecked: 3, undescribed: 1, truncated: false,
      players: [{ name: '<b>Chrome</b>', note: null, playsAsStored: 1, soundOrWrapperOnly: 0, needsConverting: 1, topReasons: [{ reason: 'the device does not play HEVC video like this', count: 1 }] }],
      formats: [{ label: 'HEVC 10-bit, DTS, in MKV', count: 1, players: ['no'], examples: ['Friend: <img src=x onerror=alert(1)>'] }]
    }
  });
  const result = doc.querySelector('#fedSupportResult');
  assert.equal(result.querySelectorAll('img').length, 0, 'titles from friends are escaped');
  assert.equal(result.querySelectorAll('b').length, 0);
  assert.match(result.textContent, /3 files checked \(1 have no known format/);
  assert.match(result.textContent, /plays only if a friend converts it/);
  assert.match(result.textContent, /1 \(50%\)/, 'percentages are of the judged files');
  dom.window.close();
});

test('Link section shows each state, escapes names and keeps a typed code across refreshes', () => {
  const dom = new JSDOM('<div id="root"></div>');
  const doc = dom.window.document;
  const names = ['linkStateKey', 'renderLinkStatus', 'escapeHtml'];
  const source = names.map((name) => extractConfigFunction(name)).join('\n');
  const state = { linkStatus: {}, linkMessages: {} };
  const qa = (sel) => Array.from(doc.querySelectorAll(sel));
  const api = new Function('q', 'qa', 'document', 'state',
    'var linkStatus = state.linkStatus; var linkMessages = state.linkMessages;\n' + source +
    '\nreturn { render: function (s) { linkStatus = s; renderLinkStatus(); } };')(
    (sel) => doc.querySelector(sel), qa, doc, state);
  const root = doc.querySelector('#root');
  root.innerHTML = '<span data-link-pill="f1"></span><div class="fed-link-block" data-link-friend="f1" data-link-name="&lt;img src=x onerror=1&gt;"></div>';
  const block = root.querySelector('.fed-link-block');

  api.render({});
  assert.ok(block.querySelector('[data-fed-action="link-start"]'), 'idle: a Link button');
  assert.equal(block.querySelectorAll('img').length, 0, 'the friend name is escaped');
  assert.match(block.textContent, /whoever runs either server can act as the other/);

  api.render({ f1: { friendId: 'f1', linked: false, peerAsked: true } });
  assert.match(block.textContent, /asked to link/);
  assert.equal(root.querySelector('[data-link-pill]').textContent, 'Wants to link');

  const pending = { friendId: 'f1', linked: false, code: '123456', codeSecondsLeft: 20, secondsLeft: 500, theyAcceptedMyEntry: false, iAcceptedTheirEntry: false };
  api.render({ f1: pending });
  assert.equal(block.querySelector('.fed-link-code').textContent, '123 456');
  block.querySelector('.fed-link-input').value = '98';
  api.render({ f1: { ...pending, code: '654321', codeSecondsLeft: 29 } });
  assert.equal(block.querySelector('.fed-link-input').value, '98', 'a refresh keeps what the admin is typing');
  assert.equal(block.querySelector('.fed-link-code').textContent, '654 321');
  assert.match(block.querySelector('.fed-link-left').textContent, /Changes in 29 s/);

  api.render({ f1: { ...pending, theyAcceptedMyEntry: true } });
  assert.equal(block.querySelector('.fed-link-input'), null, 'no input once the other server accepted our entry');
  assert.match(block.textContent, /✓/);

  api.render({ f1: { ...pending, theyAcceptedMyEntry: true, iAcceptedTheirEntry: true } });
  assert.equal(block.querySelector('[data-fed-action="link-retry"]').textContent, 'Retry confirmation');
  assert.equal(block.querySelector('[data-fed-action="link-remove"]'), null);

  api.render({ f1: { friendId: 'f1', linked: true, friendsThrough: ['C', 'D'] } });
  assert.ok(block.querySelector('[data-fed-action="link-remove"]'));
  assert.match(block.textContent, /2 friend\(s\) used through/);
  assert.equal(root.querySelector('[data-link-pill]').textContent, 'Linked');
  dom.window.close();
});

test('a session that starts after the script is picked up at once: catalogue asked again and the administrator recognised', async () => {
  const dom = new JSDOM(
    '<!doctype html><html><head></head><body>'
      + '<div class="itemMiscInfo-primary"></div><button class="btnMoreCommands"></button>'
      + '</body></html>',
    { runScripts: 'outside-only', url: 'http://localhost/web/index.html#!/details?id=' + itemId }
  );
  let token = null;
  const catalogCalls = [];
  const intervals = [];
  dom.window.ApiClient = {
    getCurrentUser: () => (token ? Promise.resolve({ Policy: { IsAdministrator: true } }) : Promise.reject(new Error('signed out'))),
    accessToken: () => token
  };
  dom.window.fetch = (url, options) => {
    const u = String(url);
    let data = {};
    if (u.includes('ClientCatalog')) {
      catalogCalls.push((options.headers || {}).Authorization || '');
      if (!token) return Promise.resolve({ ok: false, status: 401, json: () => Promise.resolve({}) });
      data = { items: { [itemId]: 'Friend' }, unavailableIds: [] };
    }
    if (u.includes('ClientSettings')) data = { showFederatedCloudBadges: true };
    if (u.includes('DisabledIds') || u.endsWith('/Downloads')) data = [];
    return Promise.resolve({ ok: true, json: () => Promise.resolve(data) });
  };
  dom.window.setInterval = (callback) => { intervals.push(callback); return intervals.length; };
  dom.window.requestAnimationFrame = (callback) => dom.window.setTimeout(callback, 0);
  dom.window.eval(badgeScript);
  await settleMany();
  assert.equal(catalogCalls.length, 1);
  assert.equal(dom.window.document.querySelector('.federation-source-tag'), null, 'nothing is known before sign-in');

  // The same tick with no change asks for nothing more.
  intervals.forEach((run) => { if (/watchSession/.test(run.name)) run(); });
  await settleMany();
  assert.equal(catalogCalls.length, 1);

  token = 'fresh-token';
  intervals.forEach((run) => { if (/watchSession/.test(run.name)) run(); });
  await settleMany();
  assert.equal(catalogCalls.length, 2, 'the catalogue is asked for as soon as there is a token, not 30 seconds later');
  assert.equal(catalogCalls[1], 'MediaBrowser Token="fresh-token"');
  assert.ok(dom.window.document.querySelector('.federation-source-tag'), 'the friend title gets its server name');

  // Administrator entries in the "..." menu, which draws after a wait longer than 20 frames.
  dom.window.document.querySelector('.btnMoreCommands').click();
  await new Promise((resolve) => setTimeout(resolve, 600));
  const sheet = dom.window.document.createElement('div');
  sheet.className = 'actionSheetScroller';
  dom.window.document.body.appendChild(sheet);
  await new Promise((resolve) => setTimeout(resolve, 60));
  assert.ok(sheet.querySelector('.federation-actionsheet-item'), 'the menu entries arrive on a slow menu');
  assert.match(sheet.textContent, /Download to this server|server/i);

  token = null;
  intervals.forEach((run) => { if (/watchSession/.test(run.name)) run(); });
  dom.window.close();
});

test('the stored-session fallback reads the address fields jellyfin-web really writes', async () => {
  const dom = new JSDOM('<!doctype html><html><head></head><body></body></html>',
    { runScripts: 'outside-only', url: 'http://localhost/web/index.html#/home' });
  dom.window.localStorage.setItem('jellyfin_credentials', JSON.stringify({ Servers: [
    { ManualAddress: 'http://elsewhere.example', AccessToken: 'other' },
    { ManualAddress: 'http://localhost', AccessToken: 'stored-token' }] }));
  const seen = [];
  const asked = [];
  dom.window.fetch = (url, options) => {
    asked.push(String(url));
    if (String(url).includes('ClientCatalog')) seen.push((options.headers || {}).Authorization || '');
    return Promise.resolve({ ok: true, json: () => Promise.resolve({}) });
  };
  dom.window.setInterval = () => 1;
  dom.window.requestAnimationFrame = (callback) => dom.window.setTimeout(callback, 0);
  dom.window.eval(badgeScript);
  await settleMany();
  assert.equal(seen[0], 'MediaBrowser Token="stored-token"');
  assert.ok(asked.some((u) => u.endsWith('/Users/Me')), 'with no ApiClient yet, the server is asked who this is');
  dom.window.close();
});

test('catalog refresh coalesces, rejects late offline replies and starts over on a new login', async t => {
  const dom = new JSDOM('<div class="page libraryPage"><div class="itemsContainer"><div class="card" data-id="' + itemId + '"></div></div></div>',
    { runScripts: 'outside-only', url: 'http://localhost/web/index.html#/movies', pretendToBeVisual: true });
  const w = dom.window;
  t.after(() => w.close());
  const polls = [], tasks = [], timeouts = [], subscriptions = [], calls = [];
  let token = 'viewer-one';
  const realTimer = w.setTimeout.bind(w);
  w.setTimeout = (run, delay) => {
    if (delay === 25000 || delay === 500) {
      timeouts.push({ run, delay });
      return 50000 + timeouts.length;
    }
    return realTimer(run, delay);
  };
  w.requestAnimationFrame = fn => realTimer(fn, 0);
  w.setInterval = (run, delay) => tasks.push({ run, delay });
  w.ApiClient = {
    accessToken: () => token,
    getCurrentUser: async () => ({ Policy: {} }),
    subscribe: (types, fn) => subscriptions.push({ types, fn }),
    getItems: async (user, query) => { calls.push(query); return { Items: [] }; }
  };
  w.fetch = async (url, opts) => {
    if (url.includes('/ClientCatalog')) {
      return new Promise(resolve => polls.push({ signal: opts.signal, reply: data => resolve({ ok: true, json: async () => data }) }));
    }
    calls.push(String(url));
    return { ok: true, json: async () => ({}) };
  };
  w.eval(badgeScript);
  const poll = tasks.find(t => t.delay === 30000).run;
  const session = tasks.find(t => t.run.name === 'watchSession').run;
  const titles = () => [...w.document.querySelectorAll('.federation-origin-tab')].map(t => t.textContent);
  poll();
  poll();
  assert.equal(polls.length, 1);
  timeouts.find(t => t.delay === 25000).run();
  assert.ok(polls[0].signal.aborted);
  poll();
  polls[1].reply({ items: { [itemId]: 'Cabin' }, unavailableIds: [], hasFriends: true });
  await settleMany();
  polls[0].reply({ items: {}, unavailableIds: [itemId] });
  await settleMany();
  assert.deepEqual(titles(), ['All', 'This server', 'Friends only', 'Cabin']);
  assert.equal(w.document.querySelector('.card').classList.contains('federation-origin-hidden'), false);
  w.document.querySelector('.itemsContainer').notifyRefreshNeeded = () => {};
  w.document.querySelector('[data-origin="friends"]').click();
  await w.ApiClient.getItems('abc', {});
  assert.equal(calls.at(-1).federationFriends, '1');
  for (const url of ['/Items?searchTerm=movie', '/Items/Latest', '/UserItems/Resume', '/Shows/NextUp']) {
    await w.fetch(url);
    assert.match(calls.at(-1), /federationFriends=1/);
  }
  await w.fetch('/Items/123/PlaybackInfo');
  assert.doesNotMatch(calls.at(-1), /federationFriends/);
  session();
  assert.equal(subscriptions.length, 1);
  subscriptions[0].fn();
  subscriptions[0].fn();
  const burst = timeouts.filter(t => t.delay === 500);
  assert.equal(burst.length, 1);
  burst[0].run();
  assert.equal(polls.length, 3);
  token = 'viewer-two';
  session();
  assert.ok(polls[2].signal.aborted);
  polls[3].reply({ items: { [itemId]: 'Other' }, unavailableIds: [] });
  await settleMany();
  polls[2].reply({ items: { [itemId]: 'Cabin' }, unavailableIds: [] });
  await settleMany();
  assert.deepEqual(titles(), ['All', 'This server', 'Other']);
  poll();
  polls[4].reply({});
  await settleMany();
  assert.deepEqual(titles(), ['All', 'This server', 'Other'], 'invalid reply leaves the last good list intact');
});

test('friend cards show the viewer’s watched state, progress and available versions', async t => {
  const { dom, itemQueries } = makeFavoritesWindow([{ name: 'Friend', itemIds: ['aaa', 'bbb'] }], [
    { Id: 'aaa', Type: 'Movie', Name: 'One', MediaSourceCount: 3, UserData: { Played: true } },
    { Id: 'bbb', Type: 'Episode', Name: 'Two', RunTimeTicks: 400, UserData: { PlaybackPositionTicks: 100 } }
  ]);
  t.after(() => dom.window.close());
  await settleMany();
  const q = sel => dom.window.document.querySelector(sel);
  assert.match(itemQueries[0].query.Fields, /MediaSourceCount/);
  assert.equal(itemQueries[0].query.EnableUserData, true);
  assert.equal(q('.federation-fav-count').textContent, '3');
  assert.ok(q('[title="Played"]'));
  assert.equal(q('[role="progressbar"]').getAttribute('aria-valuenow'), '25');
});

test('late friend metadata from a previous viewer is never painted', async t => {
  const { dom, setUser } = makeFavoritesWindow([{ name: 'Friend', itemIds: ['aaa'] }], []);
  const w = dom.window;
  t.after(() => w.close());
  const requests = [];
  w.ApiClient.getItems = id => new Promise(resolve => requests.push({ id, resolve }));
  await settleMany();
  setUser('user-2');
  w.document.body.appendChild(w.document.createElement('div'));
  await settleMany();
  assert.deepEqual(requests.map(r => r.id), ['user-1', 'user-2']);
  requests[1].resolve({ Items: [{ Id: 'aaa', Type: 'Movie', Name: 'New' }] });
  await settleMany();
  requests[0].resolve({ Items: [{ Id: 'aaa', Type: 'Movie', Name: 'Old' }] });
  await settleMany();
  assert.equal(w.document.querySelector('.federation-fav-title').textContent, 'New');
});

test('library source tabs support keyboard previews, wrap around and keep the selection visible', async t => {
  const { dom } = makeLibraryWindow();
  t.after(() => dom.window.close());
  await settleMany();
  const w = dom.window, doc = w.document;
  const bar = doc.querySelector('.federation-origin-filter');
  const tabs = () => [...bar.querySelectorAll('[role=tab]')];
  const press = key => doc.activeElement.dispatchEvent(new w.KeyboardEvent('keydown', { key, bubbles: true }));
  let reloads = 0;
  doc.querySelector('.itemsContainer').notifyRefreshNeeded = () => { reloads++; };
  Object.defineProperties(bar, { scrollWidth: { value: 480 }, clientWidth: { value: 200 } });
  bar.getBoundingClientRect = () => ({ left: 0, right: 200 });
  tabs().forEach((tab, i) => { tab.getBoundingClientRect = () => ({ left: 110 * i, right: 110 * i + 95 }); });
  assert.deepEqual(tabs().map(t => t.tabIndex), [0, -1, -1]);
  tabs()[0].focus();
  press('ArrowLeft');
  assert.equal(doc.activeElement, tabs()[2]);
  assert.ok(bar.scrollLeft > 0);
  press('ArrowRight');
  assert.equal(doc.activeElement, tabs()[0]);
  press('End');
  assert.equal(doc.activeElement, tabs()[2]);
  press('Home');
  assert.equal(doc.activeElement, tabs()[0]);
  bar.style.direction = 'rtl';
  press('ArrowRight');
  assert.equal(doc.activeElement, tabs()[2]);
  assert.equal(reloads, 0);
  doc.activeElement.click();
  assert.equal(reloads, 1);
  assert.equal(doc.activeElement.getAttribute('aria-selected'), 'true');
  assert.equal(doc.activeElement.textContent, 'Friend');
  assert.deepEqual(tabs().map(t => t.tabIndex), [-1, -1, 0]);
  press('Home');
  doc.activeElement.blur();
  assert.deepEqual(tabs().map(t => t.tabIndex), [-1, -1, 0]);
});

test('Playback Info traces only confirmed stream legs and keeps link and device measurements separate', async t => {
  for (const [route, via, action] of [['direct', false, 'Original'], ['relay', true, 'Relays'],
    ['friend-converts', false, 'Repackages'], ['converted-here', true, 'Converts'], ['unknown', false, null]]) {
    const { dom } = makePlayerStats({ federated: true, friend: '<img src=x>', route, copyPlay: route === 'friend-converts',
      linkMbps: 80, routeMbps: 26, routeBufferedSeconds: 8 });
    t.after(() => dom.window.close());
    await settleMany();
    const diagram = dom.window.document.querySelector('.federation-route');
    if (!action) { assert.equal(diagram, null); continue; }
    assert.equal(diagram.querySelector('img'), null);
    assert.equal(diagram.querySelectorAll('strong').length, via ? 3 : 2);
    assert.equal(diagram.textContent.includes('This server'), via);
    assert.equal(diagram.textContent.includes('80 Mbps'), via);
    assert.ok(diagram.textContent.includes(action));
    assert.match(diagram.textContent, /This player.*8.0 s buffered.*26 Mbps/);
  }
});

test('Playback Info drops old episodes and signed-out responses, even with the same panel open', async t => {
  const requests = [];
  const { dom, intervals } = makePlayerStats(options => new Promise(resolve => requests.push({
    signal: options.signal,
    finish: (id, friend) => resolve({ ok: true, json: async () => ({ itemId: id, friend, federated: true, route: 'relay' }) })
  })));
  const w = dom.window;
  t.after(() => w.close());
  await settleMany();
  await w.ApiClient.getPlaybackInfo(itemId);
  await settleMany();
  assert.equal(requests[0].signal.aborted, true);
  requests[1].finish(itemId, 'New friend');
  requests[0].finish(localItemId, 'Old friend');
  await settleMany();
  assert.match(w.document.body.textContent, /New friend/);
  assert.doesNotMatch(w.document.body.textContent, /Old friend/);
  await w.ApiClient.getPlaybackInfo(localItemId);
  await settleMany();
  assert.equal(w.document.querySelector('.federation-stats'), null);
  w.ApiClient.accessToken = () => null;
  intervals.find(fn => fn.name === 'watchSession')();
  assert.equal(requests[2].signal.aborted, true);
  requests[2].finish(localItemId, 'Last viewer');
  await settleMany();
  assert.equal(w.document.querySelector('.federation-stats'), null);
});

test('a stalled connection lookup expires, then playback info retries and distinguishes unknown speeds', async t => {
  let first, expire;
  const { dom, intervals } = makePlayerStats(options => {
    if (!first) { first = options.signal; return new Promise(() => {}); }
    return Promise.resolve({ ok: true, json: async () => ({
      federated: true, route: 'friend-converts', copyPlay: true, friend: 'Cabin', routeMbps: 0,
      linkMbps: 100, friendHardware: 'CPU', playMethod: 'Transcode'
    }) });
  });
  t.after(() => dom.window.close());
  const w = dom.window, timeout = w.setTimeout.bind(w);
  w.setTimeout = (fn, ms) => ms === 8000 ? (expire = fn, 100000) : timeout(fn, ms);
  await settleMany();
  expire();
  assert.equal(first.aborted, true);
  w.Date.now = () => Date.now() + 4000;
  intervals.find(fn => fn.name === 'scheduleScan')();
  await settleMany();
  const diagram = w.document.querySelector('.federation-route').textContent;
  assert.match(diagram, /Repackages without conversion/);
  assert.match(diagram, /Speed not measured/);
  assert.doesNotMatch(diagram, /Mbps/);
  assert.doesNotMatch(w.document.body.textContent, /converts with|Transcode/);
});

test('owner conversion over a home link includes the receiving server in Playback Info', async t => {
  const { dom } = makePlayerStats({ federated: true, friend: 'Cabin', route: 'friend-converts', viaHomeLink: true });
  t.after(() => dom.window.close());
  await settleMany();
  const diagram = dom.window.document.querySelector('.federation-route');
  assert.equal(diagram.querySelectorAll('strong').length, 3);
  assert.match(diagram.textContent, /Cabin.*Converts.*This server.*home network.*This player/);
});

test('one recent row for permitted imports, including Flex, with safe local links', async t => {
  const dom = new JSDOM('<div class="page homePage"><div class="padded-left padded-right"></div><div id="homeTab" class="is-active"></div></div>',
    { runScripts: 'outside-only', url: 'https://fixture.invalid/web/index.html#/home', pretendToBeVisual: true });
  const w = dom.window;
  t.after(() => w.close());
  w.setInterval = () => 0;
  w.requestAnimationFrame = fn => w.setTimeout(fn, 0);
  w.ApiClient = { accessToken: () => 'fixture', getCurrentUserId: () => 'viewer', serverId: () => 'here',
    getCurrentUser: async () => ({ Policy: {} }) };
  let requests = 0;
  w.fetch = async input => {
    const path = String(input);
    let data = {};
    if (path.includes('ClientCatalog')) data = { items: { a: 'Flex first', b: 'Cabin' }, unavailableIds: ['c'],
      recentImports: true, hasFlex: true, hasFriends: true, offlineSources: 1 };
    if (path.includes('/Items?')) {
      requests++;
      assert.match(path, /federationFriends=imports/);
      assert.match(path, /UserId=viewer/);
      data = { Items: [
        { Name: 'Film <img>', Id: 'a', Type: 'Movie' }, { Name: 'Show', Id: 'b', Type: 'Series' },
        { Name: 'Duplicate', Id: 'b', Type: 'Series' }, { Name: 'Offline', Id: 'c', Type: 'Movie' }] };
    }
    return { ok: true, json: async () => data };
  };
  w.eval(badgeScript);
  await settleMany(15);
  const root = w.document.querySelector('.federation-friend-latest');
  assert.ok(root);
  assert.equal(requests, 1);
  assert.deepEqual([...root.querySelectorAll('a')].map(a => a.getAttribute('href')),
    ['#/details?id=a&serverId=here', '#/details?id=b&serverId=here']);
  assert.equal(root.querySelector('img'), null);
  assert.match(root.textContent, /New from your servers/);
  assert.equal(w.document.querySelector('.federation-offline-note').textContent, '1 source offline');
  assert.equal(w.document.querySelector('[data-origin="friends"]').textContent, 'Imported');
  w.sessionStorage.setItem('federation-origin-filter', 'local');
  root.appendChild(w.document.createElement('div'));
  await settleMany();
  assert.equal(w.document.querySelector('.federation-friend-latest'), null);
});

test('playback advice distinguishes an actual low buffer from a stale speed sample', async t => {
  for (const [seconds, age, message] of [[1, 5, /buffer is low/], [12, 5, /different audio/], [1, 70, /different audio/]]) {
    const { dom } = makePlayerStats({ federated: true, friend: 'Cabin', route: 'friend-converts',
      transcodeReasons: 'AudioCodecNotSupported', deliveredBitrate: 12000000,
      routeBufferedSeconds: seconds, routeMbps: 4, routeMeasurementAgeSeconds: age });
    t.after(() => dom.window.close());
    await settleMany();
    assert.match(dom.window.document.querySelector('.federation-doctor').textContent, message);
  }
});

test('editions use only local detail links and labels never become markup', async t => {
  const dom = new JSDOM('<div class="page itemDetailPage"><div class="itemMiscInfo-primary"></div><div class="trackSelections"></div></div>',
    { runScripts: 'outside-only', url: 'https://fixture.invalid/web/index.html#/details?id=' + itemId });
  const w = dom.window;
  t.after(() => w.close());
  w.setInterval = () => 0;
  w.requestAnimationFrame = fn => w.setTimeout(fn, 0);
  w.ApiClient = { accessToken: () => 'fixture', serverId: () => 'local', getCurrentUser: async () => ({ Policy: {} }) };
  w.fetch = async input => {
    let value = {};
    if (String(input).includes('ClientCatalog')) value = { items: { [itemId]: 'Cabin' }, recentImports: true, hasFriends: true };
    if (String(input).endsWith('/Editions/' + itemId)) value = [
      {id: localItemId, label: 'Extended <b>', minutes: 112}, {id: 'https://invalid/', label: 'Unsafe'}];
    return { ok: true, json: async () => value };
  };
  w.eval(badgeScript);
  await settleMany(12);
  const links = w.document.querySelectorAll('.federation-editions a');
  assert.equal(links.length, 1);
  assert.equal(links[0].getAttribute('href'), '#/details?id=' + localItemId + '&serverId=local');
  assert.equal(links[0].textContent, 'Extended <b> · 112 min');
  assert.equal(links[0].childElementCount, 0);
});

test('retry targets one failed friend, escapes its ID and reports saved progress separately', () => {
  const { renderSyncStatusHtml, syncRunSummary } = syncStatusFunctions();
  const failed = { key: 'x', state: 'failed', serverName: '<Anna>', serverId: 'x"y', remoteLibraryName: 'Films', localLibraryName: 'Movies',
    mode: 'changes', toDownload: 5000, downloaded: 2200, checkpointed: 2000 };
  const libs = [failed, { ...failed, key: 'y', localLibraryName: 'TV' }];
  const html = renderSyncStatusHtml({libraries: libs}, Date.now());
  assert.match(html, /2,800 left/);
  assert.match(html, /2,000 saved for restart/);
  assert.match(html, /data-server-id="x&quot;y">Retry &lt;Anna&gt;/);
  assert.equal((html.match(/data-fed-action="retry-friend"/g) || []).length, 1);
  assert.match(renderSyncStatusHtml({libraries: libs, running: true}, Date.now()), /data-server-id="x&quot;y" disabled/);
  assert.doesNotMatch(renderSyncStatusHtml({libraries: [{ ...failed, state: 'done' }]}, Date.now()), /retry-friend|saved for restart/);
  assert.match(syncRunSummary({libraries: [{state:'saving', downloaded: 3, toDownload: 3}, {state:'downloading',mode:'legacy',downloaded:12000}]}), /3 of 3 titles downloaded · adding to Jellyfin/);
  assert.match(configPage, /RefreshServer\?background=true/);
});

test('one next step guides setup, preserves unsaved choices and puts issues above completed libraries', () => {
  const { nextStep, renderSyncStatusHtml } = syncStatusFunctions();
  const status = { totalServers: 1, activeServers: 1 };
  const failed = { key: 'last', state: 'failed', serverName: 'Offline', localLibraryName: 'Shows' };
  const done = { key: 'first', state: 'done', serverName: 'Online', localLibraryName: 'Movies' };
  const result = { libraries: [done, failed] };
  assert.equal(nextStep(null, null, false), null);
  assert.equal(nextStep({totalServers: 0}, null, false)[0], 'connect');
  assert.equal(nextStep({...status, activeServers: 0}, null, false)[0], 'friends');
  assert.equal(nextStep(status, null, false, false)[0], 'pick');
  assert.equal(nextStep(status, result, true)[0], 'save');
  assert.equal(nextStep(status, result, false)[0], 'progress');
  assert.equal(nextStep(status, {libraries: [done]}, false), null);
  const html = renderSyncStatusHtml(result, Date.now());
  assert.ok(html.indexOf('Offline') < html.indexOf('Online'));
  assert.equal(result.libraries[0], done);
  assert.match(html, /<details class="fed-repair"><summary>Troubleshooting/);
});

test('admin browsing polls downloads once at startup, then skips idle, settings and hidden sessions', async () => {
  const { dom, calls, intervals } = makeWindow(true);
  const w = dom.window;
  try {
    await settle(); await settle();
    const poll = intervals.find(fn => fn.name === 'refreshDownloadsList');
    const count = () => calls.filter(url => url.endsWith('/Downloads')).length;
    assert.equal(count(), 1);
    Object.defineProperty(w.document, 'hidden', { configurable: true, value: false });
    const now = w.Date.now();
    w.Date.now = () => now + 30000;
    await poll();
    assert.equal(count(), 1);
    const dashboard = w.document.createElement('div');
    dashboard.id = 'federationConfigPage';
    w.document.body.appendChild(dashboard);
    w.Date.now = () => now + 61000;
    await poll();
    assert.equal(count(), 1);
    dashboard.remove();
    Object.defineProperty(w.document, 'hidden', { configurable: true, value: true });
    await poll();
    assert.equal(count(), 1);
    Object.defineProperty(w.document, 'hidden', { configurable: true, value: false });
    await Promise.all([poll(), poll()]);
    assert.equal(count(), 2);
  } finally { w.close(); }
});

test('large favorites use bounded requests and retain good rows when one batch fails', async () => {
  const ids = Array.from({length: 600}, (_, i) => (i + 1).toString(16).padStart(32, '0'));
  const sections = Array.from({length: 10}, (_, i) => ({
    serverId: 's'+i, name: 'Friend '+i, itemIds: ids.slice(60*i,60*i+60)
  }));
  const { dom } = makeFavoritesWindow(sections, []);
  try {
    const batches = [];
    let inFlight = 0, peak = 0;
    dom.window.ApiClient.getItems = async (uid, q) => {
      const part = q.Ids.split(',');
      const index = batches.length;
      batches.push(part);
      peak = Math.max(peak, ++inFlight);
      await settle();
      --inFlight;
      if (index === 1) throw new Error('Temporary failure');
      return { Items: part.slice().reverse().map(Id => ({ Id, Name: Id, Type:'Movie', ImageTags:{} })) };
    };
    await settleMany(18);
    assert.equal(peak, 2);
    assert.deepEqual(batches.flat(), ids);
    assert.ok(batches.every(part => encodeURIComponent(part.join(',')).length < 4000));
    const displayed = [...dom.window.document.querySelectorAll('.federation-fav-card')].map(a => a.dataset.id);
    assert.deepEqual(displayed, ids.filter(id => !batches[1].includes(id)));
  } finally { dom.window.close(); }
});

test('changing users stops queued requests and discards in-flight favorites', async () => {
  const ids = Array.from({length: 400}, (_, i) => 'film'+i);
  const { dom, setUser } = makeFavoritesWindow([{serverId:'s',name:'Friend',itemIds:ids}], []);
  try {
    const releases = [];
    dom.window.ApiClient.getItems = () => new Promise(resolve => releases.push(resolve));
    await settleMany();
    assert.equal(releases.length, 2);
    setUser('');
    releases.forEach(resolve => resolve({Items:[{Id:'film0', Name:'Previous viewer', Type:'Movie'}]}));
    await settleMany();
    assert.equal(releases.length, 2);
    assert.equal(dom.window.document.querySelectorAll('.federation-fav-card').length, 0);
  } finally { dom.window.close(); }
});

test('the active client owns sign-out and stored sessions must match the exact Jellyfin base', async t => {
  for (const [active, addresses, expected] of [
    [true, ['http://localhost/base'], false],
    [false, ['http://localhost/elsewhere'], false],
    [false, ['http://localhost:9999/base'], false],
    [false, ['http://localhost/base', 'http://localhost/base/'], false],
    [false, ['http://localhost/base/'], true]
  ]) {
    const dom = new JSDOM('<body></body>', { runScripts:'outside-only', url:'http://localhost/base/web/index.html#/home' });
    try {
      const w = dom.window;
      if (active) w.ApiClient = { accessToken: () => null };
      w.localStorage.setItem('jellyfin_credentials', JSON.stringify({
        Servers: addresses.map((ManualAddress,i) => ({ ManualAddress, AccessToken:'fixture'+i }))
      }));
      const sent = [];
      w.fetch = async (_,opts) => {
        if (opts.headers?.Authorization) sent.push(opts.headers.Authorization);
        return { ok:true, json:async () => ({}) };
      };
      w.setInterval = () => 0;
      w.requestAnimationFrame = fn => w.setTimeout(fn,0);
      w.eval(badgeScript);
      await settleMany();
      assert.equal(sent.length > 0, expected);
    } finally { dom.window.close(); }
  }
});

test('stored startup session recovers when Jellyfin briefly signs out before restoring the same token', async () => {
  const dom = new JSDOM('<body><div class="page libraryPage"><div class="itemsContainer"><div class="card" data-id="a"></div></div></div></body>',
    { runScripts:'outside-only', url:'http://localhost/web/index.html#/movies', pretendToBeVisual:true });
  try {
    const w = dom.window;
    w.localStorage.setItem('jellyfin_credentials', JSON.stringify({ Servers:[{ ManualAddress:'http://localhost', AccessToken:'session' }] }));
    const intervals = [];
    let catalogCalls = 0;
    w.setInterval = fn => intervals.push(fn);
    w.requestAnimationFrame = cb => w.setTimeout(cb, 0);
    w.fetch = async url => {
      if (String(url).includes('ClientCatalog')) {
        catalogCalls++;
        return Response.json({ items:{a:'Friend'}, hasFriends:true });
      }
      if (String(url).includes('ClientSettings')) return Response.json({ showFederatedCloudBadges:true });
      return Response.json({});
    };
    w.eval(badgeScript);
    w.ApiClient = { accessToken:()=>null, getCurrentUserId:()=>null };
    await settleMany();
    assert.equal(catalogCalls, 1);
    assert.equal(w.document.querySelector('.federation-badge-corner'), null);
    w.ApiClient.accessToken = () => 'session';
    w.ApiClient.getCurrentUserId = () => 'viewer';
    const tick = intervals.find(fn => fn.name === 'watchSession');
    tick();
    await settleMany();
    assert.equal(catalogCalls, 2);
    assert.ok(w.document.querySelector('.federation-badge-corner'));
    tick();
    await settleMany();
    assert.equal(catalogCalls, 2);
  } finally { dom.window.close(); }
});

test('standard Jellyfin layout resets an active source filter and preserves the combined grid on refresh', async t => {
  const { dom, intervals, getItemsCalls } = makeLibraryWindow();
  t.after(() => dom.window.close());
  const w = dom.window;
  const q = sel => w.document.querySelector(sel);
  await settle(); await settle();
  assert.ok(q('.federation-origin-filter'));
  w.sessionStorage.setItem('federation-origin-filter', 'local');
  const settings = intervals.find(fn => fn.name === 'refreshClientSettings');
  const request = w.fetch;
  let enabled = true;
  w.fetch = (url, options) => String(url).includes('ClientSettings')
    ? Promise.resolve(Response.json({ useJellyfinLayout: enabled, showFederatedCloudBadges:true }))
    : request(url, options);
  await settings();
  await settle(); await settle();
  assert.equal(w.sessionStorage.getItem('federation-origin-filter'), 'all');
  assert.equal(q('.federation-origin-filter,.federation-badge-corner,.federation-origin-hidden'), null);
  await w.ApiClient.getItems('user', { ParentId:localItemId });
  assert.equal(getItemsCalls.at(-1).ExcludeItemTags, undefined);
  assert.equal(w.document.querySelectorAll('.card').length, 2);
  enabled = false;
  await settings();
  await settle(); await settle();
  assert.ok(q('.federation-origin-filter'));
});

test('standard layout hides the detail chip and cloud even with both enabled separately', async t => {
  const { dom, intervals } = makeWindow(false);
  t.after(() => dom.window.close());
  await settle(); await settle();
  const w = dom.window;
  assert.ok(w.document.querySelector('.federation-source-tag'));
  w.fetch = async () => Response.json({ useJellyfinLayout:true, showFederatedCloudBadges:true });
  const refresh = intervals.find(fn => fn.name === 'refreshClientSettings');
  await refresh();
  await settle(); await settle();
  assert.equal(w.document.querySelector('.federation-source-tag,.federation-badge-corner'), null);
  w.fetch = async () => new Response('', { status:503 });
  await refresh();
  w.dispatchEvent(new w.Event('hashchange'));
  await settle(); await settle();
  assert.equal(w.document.querySelector('.federation-source-tag,.federation-badge-corner'), null);
});

test('missing, null, malformed and duplicate library replies preserve only the affected saved sources', async () => {
  const h = pickerHarness();
  const ids = ['good', 'absent', 'null', 'missing-id', 'duplicate', 'duplicate-server', 'disabled'];
  h.api.setConfig({
    RemoteServers: ids.map(Id => ({Id, Name:Id, Enabled:Id !== 'disabled'})),
    LibraryMappings: [movieMapping(ids.map(ServerId => ({ ServerId, RemoteLibraryId:'a', RemoteLibraryName:'Films' })))]
  });
  h.api.load();
  const film = {id:'a', name:'Films', collectionType:'movies'};
  h.respond(0, {success:true, servers:[
    {serverId:'good', libraries:[film]},
    {serverId:'null', libraries:null},
    {serverId:'missing-id', libraries:[{name:'Films'}]},
    {serverId:'duplicate', libraries:[film,film]},
    {serverId:'duplicate-server', libraries:[film]},
    {serverId:'duplicate-server', libraries:[]},
    {serverId:'unknown', libraries:[film]}
  ]});
  await settle();
  assert.deepEqual(h.api.unavailable, ids.slice(1));
  assert.deepEqual(h.api.pickerLibs.map(l => l.serverId), ['good']);
  h.api.pickerLibs[0].selected = false;
  assert.deepEqual(h.api.mappings()[0].RemoteLibrarySources.map(s => s.ServerId), ids.slice(1));
  assert.doesNotMatch(h.q('#fedPickerList').innerHTML, /data-id="disabled"/);
});
