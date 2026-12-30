'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { JSDOM } = require('jsdom');

const html = fs.readFileSync(path.join(__dirname, '../admin/configPage.html'), 'utf8');
const id = '2d9cbaa3-2fd7-4d41-8822-7bb9b9c3dc09';
const now = '2026-10-04T13:13:00Z';
const earlier = '2026-10-04T13:10:00Z';
const snapshot = {
    CapturedUtc: now, PluginVersion: '1.0.2', Friends: [{
        ServerId: id, Reachability: 'Online', PluginVersion: '1.0.1', CheckedUtc: earlier, LastSeenUtc: earlier,
        LatencyMs: 27, Throughput: { Mbps: 41.2, AtUtc: earlier, Source: 'Relay', Stale: false },
        Traffic: { ActiveStreams: 3, GatewayStreams: 1, UploadMbps: 8.7 }, ReservedMbps: 14,
        Failures: [{ Category: 'AccessDenied', AtUtc: earlier }], Name: 'private-identity'
    }, { Reachability: 'Offline', Stale: true }, { Reachability: 'Disabled' }, { Reachability: 'Unknown' }]
};
const settle = () => new Promise(resolve => setImmediate(resolve));

async function page(t, reply, routes = {}) {
    const dom = new JSDOM(html, { url: 'https://fixture.invalid/base/web/index.html', runScripts: 'outside-only', pretendToBeVisual: true });
    const w = dom.window;
    t.after(() => { w.__federationDisposePage?.(); w.close(); });
    const calls = [];
    const intervals = [];
    w.setInterval = (fn, ms) => intervals.push({ fn, ms });
    let user = 'fixture-admin';
    w.ApiClient = { getCurrentUserId: () => user, accessToken: () => user, serverAddress: () => 'https://fixture.invalid/base/' };
    w.fetch = async (url, options) => {
        const route = url.split('/Plugins/Federation/')[1];
        calls.push({ url, route, options });
        if (Object.hasOwn(routes, route)) { return Response.json(await routes[route](options)); }
        if (route === 'Health') {
            const result = await reply();
            return result instanceof Response ? result : Response.json(result);
        }
        if (route === 'Configuration') return Response.json({ RemoteServers: [
            { Id: id, Kind: 0, Enabled: true, Name: 'private-friend', Url: 'https://private.example' },
            { Id: 'flex', Kind: 3, Name: 'private-account' }
        ] });
        if (route === 'Availability') return Response.json([{ serverId: id, reachability: 'Offline', lastError: 'private-error' }]);
        return Response.json([]);
    };
    w.eval(w.document.querySelector('script').textContent);
    await settle();
    const q = selector => w.document.querySelector(selector);
    const box = q('#fedPanelFriends #fedHealth');
    assert.ok(box, 'health disclosure inside Friends');
    return { w, q, box, calls, intervals, changeUser: () => { user = 'another-user'; } };
}

test('embedded page renders only the safe snapshot, preserves offline badges and does not probe on render, expand or refresh', async t => {
    const { q, box, calls, intervals, w } = await page(t, () => snapshot);
    assert.equal(box.open, false);
    assert.match(box.querySelector('summary').textContent, /1 online.*1 offline.*1 unknown.*1 disabled.*3 active streams/i);
    const request = calls.filter(c => c.route === 'Health');
    assert.equal(request.length, 1);
    assert.equal(request[0].url, 'https://fixture.invalid/base/Plugins/Federation/Health');
    assert.equal(request[0].options.headers.Authorization, 'MediaBrowser Token="fixture-admin"');
    assert.equal(request[0].options.cache, 'no-store');
    box.querySelector('summary').click();
    assert.equal(box.open, true);
    for (const value of ['1.0.2', '1.0.1', '27 ms', '41.2 Mbps', '8.7 Mbps', '14 Mbps', '3 min ago', '2 original', '1 gateway', 'Access denied', 'Reconnect', 'Offline', 'stale', 'Unknown']) {
        assert.ok(box.textContent.includes(value), value);
    }
    assert.doesNotMatch(box.innerHTML, /private|https:|fixture-admin/);
    assert.match(q('[data-server-health]').textContent, /Offline/);
    box.querySelector('.fed-health-find').click();
    assert.equal(w.document.activeElement, q('[data-fed-action="manage-friend"]'));
    q('#fedHealthRefresh').click();
    q('#fedHealthRefresh').click();
    await settle();
    assert.equal(calls.filter(c => c.route === 'Health').length, 2, 'concurrent refreshes coalesce');
    intervals.filter(i => i.ms === 60000).forEach(i => i.fn());
    await settle();
    assert.deepEqual(calls.filter(c => /^(TestServer|TestAllServers|Availability\/Rescan)$/.test(c.route)), []);
});

test('camelCase stale, pending, empty and hostile fields are not presented as healthy or as HTML', async t => {
    let value = { capturedUtc: now, pluginVersion: '192.0.2.1', friends: [
        { reachability: 'Online', stale: true, checkedUtc: earlier, lastSeenUtc: null, latencyMs: null,
            pluginVersion: '<img src=x onerror=alert(1)>', throughput: { source: 'Link', mbps: 30, stale: true, atUtc: earlier },
            failures: [{ category: '__proto__' }, { category: 'private-token' }, { category: 'Timeout', atUtc: earlier }] },
        { reachability: 'Online', confirming: true, failures: [{ category: 'RelayStall', atUtc: earlier }] },
        { reachability: 'private-error', url: 'https://private.example', lastError: 'private-login' }
    ] };
    const { q, box } = await page(t, () => value);
    assert.match(q('#fedHealthSummary').textContent, /1 confirming, 1 stale, 1 unknown/);
    assert.doesNotMatch(box.innerHTML, /192\.0\.|private|<img|0 ms|0 active streams|\b0 Mbps|\[object/);
    assert.match(box.textContent, /30 Mbps \(3 min ago, stale\)/);
    assert.match(box.textContent, /Check timed out/);
    assert.match(box.textContent, /Relay stalled/);
    value = { capturedUtc: now, friends: [] };
    q('#fedHealthRefresh').click();
    await settle();
    assert.match(q('#fedHealthSummary').textContent, /No direct Jellyfin friends/);
    assert.equal(q('#fedHealthRows').textContent, '');
});

test('denied, unreadable and failed snapshots clear old data, retry locally, and never show error bodies', async t => {
    let value = snapshot;
    const { q, box } = await page(t, () => value);
    for (const status of [403, 401, 500, 200]) {
        value = new Response('private-error: https://private.example', { status });
        q('#fedHealthRefresh').click();
        await settle();
        assert.match(q('#fedHealthSummary').textContent, /unavailable.*administrator/);
        assert.doesNotMatch(box.innerHTML, /private|27 ms|1\.0\.2/);
        assert.equal(q('#fedHealthRefresh').hasAttribute('aria-disabled'), false);
        value = snapshot;
        q('#fedHealthRefresh').click();
        await settle();
        assert.match(box.textContent, /27 ms/);
    }
});

test('tab, view and session changes drop stale responses and clear admin readings even when just the user id changes', async t => {
    let release;
    const late = new Promise(resolve => { release = resolve; });
    let value = late;
    const { w, q, box, calls, intervals, changeUser } = await page(t, () => value);
    q('#fedTabLog').click();
    assert.equal(calls.find(c => c.route === 'Health').options.signal.aborted, true);
    value = { capturedUtc: now, friends: [] };
    q('#fedTabFriends').click();
    release(snapshot);
    await settle();
    assert.match(box.textContent, /No direct Jellyfin friends/);
    assert.doesNotMatch(box.innerHTML, /27 ms/);
    value = snapshot;
    q('#fedHealthRefresh').click();
    await settle();
    assert.match(box.innerHTML, /27 ms/);
    q('#federationConfigPage').dispatchEvent(new w.Event('pagehide', { bubbles: true }));
    assert.doesNotMatch(box.innerHTML, /27 ms/);
    q('#federationConfigPage').dispatchEvent(new w.Event('pageshow', { bubbles: true }));
    await settle();
    assert.match(box.innerHTML, /27 ms/);
    w.ApiClient.accessToken = () => 'fixture-admin';
    changeUser();
    intervals.filter(i => i.ms === 2000).forEach(i => i.fn());
    await settle();
    assert.doesNotMatch(box.innerHTML, /27 ms/);
});

test('an explicit availability rescan supersedes an older in-flight snapshot', async t => {
    let release;
    let value = new Promise(resolve => { release = resolve; });
    const { q, box, calls } = await page(t, () => value);
    const first = calls.find(c => c.route === 'Health');
    value = { capturedUtc: now, friends: [{ reachability: 'Offline' }] };
    box.querySelector('summary').click();
    q('[data-fed-action="rescan-availability"]').click();
    await settle();
    release(snapshot);
    await settle();
    assert.equal(first.options.signal.aborted, true);
    assert.equal(calls.filter(c => c.route === 'Availability/Rescan').length, 1);
    assert.equal(calls.filter(c => c.route === 'Health').length, 2);
    assert.equal(box.open, true);
    assert.match(q('#fedHealthSummary').textContent, /1 offline/);
    assert.doesNotMatch(box.innerHTML, /27 ms/);
});

test('library comparison is local and on demand, distinguishes unknown 4K coverage and ignores late data after leaving', async t => {
    let reply = { Movies: 9, Shows: 3, Shared: 2, Friends: [
        { ServerId: id, Movies: 8, Shows: 3, Exclusive: 9, Movies4K: 2, KnownResolution: 5 },
        { ServerId: 'test', Movies: 3, Shows: 0, Exclusive: 1, Movies4K: 0, KnownResolution: 0 }
    ] };
    const { q, calls } = await page(t, () => snapshot, { FriendLibrary: () => reply });
    const requests = () => calls.filter(c => c.route === 'FriendLibrary');
    assert.equal(requests().length, 0);
    const box = q('#fedLibraryStats');
    const toggled = new Promise(resolve => box.addEventListener('toggle', resolve, { once: true }));
    box.open = true;
    await toggled;
    await settle();
    assert.equal(requests().length, 1);
    assert.equal(requests()[0].options.cache, 'no-store');
    assert.deepEqual([...box.querySelectorAll('strong')].map(n => n.textContent), ['9', '3', '2']);
    assert.equal(box.querySelector('tbody th').textContent, 'private-friend');
    assert.match(box.querySelector('tbody tr td:last-child').textContent, /^2.*3 unknown$/);
    assert.equal(box.querySelector('tbody tr:last-child td:last-child').textContent, 'Unknown');
    assert.doesNotMatch(box.innerHTML, /private\.example|fixture-admin/);
    let finish;
    reply = new Promise(resolve => { finish = resolve; });
    q('#fedLibraryStatsRefresh').click();
    q('#fedTabLibraries').click();
    assert.equal(requests().at(-1).options.signal.aborted, true);
    finish({ movies: 5, shows: 3, shared: 1, friends: [] });
    await settle();
    assert.equal(q('#fedLibraryStatsRows').textContent, '');
    assert.equal(q('#fedLibraryStatsStatus').textContent, '');
});

test('library filters change only the displayed rows and explicit save keeps hidden and offline choices', async t => {
    let saved;
    const config = {
        RemoteServers: [{ Id: 'north', Name: 'North', Kind: 0, Enabled: true }, { Id: 'west', Name: 'West', Kind: 0, Enabled: true }],
        LibraryMappings: [{ LocalLibraryName: 'Cinema', MediaType: 'Movie', AutoManaged: true, RemoteLibrarySources: [
            { ServerId: 'north', RemoteLibraryId: 'a', RemoteLibraryName: 'Action' },
            { ServerId: 'west', RemoteLibraryId: 'b', RemoteLibraryName: 'Offline' }
        ] }]
    };
    const { q, w } = await page(t, () => snapshot, {
        Configuration: options => {
            if (options.method === 'POST') { saved = JSON.parse(options.body); }
            return config;
        },
        LocalLibraries: () => [{ name: 'Cinema', collectionType: 'movies' }, { name: 'TV', collectionType: 'tvshows' }],
        GetRemoteLibraries: () => ({ success: true, servers: [
            { serverName: 'North', serverId: 'north', libraries: [
                { name: 'Action', collectionType: 'movies', id: 'a' },
                { name: 'Cartoons', collectionType: 'tvshows', id: 'c' },
                { name: 'Crime', collectionType: 'tvshows', id: 'd' }
            ] },
            { serverName: 'West', serverId: 'west', error: 'Offline' }
        ] })
    });
    q('#fedTabLibraries').click();
    await settle();
    const input = q('#fedPickerSearch');
    const filter = q('#fedPickerFilter');
    const rows = () => [...w.document.querySelectorAll('.fed-librow .fed-library-name')].map(n => n.textContent);
    function search(value) { input.value = value; input.dispatchEvent(new w.Event('input', { bubbles: true })); }
    function setFilter(value) { filter.value = value; filter.dispatchEvent(new w.Event('change', { bubbles: true })); }
    assert.deepEqual(rows(), ['Action', 'Cartoons', 'Crime']);
    search('north');
    setFilter('selected');
    assert.deepEqual(rows(), ['Action']);
    setFilter('');
    search('tv');
    assert.deepEqual(rows(), ['Cartoons', 'Crime']);
    assert.ok(q('#fedBtnSave').disabled);
    const enter = new w.KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true });
    input.dispatchEvent(enter);
    assert.equal(enter.defaultPrevented, true);
    q('#fedPickerAll').click();
    assert.equal(q('#fedPickerSummary').textContent, '3 of 3 selected · 2 shown');
    assert.equal(q('#fedBtnSave').disabled, false);
    search('cartoon');
    q('#fedPickerNone').click();
    search('unmatched');
    assert.ok(q('#fedPickerAll').disabled && q('#fedPickerNone').disabled);
    q('[data-fed-action="picker-reset"]').click();
    setFilter('selected');
    assert.deepEqual(rows(), ['Action', 'Crime']);
    assert.match(q('#fedPickerList').textContent, /West.*Offline/);
    assert.equal(saved, undefined);
    q('#fedBtnSave').click();
    await settle();
    assert.deepEqual(saved.LibraryMappings.flatMap(m => m.RemoteLibrarySources.map(s => s.RemoteLibraryId)).sort(), ['a', 'b', 'd']);
});

