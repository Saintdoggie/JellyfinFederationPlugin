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

async function page(t, reply) {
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