test('a slow availability check cannot hide an online friend after a later rescan', async t => {
    let late;
    let value = new Promise(resolve => { late = resolve; });
    const { q } = await page(t, () => snapshot, { Availability: () => value });
    value = [{ serverId: id, reachability: 'Online' }];
    q('[data-fed-action="rescan-availability"]').click();
    await settle();
    late([{ serverId: id, reachability: 'Offline' }]);
    await settle();
    assert.equal(q('[data-server-health]').textContent, 'Online');
});

test('Connection explains the selected route immediately and writes only explicit choices', async t => {
    const { q, w, calls } = await page(t, () => snapshot, {
        Configuration: () => ({ RemoteServers: [{ Id: id, Kind: 0, Enabled: true, StreamingMode: 1, Name: 'North', Url: 'https://north.example' }] })
    });
    const updates = () => calls.filter(c => c.route === 'Servers/' + id && c.options.method === 'PUT');
    q('[data-fed-action="manage-friend"]').click();
    q('[data-section="connection"]').click();
    const mode = q('.fedSrvMode');
    const guide = q('#' + mode.getAttribute('aria-describedby'));
    assert.equal(mode.value, '1');
    assert.equal(updates().length, 0);
    assert.match(guide.textContent, /Friend → This server → Player/);
    assert.match(mode.options[0].textContent, /Direct \(recommended\)/);
    mode.value = '0';
    mode.dispatchEvent(new w.Event('change', { bubbles: true }));
    assert.match(guide.textContent, /Friend → Player/);
    assert.match(guide.textContent, /Private addresses/);
    assert.match(q('.fed-route-choice').textContent, /fallback only when permitted/);
    await settle();
    assert.deepEqual(updates().map(c => JSON.parse(c.options.body).StreamingMode), [0]);
    mode.value = '1';
    mode.dispatchEvent(new w.Event('change', { bubbles: true }));
    assert.match(guide.textContent, /relays every stream/);
    await settle();
    assert.deepEqual(updates().map(c => JSON.parse(c.options.body).StreamingMode), [0, 1]);
});

test('paired, Flex and Plex connections offer no unsupported direct mode and Companion stays separate', async t => {
    const { q, w, calls } = await page(t, () => snapshot, {
        Configuration: () => ({ RemoteServers: [
            { Id: 'pair', Name: 'Pair', Kind: 0, Paired: true, Enabled: true, StreamingMode: 1 },
            { Id: 'plex', Name: 'Plex', Kind: 1, Enabled: true },
            { Id: 'flex', Name: 'Flex', Kind: 3, Enabled: true },
            { Id: 'companion', Name: 'Companion', Kind: 2, Enabled: true }
        ] })
    });
    const servers = () => [...w.document.querySelectorAll('#fedFriendList .fed-server')];
    assert.equal(servers().length, 3);
    for (let i = 0; i < 3; i++) {
        q('[data-fed-action="manage-friend"][data-i="' + i + '"]').click();
        servers()[i].querySelector('[data-section="connection"]').click();
        assert.equal(servers()[i].querySelector('.fedSrvMode'), null);
        assert.match(servers()[i].textContent, i === 2 ? /Private Flex/ : /Proxy required/);
    }
    assert.ok(!calls.some(c => c.options.method === 'PUT'));
});

test('anonymous connection map shows only dated measurements on healthy servers and is cleared on navigation', async t => {
    const speed = { source: 'Link', mbps: 54, atUtc: earlier, stale: false };
    const value = { capturedUtc: now, friends: [
        { reachability: 'Online', throughput: speed, name: 'real-name', url: 'https://private.example' },
        { reachability: 'Online', throughput: { ...speed, source: 'Relay', mbps: 7 } },
        { reachability: 'Online', throughput: { ...speed, stale: true, mbps: 999 } },
        { reachability: 'Offline', throughput: speed },
        { reachability: 'Unknown', throughput: speed },
        { reachability: 'Disabled', throughput: speed },
        { reachability: 'Online', throughput: { ...speed, source: 'private-token' } },
        { reachability: 'Online', throughput: { ...speed, atUtc: 'not-a-date' } }
    ] };
    const { q, calls, box } = await page(t, () => value);
    const map = q('#fedHealth .fed-map');
    const links = [...map.querySelectorAll('.fed-map-link')].map(el => el.textContent);
    assert.match(links[0], /54 Mbps.*Link.*3 min ago/);
    assert.match(links[1], /7 Mbps.*Relay.*3 min ago/);
    assert.deepEqual(links.slice(2), ['No recent rate', 'Unavailable', 'No recent rate', 'Paused', 'No recent rate', 'No recent rate']);
    assert.doesNotMatch(map.innerHTML, /999|private|fixture-admin|real-name|https:/);
    assert.match(box.textContent, /offline but still on your list/);
    assert.equal(calls.filter(c => c.route === 'Availability/Rescan').length, 0);
    q('#fedTabLibraries').click();
    assert.equal(q('#fedHealth .fed-map'), null);
});

test('suggested matches preview compatible friend and Flex destinations and preserve custom, disabled and hidden choices', async t => {
    let saved;
    const source = (ServerId, RemoteLibraryId) => ({ ServerId, RemoteLibraryId });
    const mapping = (name, srv, lib, auto = true) => ({
        LocalLibraryName: name, MediaType: 'Movie', AutoManaged: auto,
        RemoteLibrarySources: [source(srv, lib)], Enabled: true
    });
    const config = {
        RemoteServers: [
            { Id:'north', Kind:0, Enabled:true, Name:'North' },
            { Id:'flex', Kind:3, Enabled:true, Name:'Flex 1' },
            { Id:'disabled', Kind:0, Enabled:false, Name:'Paused' }
        ],
        LibraryMappings: [
            mapping('Drama', 'north', 'hidden'),
            mapping('My collection', 'north', 'custom', false),
            mapping('Archive', 'disabled', 'offline')
        ]
    };
    const lib = (id, name, collectionType) => ({ id, name, collectionType });
    const { q, w } = await page(t, () => snapshot, {
        Configuration: options => {
            if (options.method === 'POST') saved = JSON.parse(options.body);
            return config;
        },
        LocalLibraries: () => [lib('a','Kids','movies'), lib('b','Cinema','movies'), lib('c','TV Shows','tvshows')],
        GetRemoteLibraries: () => ({ success:true, servers:[
            { serverId:'north', serverName:'North <img>', libraries:[
                lib('new','4K Films','movies'), lib('hidden','Drama','movies'),
                lib('custom','Movie','movies'), lib('wrong','Films','tvshows'),
                lib('unrelated','Personal videos','unknown')
            ] },
            { serverId:'flex', serverName:'Flex 1', libraries:[
                lib('tv','TV-Series','Series'), lib('another','Movies','Movie'), lib('music','Music','MusicAlbum')
            ] }
        ] })
    });
    q('#fedTabLibraries').click();
    await settle();
    const preview = () => [...w.document.querySelectorAll('#fedMatchList li')].map(n => n.textContent);
    assert.deepEqual(preview(), ['North <img> · 4K Films→ Cinema', 'Flex 1 · TV-Series→ TV Shows', 'Flex 1 · Movies→ Cinema']);
    assert.equal(q('#fedMatchList img'), null);
    assert.equal(q('#fedBtnSave').disabled, true);
    const input = q('#fedPickerSearch');
    function search(term) { input.value = term; input.dispatchEvent(new w.Event('input', { bubbles:true })); }
    search('4k');
    q('#fedMatchButton').click();
    assert.equal(q('.fedPickLib').checked, true);
    assert.match(q('.fed-destination').textContent, /Cinema/);
    search('tv-series');
    q('#fedMatchButton').click();
    search('');
    assert.deepEqual(preview(), ['Flex 1 · Movies→ Cinema']);
    assert.match(q('#fedMatchNotice').textContent, /2 matched.*Cinema, TV Shows/);
    assert.equal(saved, undefined);
    q('#fedBtnSave').click();
    await settle();
    const destinations = saved.LibraryMappings.flatMap(m => m.RemoteLibrarySources.map(s => [s.RemoteLibraryId, m.LocalLibraryName]));
    assert.deepEqual(Object.fromEntries(destinations), { hidden:'Drama', custom:'My collection', offline:'Archive', new:'Cinema', tv:'TV Shows' });
    assert.equal(saved.LibraryMappings.find(m => m.LocalLibraryName === 'My collection').AutoManaged, false);
    assert.equal(q('#fedMatchNotice').textContent, '');
});

test('ambiguous matches and manual deselections stay untouched when adding other libraries', async t => {
    const { q, w } = await page(t, () => snapshot, {
        Configuration: () => ({ RemoteServers:[{ Id:'n', Kind:0, Name:'North', Enabled:true }] }),
        LocalLibraries: () => [
            { name:'Cinema', collectionType:'movies' }, { name:'Films', collectionType:'movies' },
            { name:'TV', collectionType:'tvshows' }, { name:'Music', collectionType:'music' }
        ],
        GetRemoteLibraries: () => ({ success:true, servers:[{ serverId:'n', serverName:'North', libraries:[
            { id:'x', name:'Movies', collectionType:'movies' },
            { id:'y', name:'Series', collectionType:'unknown' },
            { id:'z', name:'Albums', collectionType:'music' }
        ] }] })
    });
    q('#fedTabLibraries').click();
    await settle();
    const boxes = () => [...w.document.querySelectorAll('.fedPickLib')];
    boxes()[2].click();
    boxes()[2].click();
    assert.equal(q('#fedMatchList').textContent, 'North · Series→ TV');
    q('#fedMatchButton').click();
    assert.deepEqual(boxes().map(el => el.checked), [false, true, false]);
    assert.equal(q('.fedPickType').value, 'Series');
});

test('copy settings shortcut focuses the existing control without enabling it', async t => {
    const { q, w, calls } = await page(t, () => snapshot);
    q('#fedAdvancedSettings').open = false;
    const opened = new Promise(resolve => q('#fedAdvancedSettings').addEventListener('toggle', resolve, { once: true }));
    q('[data-fed-action="copy-settings"]').click();
    await opened;
    const control = q('#fedChkSmartSourceSelection');
    assert.equal(w.document.activeElement, control);
    assert.equal(control.checked, false);
    assert.equal(q('#fedAdvancedSettings').open, true);
    assert.equal(q('#fedTabAdvanced').getAttribute('aria-selected'), 'true');
    assert.ok(!calls.some(c => c.route === 'Configuration' && c.options.method === 'POST'));
});

test('Start small, upgrade once enables both Web switches in one save and keeps the library draft private', async t => {
    let config = {
        RemoteServers:[], SmartSourceSelection:false, AdaptiveQualityLadder:true, UseJellyfinLayout:true,
        LibraryMappings:[{LocalLibraryName:'Films', MediaType:'Movie', AutoManaged:false, RemoteLibrarySources:[]}]
    };
    const saves = [];
    const { q, w, calls } = await page(t, () => snapshot, {
        Configuration: options => {
            if (options.method === 'POST') {
                const update = JSON.parse(options.body);
                saves.push(update);
                config = {...config, ...update};
                return {success:true};
            }
            return config;
        }
    });
    q('#fedTabLibraries').click();
    const draft = q('.fedMapName');
    draft.value = 'Unconfirmed destination';
    draft.dispatchEvent(new w.Event('input', {bubbles:true}));
    q('#fedTabAdvanced').click();
    const adaptive = q('#fedChkAdaptivePlayback');
    const once = q('#fedChkSingleUpgrade');
    assert.equal(adaptive.checked, false);
    assert.equal(once.checked, false);
    assert.ok(once.closest('[data-fed-group="playback"]'));
    assert.equal(w.getComputedStyle(once.closest('.fed-subcard')).display, 'none');
    q('#fedSettingsAdvanced').click();
    const filter = q('#fedSettingsFilter');
    filter.value = 'start small upgrade';
    filter.dispatchEvent(new w.Event('input', {bubbles:true}));
    assert.ok(!once.closest('.fed-filter-hide'));
    assert.ok(!adaptive.closest('.fed-filter-hide'));
    assert.match(q('#fedSingleUpgradeHelp').textContent, /enables adaptive playback/i);
    assert.equal(saves.length, 0);
    once.click();
    assert.equal(adaptive.checked, true);
    assert.match(q('#fedAdaptiveMode').textContent, /At most one upgrade.*Reload Jellyfin Web/);
    await new Promise(resolve => w.setTimeout(resolve, 620));
    assert.equal(saves.length, 1);
    assert.equal(saves[0].UseSingleUpgrade, true);
    assert.equal(saves[0].EnableAdaptivePlayback, true);
    assert.equal(saves[0].SmartSourceSelection, false);
    assert.equal(saves[0].AdaptiveQualityLadder, true);
    assert.equal(saves[0].LibraryMappings[0].LocalLibraryName, 'Films');
    assert.equal(q('.fedMapName').value, 'Unconfirmed destination');
    assert.equal(once.checked, true);
    assert.equal(adaptive.checked, true);
    assert.deepEqual(calls.filter(c => c.options.method === 'POST').map(c => c.route), ['Configuration']);
});

test('a saved single upgrade preference loads without enabling a disabled preview or submitting changes', async t => {
    for (const enabled of [true, false]) {
        const { q, w, calls } = await page(t, () => snapshot, {
            Configuration: () => ({RemoteServers:[], EnableAdaptivePlayback:enabled, UseSingleUpgrade:true})
        });
        await new Promise(resolve => w.setTimeout(resolve, 0));
        assert.equal(q('#fedChkAdaptivePlayback').checked, enabled);
        assert.equal(q('#fedChkSingleUpgrade').checked, true);
        assert.match(q('#fedAdaptiveMode').textContent, enabled ? /one upgrade/ : /is off/);
        assert.ok(!calls.some(c => c.options.method === 'POST'));
    }
});

test('an existing Web preview keeps its previous mode and turning it off also clears single upgrade', async t => {
    const saves = [];
    const { q, w } = await page(t, () => snapshot, {
        Configuration: options => {
            if (options.method === 'POST') saves.push(JSON.parse(options.body));
            return {RemoteServers:[], EnableAdaptivePlayback:true, ...saves.at(-1)};
        }
    });
    q('#fedTabAdvanced').click();
    q('#fedSettingsAdvanced').click();
    const adaptive = q('#fedChkAdaptivePlayback');
    const once = q('#fedChkSingleUpgrade');
    assert.equal(adaptive.checked, true);
    assert.equal(once.checked, false);
    assert.equal(saves.length, 0);
    once.click();
    once.click();
    assert.equal(adaptive.checked, true);
    once.click();
    adaptive.click();
    assert.equal(once.checked, false);
    await new Promise(resolve => w.setTimeout(resolve, 620));
    assert.deepEqual(saves.map(s => [s.EnableAdaptivePlayback, s.UseSingleUpgrade]), [[false, false]]);
    assert.equal(adaptive.checked, false);
    assert.equal(once.checked, false);
});

test('Basic and Advanced reuse every saved control and preserve a search and previously open categories', async t => {
    const { q, w, calls } = await page(t, () => snapshot, {
        Configuration: () => ({ RemoteServers: [], LibraryMappings: [], SmartSourceSelection: true,
            FastStartProbing: false, ServerUrl: 'https://saved.invalid', RefreshIntervalHours: 12 })
    });
    q('#fedTabAdvanced').click();
    const panel = q('#fedPanelAdvanced');
    const controls = () => [...panel.querySelectorAll('.fed-settings-group input, .fed-settings-group textarea, .fed-settings-group select')];
    const saved = controls().map(node => [node, node.value, node.checked, node.disabled]);
    assert.equal(panel.dataset.settingsView, 'basic');
    assert.equal(q('#fedSettingsBasic').getAttribute('aria-pressed'), 'true');
    assert.equal(q('#fedChkSmartSourceSelection').checked, true);
    assert.equal(q('#fedChkFastStart').checked, false);
    assert.equal(panel.querySelectorAll('[data-basic] input').length, 6);
    assert.equal(w.getComputedStyle(q('#fedSettingsFilterBar')).display, 'none');
    q('#fedSettingsAdvanced').click();
    assert.equal(panel.dataset.settingsView, 'advanced');
    assert.equal(q('#fedSettingsAdvanced').getAttribute('aria-pressed'), 'true');
    assert.equal(panel.querySelectorAll('.fed-settings-group').length, 7);
    const network = q('[data-fed-group="network"]'), sync = q('[data-fed-group="sync"]');
    network.open = true;
    const search = q('#fedSettingsFilter');
    search.value = 'sync';
    search.dispatchEvent(new w.Event('input', { bubbles:true }));
    assert.ok(sync.open);
    q('#fedSettingsBasic').click();
    assert.equal(panel.querySelectorAll('.fed-filter-hide').length, 0);
    assert.ok(q('#fedAdvancedSettings').open);
    q('#fedTabFriends').click();
    q('#fedTabAdvanced').click();
    q('#fedSettingsAdvanced').click();
    assert.equal(search.value, 'sync');
    assert.ok(sync.open);
    search.dispatchEvent(new w.KeyboardEvent('keydown', { bubbles:true, key:'Escape' }));
    assert.equal(search.value, '');
    assert.equal(network.open, true);
    assert.equal(sync.open, false);
    const actual = controls();
    assert.equal(actual.length, saved.length);
    saved.forEach(([node, value, checked, disabled], index) => {
        assert.equal(actual[index], node);
        assert.equal(node.value, value);
        assert.equal(node.checked, checked);
        assert.equal(node.disabled, disabled);
    });
    await new Promise(resolve => w.setTimeout(resolve, 10));
    assert.equal(calls.filter(c => c.options.method === 'POST' && c.route === 'Configuration').length, 0);
});

test('an empty Friends view has one Add a friend button and other tabs retain the connection guide', async t => {
    const { q } = await page(t, () => snapshot, {
        Status: () => ({ totalServers: 0, activeServers: 0, federatedItems: 0 }),
        Configuration: () => ({ RemoteServers: [], LibraryMappings: [] })
    });
    assert.equal(q('#fedNextStep').hidden, true);
    assert.equal(q('#fedPanelFriends').dataset.empty, 'true');
    assert.equal(q('#fedNewFriendOpen').hidden, false);
    assert.equal(q('#fedFriendList').textContent, '');
    q('#fedTabLibraries').click();
    assert.equal(q('#fedNextStep').hidden, false);
    q('#fedFriendUrl').scrollIntoView = () => {};
    q('#fedNextButton').click();
    await settle();
    assert.equal(q('#fedNewFriend').style.display, 'block');
    assert.equal(q('#fedNextStep').hidden, true);
});

test('dashboard refreshes transfers only in Downloads and keeps off-tab warning badges without fetching full logs', async t => {
    const warnings = [];
    let active = false;
    const { q, w, calls, intervals } = await page(t, () => snapshot, {
        'Logs?minLevel=Warning&limit=10': () => ({ entries:warnings }),
        'Logs?minLevel=Debug&limit=400': () => ({ entries:warnings }),
        Downloads: () => active ? [{ itemName:'Transfer', bytesPerSecond:2048, isComplete:false }] : []
    });
    let now = w.Date.now();
    w.Date.now = () => now;
    const count = route => calls.filter(c => c.route === route).length;
    const alerts = 'Logs?minLevel=Warning&limit=10', full = 'Logs?minLevel=Debug&limit=400';
    const logTimer = intervals.find(i => i.ms === 10000 && i.fn.toString().includes('loadLogs'));
    assert.equal(count(alerts), 1);
    assert.equal(count(full), 0);
    assert.equal(count('Downloads'), 0);
    logTimer.fn();
    await settle();
    assert.equal(count(alerts), 1);
    warnings.push({ id: 1, level:'Warning', message: 'Example', timestampUtc:new Date(now).toISOString() });
    now += 31000;
    logTimer.fn();
    await settle();
    assert.equal(count(alerts), 2);
    assert.equal(q('#fedLogBadge').textContent, '1');
    q('#fedTabLog').click();
    await settle();
    assert.equal(count(full), 1);
    assert.equal(q('#fedLogBadge').textContent, '');
    assert.match(q('#fedLogList').textContent, /Example/);
    q('#fedTabBrowse').click();
    await settle();
    const downloadTimer = intervals.find(i => i.ms === 1000 && i.fn.toString().includes('loadDownloads'));
    assert.equal(count('Downloads'), 1);
    downloadTimer.fn();
    await settle();
    assert.equal(count('Downloads'), 1);
    active = true;
    now += 11000;
    downloadTimer.fn();
    await settle();
    assert.match(q('#fedDownloadLiveStrip').textContent, /Transfer/);
    downloadTimer.fn();
    await settle();
    assert.equal(count('Downloads'), 3);
    q('#fedTabFriends').click();
    downloadTimer.fn();
    await settle();
    assert.equal(count('Downloads'), 3);
});

test('compact section picker follows all seven tabs, keyboard navigation, view re-entry and log alerts', async t => {
    const alerts = [];
    const { w, q, intervals } = await page(t, () => snapshot, {
        'Logs?minLevel=Warning&limit=10': () => ({ entries: alerts })
    });
    const picker = q('#fedSectionPicker');
    assert.equal(picker.labels[0].textContent, 'Section');
    assert.equal(q('#fedSectionNav').hidden, false);
    assert.deepEqual([...picker.options].map(option => option.text), [
        'Friends', 'Libraries', 'Hide titles', 'Downloads', 'Free up space', 'Settings', 'Log'
    ]);
    for (const option of picker.options) {
        picker.value = option.value;
        picker.dispatchEvent(new w.Event('change', { bubbles: true }));
        assert.equal(q('.fed-tabpanel-active').dataset.tabPanel, option.value);
        assert.equal(q('#fedTabs [aria-selected="true"]').dataset.tab, option.value);
        assert.equal(w.localStorage.getItem('federationConfigActiveTab'), option.value);
        await settle();
    }
    q('#fedTabFriends').click();
    assert.equal(picker.value, 'friends');
    q('#fedTabFriends').focus();
    q('#fedTabFriends').dispatchEvent(new w.KeyboardEvent('keydown', { bubbles: true, key: 'ArrowRight' }));
    assert.equal(picker.value, 'libraries');
    const later = w.Date.now() + 31000;
    w.Date.now = () => later;
    alerts.push({ id: 3, level: 'Warning', timestampUtc: now, message: 'Example' });
    intervals.find(i => i.ms === 10000 && i.fn.toString().includes('loadLogs')).fn();
    await settle();
    assert.equal(q('#fedSectionLog').hidden, false);
    assert.equal(q('#fedSectionLog').textContent, 'Log 1');
    q('#fedSectionLog').click();
    assert.equal(picker.value, 'log');
    assert.equal(w.document.activeElement, picker);
    assert.equal(q('#fedSectionLog').hidden, true);
    q('#federationConfigPage').dispatchEvent(new w.Event('pagehide', { bubbles: true }));
    q('#federationConfigPage').dispatchEvent(new w.Event('pageshow', { bubbles: true }));
    await settle();
    assert.equal(picker.options.length, 7);
    assert.equal(picker.value, 'log');
});

test('settings shortcuts reveal the correct Advanced section despite a previous filter and never autosave', async t => {
    const { q, w, calls } = await page(t, () => snapshot);
    const search = q('#fedSettingsFilter');
    const panel = q('#fedPanelAdvanced');
    for (const [action, group, target] of [
        ['connection-settings', 'network', '#fedConnectivityMode'],
        ['introduction-settings', 'friends', '#fedChkFriendsOfFriends'],
        ['copy-settings', 'playback', '#fedChkSmartSourceSelection']
    ]) {
        q('#fedTabAdvanced').click();
        q('#fedSettingsAdvanced').click();
        search.value = 'unmatched-filter';
        search.dispatchEvent(new w.Event('input', { bubbles: true }));
        q('#fedSettingsBasic').click();
        q('#fedTabFriends').click();
        q('[data-fed-action="' + action + '"]').click();
        assert.equal(q('#fedSectionPicker').value, 'advanced');
        assert.equal(panel.dataset.settingsView, 'advanced');
        assert.equal(search.value, '');
        assert.equal(q(target).closest('.fed-filter-hide'), null);
        assert.equal(q('[data-fed-group="' + group + '"]').open, true);
        assert.equal(w.document.activeElement, q(target));
    }
    await new Promise(resolve => w.setTimeout(resolve, 10));
    assert.ok(!calls.some(c => c.options.method === 'POST' && c.route === 'Configuration'));
});

async function customLibraryPage(t, onPost) {
    const ids = ['one', 'two', 'asleep', 'omitted'];
    const config = {
        RemoteServers: ids.map(Id => ({ Id, Name: Id, Kind: 0, Enabled: true })),
        LibraryMappings: [{
            AutoManaged: false, LocalLibraryName: 'Collection', MediaType: 'Movie', Enabled: true, AutoProvision: true,
            RemoteLibrarySources: ids.map(ServerId => ({
                ServerId, RemoteLibraryId: 'movies', ServerName: ServerId, RemoteLibraryName: 'Saved ' + ServerId
            }))
        }]
    };
    config.LibraryMappings.push({
        AutoManaged: true, LocalLibraryName: 'Archive', MediaType: 'Movie', Enabled: false, AutoProvision: false,
        RemoteLibrarySources: [{ ServerId: 'one', RemoteLibraryId: 'not-returned', RemoteLibraryName: 'Archive' }]
    });
    const original = structuredClone(config.LibraryMappings);
    const sent = [];
    const harness = await page(t, () => snapshot, {
        Configuration: async options => {
            if (options.method === 'POST') {
                const mappings = JSON.parse(options.body).LibraryMappings;
                sent.push(mappings);
                if (onPost) { await onPost(sent.length); }
                config.LibraryMappings = mappings;
            }
            return config;
        },
        GetRemoteLibraries: () => ({ success: true, servers: ['one', 'two', 'asleep'].map(serverId => ({
            serverId, serverName: serverId,
            error: serverId === 'asleep' ? 'Offline' : undefined,
            libraries: [{ id:'movies', name:'Movies', collectionType:'movies' }, { id:'extra', name:'Bonus', collectionType:'movies' }]
        })) })
    });
    const { q, w } = harness;
    q('#fedTabLibraries').click();
    await settle();
    async function edit() {
        q('[data-fed-action="browse"]').click();
        await settle();
        assert.match(q('#fedMapLibs0').textContent, /Keeping 2 existing sources/);
        assert.equal(q('.fedChkLib[data-sid="asleep"]'), null);
        q('.fedChkLib[data-sid="one"][data-lid="movies"]').click();
        q('.fedChkLib[data-sid="two"][data-lid="extra"]').click();
        q('[data-fed-action="apply-libs"]').click();
    }
    function rename(name) {
        const input = q('.fedMapName');
        input.value = name;
        input.dispatchEvent(new w.Event('input', { bubbles: true }));
    }
    return { q, w, edit, rename, sent, original };
}

test('unrelated settings autosave cannot leak custom edits and Undo restores the confirmed source list', async t => {
    const { q, w, edit, sent, original, rename } = await customLibraryPage(t);
    rename('Draft title');
    await edit();
    assert.equal(q('.fedMapName').value, 'Draft title');
    q('#fedTabAdvanced').click();
    q('#fedChkFastStart').click();
    await new Promise(resolve => w.setTimeout(resolve, 570));
    assert.deepEqual(sent, [original]);
    q('#fedTabLibraries').click();
    assert.equal(q('.fedMapName').value, 'Draft title');
    assert.match(q('.fed-mapping .fed-selected').textContent, /Bonus/);
    q('#fedBtnDiscardLibraries').click();
    await settle();
    assert.equal(q('.fedMapName').value, 'Collection');
    assert.match(q('.fed-mapping .fed-selected').textContent, /Saved one/);
    assert.doesNotMatch(q('.fed-mapping .fed-selected').textContent, /Bonus/);
    assert.equal(q('#fedBtnSave').disabled, true);
});

test('explicit Save applies only the reviewed changes, retaining omitted and failed sources and edits made in flight', async t => {
    let finish;
    const gate = new Promise(resolve => { finish = resolve; });
    const { q, edit, sent, original, rename } = await customLibraryPage(t, n => n === 1 ? gate : undefined);
    await edit();
    rename('Reviewed');
    q('#fedBtnSave').click();
    await settle();
    assert.equal(sent[0][0].LocalLibraryName, 'Reviewed');
    assert.deepEqual(sent[0][1], original[1], 'changing only a custom mapping preserves all saved automatic choices');
    const sources = sent[0][0].RemoteLibrarySources;
    assert.deepEqual(sources.slice(0, 3), original[0].RemoteLibrarySources.slice(1));
    assert.equal(sources.length, 4);
    assert.equal(sources[3].RemoteLibraryId, 'extra');
    rename('Edited during save');
    finish();
    await settle();
    assert.equal(q('#fedBtnSave').disabled, false);
    assert.equal(q('.fedMapName').value, 'Edited during save');
    assert.equal(sent.length, 1);
    q('#fedBtnDiscardLibraries').click();
    await settle();
    assert.equal(q('.fedMapName').value, 'Reviewed');
    assert.match(q('.fed-mapping .fed-selected').textContent, /Bonus/);
});

test('a queued explicit save freezes the library choices at the instant Save was pressed', async t => {
    let finish;
    const gate = new Promise(resolve => { finish = resolve; });
    const { q, w, sent, rename } = await customLibraryPage(t, n => n === 1 ? gate : undefined);
    q('#fedChkFastStart').click();
    await new Promise(resolve => w.setTimeout(resolve, 560));
    rename('Reviewed');
    q('#fedBtnSave').click();
    rename('Not yet approved');
    finish();
    await settle();
    assert.deepEqual(sent.map(ms => ms[0].LocalLibraryName), ['Collection', 'Reviewed']);
    assert.equal(q('#fedBtnSave').disabled, false);
    assert.equal(q('.fedMapName').value, 'Not yet approved');
});

function deferredReply() {
    let finish;
    const response = new Promise(resolve => { finish = resolve; });
    return { response, finish };
}

const friendRow = (Id, Name) => ({
    Id, Name, Url: 'https://' + Id + '.invalid', Kind: 0, Enabled: true, StreamingMode: 0, Priority: 1,
    AllowDownloads: true, ShareAllLibraries: true, RemoteUserAccessRules: [{ UserId: 'private' }]
});

function openConnection(q, index) {
    q('[data-fed-action="manage-friend"][data-i="' + index + '"]').click();
    q('#fedSrvStatus' + index).closest('.fed-server').querySelector('[data-section="connection"]').click();
}

function chooseServerField(ui, index, field, value) {
    const input = ui.q('.fedSrv' + field + '[data-i="' + index + '"]');
    if (input.type === 'checkbox') input.checked = value;
    else input.value = value;
    input.dispatchEvent(new ui.w.Event('change', { bubbles: true }));
}

function enterUpload(ui, index, value) {
    const input = ui.q('#fedUpload' + index);
    input.value = value;
    input.dispatchEvent(new ui.w.Event('input', { bubbles: true }));
    return input;
}

test('the upload calculator previews a single shared cap and only applies it to the selected friend on request', async t => {
    const writes = [];
    const ui = await page(t, () => snapshot, {
        Configuration: () => ({
            RemoteServers:[friendRow('first','First'), {...friendRow('second','Second'), WanMaxBitrateMbps:27,
                WanCapMode:2, WanMaxHeight:720, Enabled:false}],
            LibraryMappings:[{LocalLibraryName:'Movies', MediaType:'Movie', AutoManaged:false, RemoteLibrarySources:[]}]
        }),
        'Servers/second': options => { writes.push(JSON.parse(options.body)); return {success:true}; }
    });
    const { q, w, calls } = ui;
    q('#fedTabLibraries').click();
    const draft = q('.fedMapName');
    draft.value = 'Draft';
    draft.dispatchEvent(new w.Event('input', {bubbles:true}));
    q('#fedTabFriends').click();
    openConnection(q, 1);
    const box = q('#fedUploadBudget1');
    const use = box.querySelector('button');
    assert.equal(box.open, false);
    assert.equal(box.hidden, false);
    box.open = true;
    const input = enterUpload(ui, 1, '16');
    input.dispatchEvent(new w.Event('change', {bubbles:true}));
    const enter = new w.KeyboardEvent('keydown', {key:'Enter', bubbles:true, cancelable:true});
    input.dispatchEvent(enter);
    assert.equal(enter.defaultPrevented, true);
    assert.match(q('#fedBudgetResult1').textContent, /12 Mbps.*Without a starter copy or conversion.*100 Mbps.*10 h 30 min.*16 Mbps/);
    assert.equal(use.textContent, 'Use 12 Mbps');
    assert.equal(q('#fedWanMode1').value, '2');
    assert.equal(q('#fedWanBitrate1').value, '27');
    assert.ok(!calls.some(c => c.options.method === 'PUT' || c.options.method === 'POST'));
    use.click();
    use.click();
    await settle();
    assert.equal(writes.length, 1);
    const saved = writes[0];
    assert.equal(saved.Id, 'second');
    assert.equal(saved.WanCapMode, 1);
    assert.equal(saved.WanMaxBitrateMbps, 12);
    assert.equal(saved.WanMaxHeight, 720);
    assert.equal(saved.StreamingMode, 0);
    assert.equal(saved.Enabled, false);
    assert.equal(saved.ShareAllLibraries, undefined);
    assert.equal(saved.RemoteUserAccessRules, undefined);
    assert.equal(saved.AllowDownloads, undefined);
    assert.ok(!Object.keys(saved).some(key => /upload/i.test(key)));
    assert.equal(q('#fedWanMode1').value, '1');
    assert.equal(q('#fedWanBitrate1').value, '12');
    assert.equal(q('.fedMapName').value, 'Draft');
    assert.equal(q('#fedBtnSave').disabled, false);
    assert.deepEqual(calls.filter(c => ['PUT','POST'].includes(c.options.method)).map(c => c.route), ['Servers/second']);
});

test('the upload calculator accepts decimal speeds but cannot apply zero or stale estimates', async t => {
    const ui = await page(t, () => snapshot, {
        Configuration: () => ({RemoteServers:[friendRow('north','North')]})
    });
    openConnection(ui.q, 0);
    const use = ui.q('[data-fed-action="use-upload-budget"]');
    for (const speed of ['12.5', '12,5']) {
        enterUpload(ui, 0, speed);
        assert.equal(use.textContent, 'Use 10 Mbps');
        assert.equal(use.disabled, false);
    }
    for (const value of ['', '0', '1.24', '-12', '16 Mbps', '1e6', 'Infinity', '999999999999']) {
        enterUpload(ui, 0, value);
        assert.equal(use.disabled, true);
        assert.equal(use.hidden, true);
        use.click();
    }
    enterUpload(ui, 0, '30');
    assert.equal(use.textContent, 'Use 24 Mbps');
    assert.match(ui.q('#fedBudgetResult0').textContent, /4 h 40 min/);
    enterUpload(ui, 0, '100');
    assert.equal(use.textContent, 'Use 80 Mbps');
    assert.doesNotMatch(ui.q('#fedBudgetResult0').textContent, /preloading/);
    ui.q('#fedUpload0').value = '16';
    use.click();
    assert.equal(use.textContent, 'Use 12 Mbps');
    ui.q('#fedUpload0').value = '0';
    use.click();
    assert.equal(ui.q('#fedWanMode0').value, '0');
    assert.ok(!ui.calls.some(c => c.options.method === 'PUT'));
});

test('the upload calculator follows Direct mode and queues behind edits without changing another server', async t => {
    const pending = deferredReply();
    const writes = [];
    const ui = await page(t, () => snapshot, {
        Configuration: () => ({RemoteServers:[
            {...friendRow('peer','Peer'), StreamingMode:1}, {...friendRow('pair','Pair'), Paired:true},
            {...friendRow('plex','Plex'), Kind:1}, {...friendRow('flex','Flex'), Kind:3}
        ]}),
        'Servers/peer': options => {
            writes.push(JSON.parse(options.body));
            return writes.length === 1 ? pending.response : {success:true};
        }
    });
    for (const i of [1,2,3]) {
        openConnection(ui.q, i);
        assert.equal(ui.q('#fedUploadBudget' + i), null);
    }
    openConnection(ui.q, 0);
    const box = ui.q('#fedUploadBudget0');
    assert.equal(box.hidden, true);
    chooseServerField(ui, 0, 'Mode', '0');
    assert.equal(box.hidden, false);
    chooseServerField(ui, 0, 'Pri', '5');
    enterUpload(ui, 0, '16');
    box.querySelector('button').click();
    assert.equal(writes.length, 1);
    pending.finish({success:true});
    await settle(); await settle();
    assert.equal(writes.length, 2);
    assert.equal(writes[1].Priority, 5);
    assert.equal(writes[1].WanMaxBitrateMbps, 12);
    chooseServerField(ui, 0, 'Mode', '1');
    await settle();
    assert.equal(box.hidden, true);
    enterUpload(ui, 0, '36');
    box.querySelector('button').click();
    assert.equal(writes.length, 3);
    assert.equal(writes[2].StreamingMode, 1);
    assert.equal(writes[2].WanMaxBitrateMbps, 12);
});

test('server saves coalesce edits per ID, retain explicit switches, and let other friends finish first', async t => {
    const first = deferredReply(), latest = deferredReply(), writes = [];
    const ui = await page(t, () => snapshot, {
        Configuration: () => ({ RemoteServers: [friendRow('a', 'Alpha'), friendRow('b', 'Beta')] }),
        'Servers/a': options => { writes.push(JSON.parse(options.body)); return first.response; },
        'Servers/a?setEnabled=false': options => { writes.push(JSON.parse(options.body)); return latest.response; },
        'Servers/b': () => ({ success: true })
    });
    openConnection(ui.q, 0);
    openConnection(ui.q, 1);
    chooseServerField(ui, 0, 'Name', 'A first');
    chooseServerField(ui, 0, 'Pri', '4');
    chooseServerField(ui, 0, 'Enabled', false);
    chooseServerField(ui, 0, 'Name', 'A latest');
    chooseServerField(ui, 1, 'Name', 'B latest');
    await settle();
    assert.equal(writes.length, 1);
    assert.equal(writes[0].Name, 'A first');
    assert.match(ui.q('#fedSrvStatus1').textContent, /Saved/);
    assert.match(ui.q('#fedSrvStatus0').textContent, /Saving/);
    first.finish({ success: true });
    await settle();
    assert.equal(writes.length, 2);
    assert.equal(writes[1].Name, 'A latest');
    assert.equal(writes[1].Priority, 4);
    assert.equal(writes[1].Enabled, false);
    assert.equal(writes[1].ApiKey, '');
    assert.equal(writes[1].AllowDownloads, undefined);
    assert.equal(writes[1].RemoteUserAccessRules, undefined);
    assert.equal(writes[1].ShareAllLibraries, undefined);
    assert.match(ui.q('#fedSrvStatus0').textContent, /Saving/);
    latest.finish({ success: true });
    await settle();
    assert.match(ui.q('#fedSrvStatus0').textContent, /Saved/);
    assert.match(ui.q('#fedSrvStatus0').closest('.fed-server').querySelector('strong').textContent, /A latest/);
    assert.match(ui.q('#fedSrvStatus1').closest('.fed-server').querySelector('strong').textContent, /B latest/);
    assert.equal(ui.calls.filter(c => c.options.method === 'PUT').length, 3);
});

test('a roster refresh moves a pending draft and its acknowledgement to the correct server', async t => {
    const gate = deferredReply();
    let servers = [friendRow('a', 'Alpha'), friendRow('b', 'Beta'), friendRow('c', 'Gamma')];
    const ui = await page(t, () => snapshot, {
        Configuration: () => ({ RemoteServers: servers }),
        'Servers/a': () => { servers = servers.slice(1); return { success: true }; },
        'Servers/b': () => gate.response
    });
    ui.w.confirm = () => true;
    openConnection(ui.q, 1);
    chooseServerField(ui, 1, 'Name', 'New beta');
    ui.q('[data-fed-action="manage-friend"][data-i="0"]').click();
    ui.q('[data-fed-action="remove-friend"][data-i="0"]').click();
    await settle();
    assert.equal(ui.q('.fedSrvName[data-i="0"]').value, 'New beta');
    gate.finish({ success: true });
    await settle();
    assert.match(ui.q('#fedSrvStatus0').textContent, /Saved/);
    assert.equal(ui.q('#fedSrvStatus1').textContent, '');
    assert.equal(ui.q('#fedSrvStatus1').closest('.fed-server').querySelector('strong').textContent, 'Gamma');
    assert.equal(ui.q('#fedSrvStatus0').closest('.fed-server').querySelector('strong').textContent, 'New beta');
});

test('a failed switch cannot be silently retried by an ordinary edit or falsely confirmed', async t => {
    const gate = deferredReply();
    const ui = await page(t, () => snapshot, {
        Configuration: () => ({ RemoteServers: [friendRow('a', 'Alpha')] }),
        'Servers/a?setEnabled=false': () => gate.response,
        'Servers/a': () => ({ success: true })
    });
    openConnection(ui.q, 0);
    chooseServerField(ui, 0, 'Enabled', false);
    chooseServerField(ui, 0, 'Pri', '2');
    gate.finish({ success: false, message: 'Could not change this switch' });
    await settle();
    const writes = ui.calls.filter(c => c.options.method === 'PUT');
    assert.deepEqual(writes.map(w => w.route), ['Servers/a?setEnabled=false', 'Servers/a']);
    assert.equal(JSON.parse(writes[1].options.body).Enabled, true);
    assert.equal(ui.q('.fedSrvEnabled').checked, true);
    assert.match(ui.q('#fedSrvStatus0').textContent, /switch failed/);
});

test('an account change discards old server acknowledgements and queued writes', async t => {
    const gate = deferredReply();
    const ui = await page(t, () => snapshot, {
        Configuration: () => ({ RemoteServers: [friendRow('a', 'Alpha')] }), 'Servers/a': () => gate.response
    });
    openConnection(ui.q, 0);
    chooseServerField(ui, 0, 'Name', 'Draft');
    chooseServerField(ui, 0, 'Pri', '8');
    ui.changeUser();
    gate.finish({ success: true });
    await settle();
    assert.equal(ui.calls.filter(c => c.options.method === 'PUT').length, 1);
    assert.equal(ui.q('#fedSrvStatus0').closest('.fed-server').querySelector('strong').textContent, 'Alpha');
    assert.doesNotMatch(ui.q('#fedSrvStatus0').textContent, /Saved/);
});

test('full configuration waits for connection saves and never posts stale server rows', async t => {
    const gate = deferredReply(), posts = [];
    const ui = await page(t, () => snapshot, {
        Configuration: options => {
            if (options.method === 'POST') { posts.push(JSON.parse(options.body)); return { success: true }; }
            return { RemoteServers: [friendRow('a', 'Alpha')] };
        },
        'Servers/a': () => gate.response
    });
    openConnection(ui.q, 0);
    chooseServerField(ui, 0, 'Pri', '5');
    ui.q('#fedChkFastStart').click();
    await new Promise(resolve => ui.w.setTimeout(resolve, 560));
    assert.equal(posts.length, 0);
    gate.finish({ success: true });
    await settle();
    assert.equal(posts.length, 1);
    assert.equal(Object.hasOwn(posts[0], 'RemoteServers'), false);
});

test('an earlier configuration read cannot undo a later connection acknowledgement', async t => {
    const get = deferredReply(), put = deferredReply();
    const alpha = friendRow('a', 'Alpha'), beta = friendRow('b', 'Beta');
    let reads = 0;
    const ui = await page(t, () => snapshot, {
        Configuration: () => ++reads === 1 ? { RemoteServers: [alpha, beta] } : get.response,
        'Servers/a': () => ({ success: true }), 'Servers/b': () => put.response
    });
    ui.w.confirm = () => true;
    openConnection(ui.q, 1);
    chooseServerField(ui, 1, 'Name', 'Confirmed');
    ui.q('[data-fed-action="manage-friend"][data-i="0"]').click();
    ui.q('[data-fed-action="remove-friend"][data-i="0"]').click();
    await settle();
    assert.equal(reads, 2);
    put.finish({ success: true });
    await settle();
    get.finish({ RemoteServers: [beta] });
    await settle();
    assert.equal(ui.q('.fedSrvName').value, 'Confirmed');
    assert.equal(ui.q('.fed-server-head strong').textContent, 'Confirmed');
});

test('a removed row never transfers its pending edits, status or error to its successor', async t => {
    const put = deferredReply(), beta = friendRow('b', 'Beta');
    let reads = 0;
    const ui = await page(t, () => snapshot, {
        Configuration: () => ({ RemoteServers: ++reads === 1 ? [friendRow('a', 'Alpha'), beta] : [beta] }),
        'Servers/a': options => options.method === 'DELETE' ? { success: true } : put.response
    });
    ui.w.confirm = () => true;
    openConnection(ui.q, 0);
    chooseServerField(ui, 0, 'Name', 'Draft');
    chooseServerField(ui, 0, 'Name', 'Later draft');
    ui.q('[data-fed-action="remove-friend"][data-i="0"]').click();
    await settle();
    put.finish({ success: false, message: 'Removed server' });
    await settle();
    assert.equal(ui.q('.fed-server-head strong').textContent, 'Beta');
    assert.equal(ui.q('#fedSrvStatus0').textContent, '');
    assert.equal(ui.calls.filter(c => c.options.method === 'PUT').length, 1);
});

test('a manual sync supersedes the previous poll and only counts libraries in the active run', async t => {
    let release;
    const delayed = new Promise(resolve => { release = resolve; });
    let request = 0;
    const row = { key:'one', serverName:'First', remoteLibraryName:'Movies', localLibraryName:'Films',
        state:'downloading', mode:'changes', toDownload:100, downloaded:83, runId:'new' };
    const { q, calls, intervals } = await page(t, () => snapshot, {
        'Sync/Status': () => ++request === 1 ? delayed : { runId:'new', running:true,
            libraries:[row, { ...row, key:'other', runId:'older', state:'failed' }] },
        'Refresh?background=true': () => ({ started:true })
    });
    const timer = intervals.find(i => i.ms === 2000 && i.fn.toString().includes('loadSyncStatus'));
    for (let i = 0; i < 30; i++) timer.fn();
    assert.equal(request, 1);
    q('[data-fed-action="refresh-cache"]').click();
    await settle();
    assert.equal(request, 2);
    assert.ok(calls.find(c => c.route === 'Sync/Status').options.signal.aborted);
    assert.match(q('#fedSyncHealth').textContent, /Syncing First · Movies · 83 of 100 titles downloaded/);
    release({ runId:'older', running:false, finishedUtc:now, libraries:[] });
    await settle();
    assert.match(q('#fedSyncHealth').textContent, /83 of 100/);
    assert.doesNotMatch(q('#fedSaveMsg').textContent, /finished/i);
});

test('closing the settings page cancels a status read and ignores a late result', async t => {
    let release;
    const delayed = new Promise(resolve => { release = resolve; });
    const { q, w, calls } = await page(t, () => snapshot, { 'Sync/Status': () => delayed });
    const before = q('#fedSyncStatusList').innerHTML;
    q('#federationConfigPage').dispatchEvent(new w.Event('pagehide', { bubbles:true }));
    assert.ok(calls.find(c=>c.route==='Sync/Status').options.signal.aborted);
    release({running:false, libraries:[]});
    await settle();
    assert.equal(q('#fedSyncStatusList').innerHTML, before);
});

test('retained dashboard locks on sign-out without reusing a saved token or sending queued settings', async t => {
    const { q, w, calls, intervals } = await page(t, () => snapshot);
    w.localStorage.setItem('jellyfin_credentials', JSON.stringify({ Servers: [
        { Url:'https://fixture.invalid/base', AccessToken:'old-session' }
    ] }));
    const before = calls.length;
    w.ApiClient.accessToken = () => null;
    intervals.filter(i => i.ms === 2000).forEach(i => i.fn());
    await settle();
    assert.equal(q('.content-primary').hidden, true);
    assert.match(q('.fed-session-changed').textContent, /Reload/);
    assert.equal(calls.length, before);
});

test('live sync shows current transfers separately from completed, queued, saving and historical libraries', async t => {
    const base = { runId:'now', serverId:'alpha', serverName:'Alpha', localLibraryName:'Movies', mode:'changes' };
    const rows = [
        { ...base, key:'old', runId:'before', state:'failed', serverName:'Earlier', serverId:'other',
            remoteLibraryName:'Old', error:'Older problem', toDownload:100000, downloaded:5000 },
        { ...base, key:'done', state:'done', remoteLibraryName:'Completed', toDownload:1000, downloaded:1000 },
        { ...base, key:'ready', state:'ready', remoteLibraryName:'Later', toDownload:2000, downloaded:0 },
        { ...base, key:'wait', state:'waiting', remoteLibraryName:'Waiting' },
        { ...base, key:'saving', state:'saving', remoteLibraryName:'Saving', toDownload:12, downloaded:12 },
        { ...base, key:'first', state:'downloading', remoteLibraryName:'First', toDownload:60, downloaded:12 },
        { ...base, key:'second', state:'downloading', remoteLibraryName:'Second', toDownload:40, downloaded:6 },
        { ...base, key:'error', state:'failed', remoteLibraryName:'Stopped', toDownload:45, downloaded:10 }
    ];
    const { q } = await page(t, () => snapshot, {
        'Sync/Status': () => ({ runId:'now', running:true, libraries:rows })
    });
    const banner = q('#fedSyncHealth').textContent;
    assert.match(banner, /Syncing Alpha.*1 of 7 libraries finished/);
    assert.match(banner, /2 active transfers.*18 of 100 titles downloaded/);
    assert.match(banner, /2 queued/);
    assert.match(banner, /1 failed/);
    assert.match(banner, /adding to Jellyfin/);
    assert.doesNotMatch(banner, /Earlier|1,000|2,000/);
    const list = q('#fedSyncStatusList');
    assert.equal(list.querySelectorAll('[role="progressbar"]').length, 2);
    assert.match(list.querySelector('[data-sync-key="wait"]').textContent, /Queued for this sync/);
    assert.ok(list.textContent.indexOf('First') < list.textContent.indexOf('Completed'));
    assert.ok(list.textContent.indexOf('Other libraries') > list.textContent.indexOf('Completed'));
    assert.match(list.textContent, /Other libraries.*Earlier results.*Older problem/);
    assert.equal(list.querySelectorAll('[data-fed-action="full-resync"]').length, 1);
});

test('a completed retry leaves historical failures accessible without reporting them as a failure of the retry', async t => {
    const earlierFailure = { runId:'first', key:'old', serverName:'North', serverId:'north',
        state:'failed', remoteLibraryName:'Cinema', localLibraryName:'Movies', error:'Offline yesterday' };
    const active = { runId:'retry', key:'new', serverName:'<West>', serverId:'west',
        state:'waiting', remoteLibraryName:'Series', localLibraryName:'TV' };
    let status = { running:true, runId:'retry', libraries:[earlierFailure, active] };
    const { q, intervals } = await page(t, () => snapshot, {
        Status: () => ({ totalServers:2, activeServers:2 }),
        'Sync/Status': () => status
    });
    assert.match(q('#fedSyncHealth').textContent, /Syncing <West> · Series · Queued/);
    assert.equal(q('#fedSyncHealth west'), null);
    const poll = intervals.find(i => i.ms === 2000 && i.fn.toString().includes('loadSyncStatus'));
    status = { running:false, runId:'retry', finishedUtc:now,
        libraries:[earlierFailure, { ...active, state:'done', downloaded:1, total:1, lastSuccessUtc:now }] };
    poll.fn();
    await settle();
    assert.equal(q('#fedSaveMsg').textContent, 'Sync finished');
    assert.equal(q('#fedNextStep').hidden, true);
    assert.match(q('#fedSyncStatusList').textContent, /Latest sync.*1 item.*Earlier results.*Offline yesterday/);
    const retry = q('[data-fed-action="retry-friend"]');
    assert.equal(retry.getAttribute('data-server-id'), 'north');
    assert.equal(retry.disabled, false);
});

test('failed sync checks only the saved friend, shows safe guidance, and opens its Connection controls', async t => {
    const source = { state:'failed', key:'failed', serverId:'b', serverName:'Same name', localLibraryName:'Movies',
        remoteLibraryName:'Cinema', error:'This friend no longer accepts this server’s key.' };
    const { q, calls, w } = await page(t, () => snapshot, {
        Configuration: () => ({ RemoteServers:[friendRow('a','Same name'), friendRow('b','Same name')] }),
        'Sync/Status': () => ({ libraries:[source, { ...source, key:'other' }] }),
        TestServer: () => ({success:true, message:'private-failure', serverInfo:{name:'private-friend', suggestedUserId:'user-id'}})
    });
    q('#fedTabLibraries').click();
    assert.equal(w.document.querySelectorAll('[data-fed-action="sync-check"]').length, 1);
    assert.match(q('.fed-sync-advice').textContent, /Reconnect/);
    assert.equal(calls.filter(c => c.route === 'TestServer').length, 0);
    q('[data-fed-action="sync-check"]').click();
    await settle();
    assert.deepEqual(JSON.parse(calls.find(c => c.route === 'TestServer').options.body), { Id:'b', Url:'https://b.invalid' });
    assert.match(q('.fed-sync-advice').textContent, /Connection works/);
    assert.doesNotMatch(q('#fedSyncStatusList').textContent, /https:|private|user-id/);
    q('[data-fed-action="sync-manage"]').click();
    assert.equal(w.document.activeElement, q('#fedSrvStatus1').closest('.fed-server').querySelector('[data-section="connection"]'));
    assert.equal(calls.filter(c => c.options.method === 'PUT').length, 0);
});

test('failed Flex sync checks only by ID, never prints errors and cancels a late check', async t => {
    const gate = deferredReply();
    let checks = 0;
    const { q, calls } = await page(t, () => snapshot, {
        'Sync/Status': () => ({ libraries:[{serverId:'flex', state:'failed', key:'x', serverName:'Flex', error:'unreachable'}] }),
        TestServer: () => ++checks === 1 ? { success:false, message:'https://private.invalid' } : gate.response
    });
    q('#fedTabLibraries').click();
    const button = q('[data-fed-action="sync-check"]');
    button.click();
    await settle();
    assert.deepEqual(JSON.parse(calls.find(c => c.route === 'TestServer').options.body), {Id:'flex'});
    assert.match(q('.fed-sync-advice').textContent, /Flex did not connect/);
    assert.doesNotMatch(q('.fed-sync-advice').textContent, /private/);
    button.click();
    button.click();
    q('#fedTabFriends').click();
    assert.equal(calls.filter(c => c.route === 'TestServer').at(-1).options.signal.aborted, true);
    gate.finish({success:true});
    await settle();
    assert.equal(checks, 2);
    assert.doesNotMatch(q('.fed-sync-advice').textContent, /Connection works/);
});

async function pairingPage(t, routes) {
    const ui = await page(t, () => snapshot, routes);
    ui.q('#fedTabAdvanced').click();
    const opened = new Promise(resolve => ui.q('#fedPairingCard').addEventListener('toggle', resolve, { once:true }));
    ui.q('[data-fed-action="pairing-open"]').click();
    await opened;
    await settle();
    return ui;
}

test('pairing stays locked on missing, old and unsupported versions and never silently enables', async t => {
    const stale = { enabled:true, available:true, friends:[{ serverId:'old', name:'Old friend', safetyNumber:'old' }] };
    let data = stale;
    const { q, intervals, calls } = await pairingPage(t, { 'Pairing/Status': () => data });
    const poll = intervals.find(i => i.fn.name === 'loadPairingStatus').fn;
    for (const invalid of [stale, { ...stale, hybridVersion:1 }, { ...stale, hybridVersion:2, available:false }]) {
        data = invalid;
        await poll();
        await settle();
        assert.equal(q('#fedChkEnablePairing').disabled, true);
        assert.equal(q('#fedPairingSteps').hidden, true);
        assert.equal(q('.fedPairConfirmChk'), null);
        q('[data-fed-action="pairing-make"]').click();
    }
    assert.equal(calls.filter(c => c.options.method === 'POST').length, 0);
});

test('pairing requires explicit v2 opt-in, validates codes, confirms only the current number and clears on sign-out', async t => {
    const config = { hybridVersion:2, available:true, enabled:false, portFirst:47950, portLast:47999, friends:[] };
    const friend = { serverId:'f1', name:'Test', callsItself:'<b>Friend</b>', safetyNumber:'01234 56789 12345 12345 12345 12345', confirmed:false };
    const { q, w, calls, intervals, changeUser } = await pairingPage(t, {
        'Pairing/Status': () => config,
        'Settings/Pairing': opts => { config.enabled = JSON.parse(opts.body).EnablePairing; return { success:true }; },
        'Pairing/Offer': () => ({ Success:true, Code:'JFP2.first', Expires:new Date(Date.now() + 900000).toISOString() }),
        'Pairing/Answer': () => ({ success:true, code:'JFP2.second' }),
        'Pairing/Complete': () => { config.friends = [friend]; return { success:true }; },
        'Pairing/f1/Confirm': () => { friend.confirmed = true; return { success:true }; }
    });
    const posts = route => calls.filter(c => c.route === route && c.options.method === 'POST');
    const action = name => q('[data-fed-action="pairing-' + name + '"]');
    assert.equal(q('#fedPairingCard').open, true);
    assert.equal(q('#fedPanelAdvanced').dataset.settingsView, 'advanced');
    assert.equal(q('#fedChkEnablePairing').disabled, false);
    assert.equal(action('make').disabled, true);
    assert.equal(posts('Settings/Pairing').length, 0);
    q('#fedChkEnablePairing').click();
    await settle();
    assert.deepEqual(JSON.parse(posts('Settings/Pairing')[0].options.body),
        { HybridVersion:2, EnablePairing:true, PortFirst:47950, PortLast:47999 });
    assert.equal(q('#fedPairingSteps').hidden, false);
    action('make').click();
    await settle();
    assert.equal(q('#fedPairingOfferCode').value, 'JFP2.first');
    for (const code of ['JFP1.abc', 'JFP2.'+'a'.repeat(1996), '', 'https://not-a-code.invalid']) {
        q('#fedPairingAnswerInput').value = code;
        action('answer').click();
    }
    assert.equal(posts('Pairing/Answer').length, 0);
    q('#fedPairingAnswerInput').value = 'JFP2.offer';
    action('answer').click();
    await settle();
    assert.equal(q('#fedPairingAnswerCode').value, 'JFP2.second');
    assert.equal(q('#fedPairingAnswerInput').value, '');
    q('#fedPairingCompleteInput').value = 'JFP2.answer';
    action('complete').click();
    await settle();
    assert.equal(q('#fedPairingOfferCode').value, '');
    assert.equal(q('#fedPairingFriends b'), null);
    assert.equal(action('confirm').disabled, true);
    q('.fedPairConfirmChk').click();
    assert.equal(action('confirm').disabled, false);
    friend.safetyNumber = '12345 67890 12345 12345 12345 12345';
    intervals.find(i => i.fn.name === 'loadPairingStatus').fn();
    await settle();
    assert.equal(action('confirm').disabled, true);
    assert.equal(posts('Pairing/f1/Confirm').length, 0);
    q('.fedPairConfirmChk').click();
    action('confirm').click();
    await settle();
    assert.deepEqual(JSON.parse(posts('Pairing/f1/Confirm')[0].options.body), {SafetyNumber:friend.safetyNumber});
    assert.match(q('#fedPairingFriends').textContent, /Waiting for your friend/);
    q('#fedPairingCompleteInput').value = 'JFP2.secret';
    changeUser();
    intervals.filter(i => i.ms === 2000).forEach(i => i.fn());
    await settle();
    assert.equal(q('#fedPairingCompleteInput').value, '');
    assert.equal(q('#fedPairingAnswerCode').value, '');
    assert.equal(q('#fedPairingFriends').textContent, '');
    assert.doesNotMatch(JSON.stringify(w.localStorage), /JFP2/);
});

test('a pairing answer that arrives after leaving Settings is ignored', async t => {
    const gate = deferredReply();
    const {q, calls} = await pairingPage(t, {
        'Pairing/Status': () => ({ HybridVersion:2, Enabled:true, Available:true, PortFirst:45000, PortLast:45050 }),
        'Pairing/Answer': () => gate.response
    });
    q('#fedPairingAnswerInput').value = 'JFP2.offer';
    q('[data-fed-action="pairing-answer"]').click();
    q('#fedTabFriends').click();
    assert.equal(calls.find(c => c.route === 'Pairing/Answer').options.signal.aborted, true);
    gate.finish({success:true, code:'JFP2.late'});
    await settle();
    assert.equal(q('#fedPairingAnswerCode').value, '');
    assert.equal(q('#fedPairingAnswerInput').value, '');
    assert.equal(q('#fedPairingSteps').hidden, true);
});

test('idle session polling slows down, then resumes on visibility and never overlaps or exposes late replies', async t => {
    let waiting;
    const { w, q, calls, intervals, changeUser } = await page(t, () => snapshot, {
        NowWatching: () => new Promise(resolve => { waiting = resolve; })
    });
    const timer = intervals.find(i => i.ms === 5000 && i.fn.toString().includes('loadWatching'));
    const reads = () => calls.filter(c => c.route === 'NowWatching');
    timer.fn(); timer.fn();
    assert.equal(reads().length, 1);
    waiting([]); await settle();
    timer.fn();
    assert.equal(reads().length, 1);
    w.document.dispatchEvent(new w.Event('visibilitychange'));
    assert.equal(reads().length, 2);
    waiting([{itemName:'Test movie'}]); await settle();
    assert.match(q('#fedWatchingList').textContent,/Test movie/);
    timer.fn();
    assert.equal(reads().length, 3);
    changeUser();
    waiting([{itemName:'other viewer'}]); await settle();
    assert.doesNotMatch(q('#fedWatchingList').textContent,/other viewer/);
    assert.equal(q('.content-primary').hidden,true);
});

test('settings shortcuts navigate without changing a value and pairing can start from Friends', async t => {
    const {q, calls} = await page(t, () => snapshot);
    q('#fedTabAdvanced').click();
    for (const group of ['sync','conversion','network']) {
        q('#fedSettingsBasic').click();
        q('[data-fed-action="settings-jump"][data-group="'+group+'"]').click();
        assert.equal(q('#fedPanelAdvanced').dataset.settingsView,'advanced');
        assert.ok(q('[data-fed-group="'+group+'"]').open);
    }
    q('#fedTabFriends').click();
    q('#fedNewFriendOpen').click();
    q('[data-fed-action="pairing-from-friends"]').click();
    await settle();
    assert.ok(q('#fedPairingCard').open);
    assert.ok(q('#fedPanelAdvanced').classList.contains('fed-tabpanel-active'));
    assert.equal(calls.filter(c => c.options.method === 'POST').length,0);
});

test('idle dashboard does not contact every friend and overlapping tab visits share one discovery', async t => {
    let finish;
    const {q,calls} = await page(t, () => snapshot, {
        GetRemoteLibraries: () => new Promise(resolve => { finish = resolve; })
    });
    const count = () => calls.filter(c => c.route === 'GetRemoteLibraries').length;
    q('#fedTabLog').click();
    q('#fedTabAdvanced').click();
    q('#fedTabFriends').click();
    await settle();
    assert.equal(count(),0);
    q('#fedTabLibraries').click();
    q('#fedTabFriends').click();
    q('#fedTabLibraries').click();
    assert.equal(count(),1);
    finish({success:true,servers:[{serverId:id,serverName:'one',libraries:[{name:'Local fixture',id:'a',collectionType:'movies'}]}]});
    await settle();
    assert.match(q('#fedPickerList').textContent,/Local fixture/);
    q('#fedTabFriends').click();
    q('#fedTabLibraries').click();
    assert.equal(count(),1);
});

test('a removed friend leaves no stale picks and a new friend cannot silently save an existing draft', async t => {
    let roster = [friendRow('one','North'), friendRow('two','South')];
    let sent = [];
    const {q,w,calls} = await page(t, () => snapshot, {
        Configuration: options => {
            if (options.method === 'POST') sent.push(JSON.parse(options.body).LibraryMappings);
            return {RemoteServers:roster, LibraryMappings:sent.at(-1) || []};
        },
        GetRemoteLibraries: () => ({success:true,servers:roster.map(s => ({
            serverName:s.Name, serverId:s.Id, libraries:[{id:'same',name:s.Name+' Movies',collectionType:'movies'}]
        }))}),
        'Servers/one': () => {
            roster = [roster[1],friendRow('three','New')];
            return {success:true};
        }
    });
    q('#fedTabLibraries').click();
    await settle();
    const picks = () => [...w.document.querySelectorAll('.fedPickLib')];
    assert.equal(picks().length,2);
    picks().forEach(box => box.click());
    q('#fedTabFriends').click();
    w.confirm = () => true;
    q('[data-fed-action="manage-friend"][data-i="0"]').click();
    q('[data-fed-action="remove-friend"][data-i="0"]').click();
    await settle();
    assert.equal(calls.filter(c => c.route==='GetRemoteLibraries').length,1);
    assert.equal(q('#fedOnboardRoot').childElementCount,0);
    q('#fedTabLibraries').click();
    assert.equal(picks().length,1);
    assert.equal(picks()[0].checked,true);
    assert.match(q('#fedPickerList').textContent,/South Movies/);
    assert.equal(sent.length,0);
    q('#fedBtnSave').click();
    await settle(); await settle();
    assert.equal(sent.length,1);
    assert.deepEqual(sent[0].flatMap(m => m.RemoteLibrarySources.map(s => s.ServerId)),['two']);
    assert.equal(calls.filter(c => c.route==='GetRemoteLibraries').length,2);
    assert.match(q('#fedOnboardRoot').textContent,/New/);
});

test('a new friend cannot capture a library edit made during discovery', async t => {
    let stage = 0, resolve;
    const posts = [];
    const {q,w} = await page(t, () => snapshot, {
        Configuration: options => {
            if (options.method === 'POST') {
                posts.push(JSON.parse(options.body));
                stage++;
                return {success:true};
            }
            return {RemoteServers:[friendRow('one','A'), ...(stage?[friendRow('two','B')]:[])],
                LibraryMappings:[{LocalLibraryName:'Draft',MediaType:'Movie',RemoteLibrarySources:[]}]};
        },
        GetRemoteLibraries: () => new Promise(done => { resolve=done; })
    });
    q('#fedChkFastStart').click();
    await new Promise(done => w.setTimeout(done,600));
    q('#fedTabLibraries').click();
    const input = q('.fedMapName');
    input.value = 'Edited while loading';
    input.dispatchEvent(new w.Event('input',{bubbles:true}));
    resolve({success:true,servers:[{serverId:'two',serverName:'B',libraries:[{id:'movies',name:'Films',collectionType:'movies'}]}]});
    await settle();
    assert.equal(q('#fedOnboardRoot').childElementCount,0);
    assert.equal(q('#fedBtnSave').disabled,false);
    assert.equal(posts.length,1);
    assert.equal(q('.fedMapName').value,'Edited while loading');
});

test('a new paired server refreshes the library picker without ordinary onboarding', async t => {
    let stage = 0;
    const {q,w,calls} = await page(t, () => snapshot, {
        Configuration: options => {
            if (options.method === 'POST') { stage++; return {success:true}; }
            return {RemoteServers:[friendRow('one','A'), ...(stage?[{...friendRow('paired','B'),Paired:true}]:[])]};
        },
        GetRemoteLibraries: () => ({success:true,servers: ['one', ...(stage?['paired']:[])].map(serverId => ({
            serverId,serverName:serverId,libraries:[{id:'movies',name:serverId+' Movies',collectionType:'movies'}]
        }))})
    });
    q('#fedTabLibraries').click();
    await settle();
    q('#fedChkFastStart').click();
    await new Promise(done => w.setTimeout(done,600));
    assert.equal(q('#fedOnboardRoot').childElementCount,0);
    assert.equal(calls.filter(c=>c.route==='GetRemoteLibraries').length,2);
    assert.match(q('#fedPickerList').textContent,/paired Movies/);
});

test('Link my servers opens the correct row and applies the returned code without a refresh', async t => {
    let started = false;
    const { q, calls } = await page(t, () => snapshot, {
        'Link/Status': () => started ? [{ friendId: id, code: '123456', codeSecondsLeft: 15, secondsLeft: 90 }] : [],
        ['Link/' + id + '/Start']: () => { started = true; return { success: true, message: 'Started' }; }
    });
    q('[data-fed-action="link-panel"]').click();
    await settle();
    assert.equal(started, false);
    const start = q('[data-fed-action="link-start"]');
    start.click(); start.click();
    await settle();
    assert.equal(calls.filter(x => x.route.endsWith('/Start')).length, 1);
    assert.equal(q('.fed-link-code').textContent, '123 456');
    assert.ok(q('.fed-link-input'));
    assert.equal(q('.fed-link-input').hasAttribute('is'), false);
});

test('discovery waits for explicit review and never sends an invitation on selection', async t => {
    const { q, calls } = await page(t, () => snapshot, {
        'Discovery/Refresh': () => ({count:1}),
        'Discovery/Search': () => [{name:'New server',url:'https://new.invalid'}]
    });
    q('#fedNewFriendOpen').click();
    q('[data-fed-action="discovery-open"]').click();
    await settle();
    assert.equal(calls.filter(x => x.route === 'Discovery/Refresh').length, 1);
    q('[data-fed-action="discovery-add-friend"]').click();
    assert.equal(q('#fedFriendUrl').value, 'https://new.invalid');
    assert.equal(calls.filter(x => x.route === 'Friends/Send').length, 0);
});

test('sending twice creates one invite, ignores an old inbox response and keeps the next address', async t => {
    const first = deferredReply(), send = deferredReply();
    let loads = 0;
    const ui = await page(t, () => snapshot, {
        Friends: () => ++loads === 1 ? first.response : { incoming: [], outgoing: [{ Id:'one', RemoteServerName:'Alex', RemoteServerUrl:'https://alex.invalid' }] },
        'Friends/Send': () => send.response
    });
    ui.q('[data-fed-action="new-friend-open"]').click();
    const url = ui.q('#fedFriendUrl'), button = ui.q('[data-fed-action="send-friend-request"]');
    url.value = 'https://alex.invalid';
    button.click();
    button.click();
    assert.ok(button.disabled);
    assert.equal(ui.calls.filter(c => c.route === 'Friends/Send').length, 1);
    url.value = 'https://next.invalid';
    send.finish({success:true, message:'Invitation sent'});
    await settle();
    first.finish({incoming:[], outgoing:[]});
    await settle();
    assert.match(ui.q('#fedFriendOutgoing').textContent,/Alex/);
    assert.equal(url.value,'https://next.invalid');
    assert.equal(button.disabled,false);
});

test('pending invites poll only the active page and a new friend appears after remote acceptance', async t => {
    let accepted = false;
    const ui = await page(t, () => snapshot, {
        Configuration: () => ({RemoteServers:accepted ? [friendRow('alex','Alex')] : []}),
        Friends: () => accepted ? { connectedIds:['alex'], incoming:[], outgoing:[] }
            : { connectedIds:[], incoming:[], outgoing:[{ Id:'a', RemoteServerName:'Alex', RemoteServerUrl:'https://alex.invalid' }] }
    });
    const timer = ui.intervals.find(i => i.fn.toString().includes('loadFriendRequests(true)'));
    let now = Date.now() + 20000;
    ui.w.Date.now = () => now;
    accepted = true;
    timer.fn();
    await settle(); await settle();
    assert.equal(ui.q('#fedFriendOutgoing').textContent, '');
    assert.match(ui.q('.fed-server-head strong').textContent,/Alex/);
    const before = ui.calls.filter(c => c.route === 'Friends').length;
    now += 20000;
    timer.fn();
    await settle();
    assert.equal(ui.calls.filter(c => c.route === 'Friends').length,before);
});

test('removal disables repeated clicks and distinguishes delayed library cleanup', async t => {
    const pending = deferredReply();
    let removed = false;
    const ui = await page(t, () => snapshot, {
        Configuration: () => ({RemoteServers: removed ? [] : [friendRow('alex','Alex')]}),
        'Servers/alex': () => pending.response
    });
    ui.w.confirm = () => true;
    ui.q('[data-fed-action="manage-friend"]').click();
    const button = ui.q('[data-fed-action="remove-friend"]');
    button.click(); button.click();
    assert.ok(button.disabled);
    assert.equal(ui.calls.filter(c => c.options.method === 'DELETE').length, 1);
    removed = true;
    pending.finish({success:true, cleanupPending:true});
    await settle(); await settle();
    assert.match(ui.q('#fedFriendStatus').textContent,/Libraries will update/);
    assert.equal(ui.q('[data-fed-action="manage-friend"]'),null);
});

test('choose a compatible destination without autosaving the library or resetting appearance preferences', async t => {
    const saved = [];
    const { q, w } = await page(t, () => snapshot, {
        Configuration: options => {
            if (options.method === 'POST') saved.push(JSON.parse(options.body));
            return { RemoteServers: [{ Id:'n', Name:'North', Enabled:true }], LibraryMappings:[],
                ShowPlaybackServerLabel:true, ShowFederatedCloudBadges:true, UseJellyfinLayout:true, ...saved.at(-1) };
        },
        LocalLibraries: () => [
            { name:'Films', collectionType:'movies' }, { name:'Family & friends', collectionType:'movies' },
            { name:'Drama', collectionType:'tvshows' }
        ],
        GetRemoteLibraries: () => ({success:true, servers:[{ serverId:'n', serverName:'North', libraries:[
            { id:'cinema', name:'Movies', collectionType:'movies' }
        ]}]})
    });
    q('#fedTabLibraries').click();
    await settle();
    q('.fedPickLib').click();
    const select = q('.fedPickDest');
    assert.deepEqual([...select.options].map(o => o.value), ['Films', 'Family & friends']);
    select.value = 'Family & friends';
    select.dispatchEvent(new w.Event('change', {bubbles:true}));
    assert.equal(saved.length, 0);
    q('#fedTabAdvanced').click();
    assert.equal(q('#fedChkPlaybackServerLabel').disabled, true);
    assert.equal(q('#fedChkCloudBadge').disabled, true);
    q('#fedChkJellyfinLayout').click();
    assert.equal(q('#fedChkPlaybackServerLabel').disabled, false);
    assert.equal(q('#fedChkCloudBadge').checked, true);
    q('#fedChkTmdbCovers').click();
    await new Promise(resolve => w.setTimeout(resolve, 600));
    assert.equal(saved.length, 1);
    assert.deepEqual(saved[0].LibraryMappings, []);
    assert.equal(saved[0].UseJellyfinLayout, false);
    assert.equal(saved[0].EnableTmdbCovers, true);
    q('#fedTabLibraries').click();
    q('#fedBtnSave').click();
    await settle();
    assert.equal(saved[1].LibraryMappings[0].LocalLibraryName, 'Family & friends');
});

test('first connection keeps the chosen destination for a library retry without resubmitting sharing', async t => {
    let accepted = false;
    const server = {...friendRow('north','North'), ShareAllLibraries:false, SharingRevision:'opened'};
    const local = ['Films', 'Cinema', 'Family & friends'].map((name, i) =>
        ({id:'local-' + i, name, collectionType:'movies'}));
    const sent = [];
    let mappings = [{LocalLibraryName:'Films', MediaType:'Movie', AutoManaged:false, RemoteLibrarySources:[]}];
    const { q, w, intervals, calls } = await page(t, () => snapshot, {
        Configuration: options => {
            if (options.method === 'POST') {
                sent.push(JSON.parse(options.body).LibraryMappings);
                if (sent.length === 1) throw new Error('Library save interrupted');
                mappings = sent[1];
            }
            return {RemoteServers:accepted ? [server] : [], LibraryMappings:mappings};
        },
        Friends: () => accepted ? {connectedIds:['north'], incoming:[], outgoing:[]}
            : {connectedIds:[], incoming:[], outgoing:[{Id:'a', RemoteServerName:'North', RemoteServerUrl:server.Url}]},
        LocalLibraries: () => local,
        GetRemoteLibraries: () => ({success:true, servers:[{serverId:'north', serverName:'North', libraries:[
            {id:'movies', name:'Features', collectionType:'movies'},
            {id:'other', name:'Other', collectionType:'unknown'}
        ]}]}),
        'Friends/north/Sharing': () => ({success:true})
    });
    const now = Date.now() + 20000;
    w.Date.now = () => now;
    accepted = true;
    intervals.find(i => i.fn.toString().includes('loadFriendRequests(true)')).fn();
    await settle(); await settle();
    const destination = q('#fedOnboardRoot select.fedOnbDest');
    assert.deepEqual([...destination.options].map(o => o.value), ['Cinema', 'Family & friends']);
    assert.equal(q('.fedOnbRecv[data-library="other"]').disabled, true);
    destination.value = 'Family & friends';
    destination.dispatchEvent(new w.Event('change', {bubbles:true}));
    assert.equal(sent.length, 0);
    q('[data-fed-action="onboard-save"]').click();
    await settle(); await settle();
    assert.equal(sent.length, 1);
    assert.match(q('#fedErrorContainer').textContent, /Library save interrupted/);
    q('#fedTabLibraries').click();
    assert.equal(q('.fedPickLib').checked, true);
    assert.equal(q('.fedPickDest').value, 'Family & friends');
    assert.equal(q('#fedBtnSave').disabled, false);
    q('#fedBtnSave').click();
    await settle(); await settle();
    assert.equal(sent.length, 2);
    assert.deepEqual(sent[1], sent[0]);
    assert.deepEqual(mappings.map(m => m.LocalLibraryName), ['Films', 'Family & friends']);
    assert.deepEqual(mappings[1].RemoteLibrarySources.map(s => s.RemoteLibraryId), ['movies']);
    const shares = calls.filter(c => c.route === 'Friends/north/Sharing');
    assert.equal(shares.length, 1);
    assert.equal(JSON.parse(shares[0].options.body).ShareAll, false);
    assert.deepEqual(JSON.parse(shares[0].options.body).FolderIds, []);
    assert.equal(q('#fedBtnSave').disabled, true);
});

test('a draft custom mapping cannot claim the same destination as a selected library', async t => {
    const { q, w, calls } = await page(t, () => snapshot, {
        Configuration: () => ({RemoteServers:[friendRow('north','North')],
            LibraryMappings:[{LocalLibraryName:'Specials', MediaType:'Movie', AutoManaged:false, RemoteLibrarySources:[]}]}),
        LocalLibraries: () => [{id:'one', name:'Movies', collectionType:'movies'}, {id:'two', name:'Family', collectionType:'movies'}],
        GetRemoteLibraries: () => ({success:true, servers:[{serverId:'north', serverName:'North',
            libraries:[{id:'features', name:'Features', collectionType:'movies'}]}]})
    });
    q('#fedTabLibraries').click();
    await settle();
    q('.fedPickLib').click();
    const destination = q('.fedPickDest');
    destination.value = 'Family';
    destination.dispatchEvent(new w.Event('change', {bubbles:true}));
    const custom = q('.fedMapName');
    custom.value = 'family';
    custom.dispatchEvent(new w.Event('input', {bubbles:true}));
    q('#fedBtnSave').click();
    await settle();
    assert.match(q('#fedErrorContainer').textContent, /Features.*custom mapping/);
    assert.equal(q('#fedBtnSave').disabled, false);
    assert.ok(!calls.some(c => c.route === 'Configuration' && c.options.method === 'POST'));
});

test('retry reads one friend once and preserves other edits, destinations and active filters', async t => {
    const retry = deferredReply();
    const saved = [];
    const friend = 'west&co';
    const route = 'GetRemoteLibraries?serverId=' + encodeURIComponent(friend);
    const { q, w, calls } = await page(t, () => snapshot, {
        Configuration: options => {
            if (options.method === 'POST') saved.push(JSON.parse(options.body).LibraryMappings);
            return {
                RemoteServers:[friendRow('north','North'), friendRow(friend,'West <img>')],
                LibraryMappings:saved.at(-1) || [{ LocalLibraryName:'Cinema', MediaType:'Movie', AutoManaged:true,
                    RemoteLibrarySources:[{ServerId:friend, RemoteLibraryId:'w', RemoteLibraryName:'Saved'}] }]
            };
        },
        LocalLibraries: () => [{name:'Cinema', collectionType:'movies'}, {name:'Family', collectionType:'movies'}],
        GetRemoteLibraries: () => ({success:true, servers:[
            {serverId:'north', serverName:'North', libraries:[{id:'n',name:'Features',collectionType:'movies'}]},
            {serverId:friend, error:'private upstream details', libraries:[]}
        ]}),
        [route]: () => retry.response
    });
    q('#fedTabLibraries').click();
    await settle();
    assert.match(q('#fedPickerList').textContent, /West <img>.*Saved choices are kept/);
    assert.doesNotMatch(q('#fedPickerList').textContent, /private upstream details/);
    assert.equal(q('.fed-picker-repair img'), null);
    q('.fedPickLib').click();
    const button = q('[data-fed-action="picker-retry"]');
    button.click();
    button.click();
    assert.equal(button.getAttribute('aria-disabled'), 'true');
    assert.equal(calls.filter(c => c.route === route).length, 1);
    const destination = q('.fedPickDest');
    destination.value = 'Family';
    destination.dispatchEvent(new w.Event('change', {bubbles:true}));
    const filter = q('#fedPickerSearch');
    filter.value = 'Features';
    filter.dispatchEvent(new w.Event('input', {bubbles:true}));
    q('.fedPickDest').focus();
    retry.finish({success:true, servers:[{serverId:friend, serverName:'West', libraries:[
        {id:'w',name:'Saved',collectionType:'movies'}, {id:'bonus',name:'Extras',collectionType:'movies'}
    ]}]});
    await settle();
    assert.equal(q('.fed-picker-repair'), null);
    assert.equal(filter.value, 'Features');
    assert.equal(w.document.activeElement, q('.fedPickDest'));
    assert.equal(q('.fedPickDest').value, 'Family');
    assert.equal(q('.fedPickLib').checked, true);
    assert.equal(q('#fedPickerSummary').textContent, '2 of 3 selected · 1 shown');
    assert.equal(saved.length, 0);
    q('#fedBtnSave').click();
    await settle();
    const destinations = saved[0].flatMap(m => m.RemoteLibrarySources.map(s => [s.RemoteLibraryId, m.LocalLibraryName]));
    assert.deepEqual(Object.fromEntries(destinations), {n:'Family', w:'Cinema'});
    assert.equal(calls.filter(c => c.route === 'GetRemoteLibraries').length, 1);
});

test('a partial library reply keeps missing sources and a retry respects manual deselection', async t => {
    const saved = [];
    const local = {serverId:'north', serverName:'North', libraries:[{id:'seen',name:'Seen',collectionType:'movies'}]};
    const { q } = await page(t, () => snapshot, {
        Configuration: options => {
            if (options.method === 'POST') saved.push(JSON.parse(options.body).LibraryMappings);
            return {RemoteServers:[friendRow('north','North')], LibraryMappings:saved.at(-1) || [
                {AutoManaged:true, LocalLibraryName:'Archive', MediaType:'Movie', Enabled:false, AutoProvision:false,
                    RemoteLibrarySources:[{ServerId:'north', RemoteLibraryId:'missing', RemoteLibraryName:'Missing'}]},
                {AutoManaged:true, LocalLibraryName:'Movies', MediaType:'Movie',
                    RemoteLibrarySources:[{ServerId:'north', RemoteLibraryId:'seen', RemoteLibraryName:'Seen'}]}
            ]};
        },
        GetRemoteLibraries: () => ({success:true, servers:[local]}),
        'GetRemoteLibraries?serverId=north': () => ({success:true, servers:[local]})
    });
    q('#fedTabLibraries').click();
    await settle();
    assert.match(q('.fed-picker-repair').textContent, /saved library is missing/);
    q('.fedPickLib').click();
    q('[data-fed-action="picker-retry"]').click();
    await settle();
    assert.equal(q('.fedPickLib').checked, false);
    q('#fedBtnSave').click();
    await settle();
    assert.equal(saved[0].length, 1);
    assert.equal(saved[0][0].RemoteLibrarySources[0].RemoteLibraryId, 'missing');
    assert.equal(saved[0][0].Enabled, false);
    assert.equal(saved[0][0].AutoProvision, false);
});

test('discard aborts a library retry and ignores late success from the previous list', async t => {
    const retry = deferredReply();
    const { q, calls } = await page(t, () => snapshot, {
        Configuration: () => ({RemoteServers:[friendRow('a','A'), friendRow('b','B')]}),
        GetRemoteLibraries: () => ({success:true, servers:[
            {serverId:'a',serverName:'A',libraries:[{id:'first',name:'First',collectionType:'movies'}]}
        ]}),
        'GetRemoteLibraries?serverId=b': () => retry.response
    });
    q('#fedTabLibraries').click();
    await settle();
    q('.fedPickLib').click();
    q('[data-fed-action="picker-retry"]').click();
    q('#fedBtnDiscardLibraries').click();
    await settle();
    assert.equal(calls.find(c => c.route.endsWith('?serverId=b')).options.signal.aborted, true);
    retry.finish({success:true, servers:[{serverId:'b',libraries:[{id:'second',name:'Second',collectionType:'movies'}]}]});
    await settle();
    assert.doesNotMatch(q('#fedPickerList').textContent, /Second/);
    assert.equal(q('.fedPickLib').checked, false);
    assert.equal(q('#fedBtnSave').disabled, true);
    assert.ok(q('[data-fed-action="picker-retry"]'));
});

test('an initial library request failure can recover in place and a mismatched reply cannot replace other rows', async t => {
    let attempts = 0;
    const {q,calls} = await page(t, () => snapshot, {
        Configuration: () => ({RemoteServers:[friendRow('west','West')]}),
        GetRemoteLibraries: () => { throw new Error('private message'); },
        'GetRemoteLibraries?serverId=west': () => ({success:true, servers:[{
            serverId: ++attempts === 1 ? 'other' : 'west', libraries:[{id:'lib',name:'New library',collectionType:'movies'}]
        }]})
    });
    q('#fedTabLibraries').click();
    await settle();
    assert.doesNotMatch(q('#fedLibraryPicker').textContent, /private message/);
    q('[data-fed-action="picker-retry"]').click();
    await settle();
    assert.equal(q('.fedPickLib'), null);
    q('[data-fed-action="picker-retry"]').click();
    await settle();
    assert.equal(q('.fedPickLib').checked, false);
    assert.equal(q('.fed-picker-repair'), null);
    assert.ok(!calls.some(c => c.options.method === 'POST'));
});

test('poster summary shows only valid counts and opens the lookup switch without enabling it', async t => {
    const { q, w, calls } = await page(t, () => snapshot, {
        'Sync/Status': () => ({running:false, libraries:[], covers:[
            {library:'Movies <img>', total:17, matched:4, online:3, wide:1, missing:2},
            {library:'Series', total:6, matched:0, online:0, wide:2, missing:0},
            {library:'Invalid', total:1, matched:2, online:0, wide:0, missing:0}
        ]})
    });
    q('#fedTabLibraries').click();
    await settle();
    const panel = q('#fedCoverStatus');
    assert.equal(panel.hidden, false);
    assert.equal(q('#fedCoverHeading').textContent, 'Posters · 23 checked · 2 missing');
    panel.open = true;
    assert.match(q('#fedCoverRows').textContent, /Movies <img>.*4 matched.*3 from TMDb/);
    assert.doesNotMatch(panel.textContent, /Invalid/);
    assert.equal(panel.querySelector('img'), null);
    panel.querySelector('button').click();
    await settle();
    assert.equal(w.document.activeElement, q('#fedChkTmdbCovers'));
    assert.equal(q('#fedChkTmdbCovers').checked, false);
    assert.equal(calls.some(c => c.route === 'Configuration' && c.options.method === 'POST'), false);
});

test('the resolution preset saves one cap and height without collecting unrelated fields or library edits', async t => {
    const writes = [];
    const ui = await page(t, () => snapshot, {
        Configuration: () => ({
            RemoteServers:[{...friendRow('peer','Peer'), WanCapMode:2, WanMaxHeight:0, WanMaxBitrateMbps:33}],
            LibraryMappings:[{LocalLibraryName:'Movies', MediaType:'Movie', AutoManaged:false, RemoteLibrarySources:[]}]
        }),
        'Servers/peer': options => { writes.push(JSON.parse(options.body)); return {success:true}; }
    });
    const {q,w} = ui;
    q('#fedTabLibraries').click();
    const draft = q('.fedMapName');
    draft.value = 'Unconfirmed';
    draft.dispatchEvent(new w.Event('input', {bubbles:true}));
    q('#fedTabFriends').click();
    openConnection(q, 0);
    q('.fedSrvName').value = 'Unsubmitted name';
    const preset = q('[data-fed-action="use-upload-preset"]');
    for (const [upload, expected] of [[2,360], [3,480], [5,720], [10,1080], [44,2160], [16,1080]]) {
        enterUpload(ui, 0, String(upload));
        assert.equal(preset.textContent, 'Use ' + Math.floor(upload * .8) + ' Mbps + ' + expected + 'p');
    }
    assert.match(q('#fedBudgetResult0').textContent, /12 Mbps.*1080p/);
    assert.equal(q('#fedWanHeight0').value, '0');
    assert.equal(writes.length, 0);
    preset.click(); preset.click();
    await settle();
    assert.equal(writes.length, 1);
    assert.deepEqual([writes[0].WanCapMode,writes[0].WanMaxBitrateMbps,writes[0].WanMaxHeight], [1,12,1080]);
    assert.equal(writes[0].Name, 'Peer');
    assert.equal(writes[0].ShareAllLibraries, undefined);
    assert.equal(writes[0].RemoteUserAccessRules, undefined);
    assert.equal(q('.fedSrvName').value, 'Unsubmitted name');
    assert.equal(q('.fedMapName').value, 'Unconfirmed');
    assert.equal(q('#fedBtnSave').disabled, false);
    assert.equal(q('#fedWanHeight0').value, '1080');
    assert.match(q('.fed-budget-save').textContent, /Saved 12 Mbps and 1080p/);
    assert.ok(!ui.calls.some(c => c.options.method === 'POST'));
});

test('the resolution preset respects stricter saved and edited heights and cannot apply a stale offer', async t => {
    const writes = [];
    const ui = await page(t, () => snapshot, {
        Configuration: () => ({RemoteServers:[{...friendRow('peer','Peer'), WanMaxHeight:720}]}),
        'Servers/peer': options => { writes.push(JSON.parse(options.body)); return {success:true}; }
    });
    openConnection(ui.q, 0);
    const height = ui.q('#fedWanHeight0');
    const preset = ui.q('[data-fed-action="use-upload-preset"]');
    enterUpload(ui, 0, '16');
    assert.equal(preset.textContent, 'Use 12 Mbps + 720p');
    height.value = '0';
    enterUpload(ui, 0, '16');
    assert.equal(preset.textContent, 'Use 12 Mbps + 720p');
    height.value = '480';
    preset.click();
    assert.equal(preset.textContent, 'Use 12 Mbps + 480p');
    assert.equal(writes.length, 0);
    preset.click();
    await settle();
    assert.equal(writes.length, 1);
    assert.equal(writes[0].WanMaxHeight, 480);
    enterUpload(ui, 0, '0');
    assert.equal(preset.disabled, true);
});

test('a rejected resolution preset restores prior limits without retrying them in a queued edit', async t => {
    const gate = deferredReply(), writes = [];
    const ui = await page(t, () => snapshot, {
        Configuration: () => ({RemoteServers:[{...friendRow('peer','Peer'), WanCapMode:2, WanMaxBitrateMbps:33, WanMaxHeight:1440}]}),
        'Servers/peer': options => {
            writes.push(JSON.parse(options.body));
            return writes.length === 1 ? gate.response : {success:true};
        }
    });
    openConnection(ui.q, 0);
    enterUpload(ui, 0, '16');
    const preset = ui.q('[data-fed-action="use-upload-preset"]');
    preset.click();
    chooseServerField(ui, 0, 'Pri', '4');
    gate.finish({success:false});
    await settle(); await settle();
    const limits = body => [body.WanCapMode,body.WanMaxBitrateMbps,body.WanMaxHeight];
    assert.deepEqual(writes.map(limits), [[1,12,1080], [2,33,1440]]);
    assert.equal(writes[1].Priority, 4);
    assert.equal(ui.q('#fedWanHeight0').value, '1440');
    assert.equal(ui.q('#fedWanMode0').value, '2');
    assert.match(ui.q('.fed-budget-save').textContent, /Could not save/);
    preset.click();
    await settle();
    assert.deepEqual(limits(writes[2]), [1,12,1080]);
    assert.match(ui.q('.fed-budget-save').textContent, /Saved/);
});

test('only a recent matching link snapshot can prefill the preset, without a speed test or automatic save', async t => {
    const start = Date.now(), captured = new Date(start - 1000).toISOString();
    const speed = {source:'Link', stale:false, mbps:16, atUtc:new Date(start - 20000).toISOString()};
    const row = {reachability:'Online', stale:false, confirming:false, serverId:id, throughput:speed};
    let friends = [row];
    const ui = await page(t, () => ({capturedUtc:captured,friends}), {
        Configuration: () => ({RemoteServers:[friendRow(id,'Peer')]}),
        Availability: () => [{serverId:id, reachability:'Online'}]
    });
    const {q,w,calls} = ui;
    openConnection(q, 0);
    const fill = q('[data-fed-action="preview-link-rate"]');
    assert.equal(fill.hidden, false);
    assert.equal(q('#fedUpload0').value, '');
    const count = calls.length;
    fill.click();
    assert.equal(calls.length, count);
    assert.equal(q('#fedUpload0').value, '16');
    assert.match(q('#fedBudgetResult0').textContent, /server-to-server.*12 Mbps.*1080p/);
    for (const invalid of [
        {...row, stale:true}, {...row, confirming:true}, {...row, reachability:'Offline'}, {...row, serverId:'other'},
        {...row, throughput:{...speed, source:'Relay'}}, {...row, throughput:{...speed, stale:true}},
        {...row, throughput:{...speed, atUtc:new Date(start - 3600001).toISOString()}},
        {...row, throughput:{...speed, atUtc:new Date(start + 60000).toISOString()}}
    ]) {
        friends = [invalid];
        q('#fedHealthRefresh').click();
        await settle();
        assert.equal(fill.hidden, true);
        assert.equal(q('#fedUpload0').value, '');
    }
    friends = [row];
    q('#fedHealthRefresh').click();
    await settle();
    fill.click();
    w.Date.now = () => start + 310000;
    q('[data-fed-action="use-upload-preset"]').click();
    assert.equal(q('#fedUpload0').value, '');
    assert.equal(fill.hidden, true);
    assert.ok(!calls.some(c => c.options.method === 'PUT' || c.options.method === 'POST'));
});
