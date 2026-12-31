'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { JSDOM } = require('jsdom');

const html = fs.readFileSync(path.join(__dirname, '../admin/configPage.html'), 'utf8');
const settle = () => new Promise(resolve => setImmediate(resolve));

async function setup(t, reply) {
    const { window: w } = new JSDOM(html, { url: 'https://dashboard.invalid/base/web/index.html',
        runScripts: 'outside-only', pretendToBeVisual: true });
    t.after(() => { w.__federationDisposePage?.(); w.close(); });
    const calls = [];
    const timers = [];
    w.setInterval = fn => timers.push(fn);
    w.ApiClient = { getCurrentUserId: () => 'fixture', accessToken: () => 'fixture', serverAddress: () => 'https://dashboard.invalid/base/' };
    w.fetch = async (url, options) => {
        const route = url.split('/Plugins/Federation/')[1] || '';
        calls.push({ route, options });
        const result = await reply(route, options);
        return result instanceof Response ? result : Response.json(result ?? (route === 'Configuration' ? {} : []));
    };
    w.eval(w.document.querySelector('script').textContent);
    await settle();
    return { w, q: selector => w.document.querySelector(selector), calls, timers };
}

test('check address is explicit, sends no sharing choices and discards obsolete results', async t => {
    const first = Promise.withResolvers();
    let checks = 0;
    const { w, q, calls } = await setup(t, route => {
        if (route === 'Friends/Check') return ++checks === 1 ? first.promise : {
            Message: 'Ask the other admin to approve.', Checks: [{ Label:'Approval', Status:'Pending', Detail:'<img src=x>' }]
        };
    });
    q('#fedNewFriendOpen').click();
    const url = q('#fedFriendUrl'), check = q('#fedFriendCheck'), report = q('#fedFriendReport');
    check.click();
    assert.equal(checks, 0);
    url.value = 'https://first.invalid';
    check.click();
    check.click();
    assert.equal(checks, 1);
    url.value = ' https://second.invalid/media ';
    url.dispatchEvent(new w.Event('input', { bubbles: true }));
    assert.equal(report.textContent, '');
    check.click();
    await settle();
    first.resolve({ message: 'stale', checks: [] });
    await settle();
    assert.match(report.textContent, /other admin.*Approval.*Pending.*<img/);
    assert.equal(report.querySelector('img'), null);
    const requests = calls.filter(c => c.route === 'Friends/Check');
    assert.equal(requests[0].options.signal.aborted, true);
    assert.equal(requests[1].options.method, 'POST');
    assert.deepEqual(JSON.parse(requests[1].options.body), { Url: 'https://second.invalid/media' });
    assert.equal(calls.some(c => c.route === 'Friends/Send'), false);
});

test('an accepted invitation takes the admin to library choices without saving', async t => {
    let accepted = false;
    const { w, q, calls, timers } = await setup(t, route => {
        if (route === 'Configuration') return { RemoteServers: accepted ? [{ Id:'north', Kind:0, Enabled:true, Name:'North' }] : [] };
        if (route === 'Friends') return { incoming:[], outgoing:accepted ? [] : [{ Id:'invitation', RemoteServerName:'North' }], connectedIds:accepted ? ['north'] : [] };
        if (route === 'GetRemoteLibraries') return { success:true, servers:[{ serverId:'north', libraries:[{ name:'Shows', id:'shows', collectionType:'tvshows' }] }] };
    });
    accepted = true;
    const now = Date.now() + 20000;
    w.Date.now = () => now;
    timers.find(fn => fn.toString().includes('loadFriendRequests(true)'))();
    await settle();
    await settle();
    assert.equal(q('#fedTabLibraries').getAttribute('aria-selected'), 'true');
    assert.match(q('#fedOnboardRoot').textContent, /Shows/);
    assert.equal(calls.some(c => c.route === 'Configuration' && c.options.method === 'POST'), false);
});

test('starter pages use only saved TV mappings and prioritize one exact series on demand', async t => {
    const source = { ServerId:'north', RemoteLibraryId:'tv/1', RemoteLibraryName:'Catalog' };
    const { q, calls } = await setup(t, route => {
        if (route === 'Configuration') return { RemoteServers:[{ Id:'north', Kind:0, Enabled:true, Name:'North' }],
            LibraryMappings:['Movie','Series'].map(MediaType => ({ LocalLibraryName:'Family & TV', MediaType, RemoteLibrarySources:[source], AutoManaged:true })) };
        if (route.startsWith('Starter/Series?')) {
            const offset = new URLSearchParams(route.split('?')[1]).get('startIndex');
            return { items:[{ name:'<b>Show</b>', year:2021, id:'show-' + offset }], hasMore:offset === '0' };
        }
        if (route === 'Starter/Prioritize') return { success:true, message:'Queued.' };
    });
    q('#fedTabLibraries').click();
    await settle();
    assert.equal(q('#fedStarter').hidden, false);
    assert.equal(q('#fedStarterSource').options.length, 1);
    assert.equal(calls.some(c => c.route.startsWith('Starter/')), false);
    q('[data-fed-action="starter-list"]').click();
    await settle();
    assert.equal(q('#fedStarterShow').options[0].textContent, '<b>Show</b> (2021)');
    assert.equal(q('[data-fed-action="starter-back"]').disabled, true);
    q('[data-fed-action="starter-next"]').click();
    await settle();
    assert.equal(q('[data-fed-action="starter-next"]').disabled, true);
    const request = q('[data-fed-action="starter-prioritize"]');
    request.click();
    request.click();
    await settle();
    const submitted = calls.filter(c => c.route === 'Starter/Prioritize');
    assert.equal(submitted.length, 1);
    assert.deepEqual(JSON.parse(submitted[0].options.body), {
        serverId:'north', remoteLibraryId:'tv/1', localLibraryName:'Family & TV', seriesId:'show-25'
    });
    assert.equal(q('#fedStarterStatus').textContent, 'Queued.');
    assert.equal(q('#fedBtnSave').disabled, true);
});

test('leaving the dashboard cancels a series page and rebuilds saved choices on return', async t => {
    const first = Promise.withResolvers();
    const { w, q, calls } = await setup(t, route => {
        if (route === 'Configuration') return {
            RemoteServers: [{ Id: 'north', Kind: 0, Enabled: true, Name: 'North' }],
            LibraryMappings: [{ LocalLibraryName: 'TV', MediaType: 'Series', AutoManaged: true,
                RemoteLibrarySources: [{ ServerId: 'north', RemoteLibraryId: 'shows', RemoteLibraryName: 'Shows' }] }]
        };
        if (route.startsWith('Starter/Series?')) return first.promise;
    });
    const page = q('#federationConfigPage');
    q('#fedTabLibraries').click();
    q('[data-fed-action="starter-list"]').click();
    page.dispatchEvent(new w.Event('pagehide', { bubbles: true }));
    assert.equal(calls.find(c => c.route.startsWith('Starter/Series?')).options.signal.aborted, true);
    assert.equal(q('#fedStarterSource').options.length, 0);
    assert.equal(q('#fedStarter').hidden, true);
    page.dispatchEvent(new w.Event('pageshow', { bubbles: true }));
    await settle();
    first.resolve({ items: [{ id: 'old', name: 'Stale response' }], hasMore: false });
    await settle();
    assert.equal(q('#fedStarter').hidden, false);
    assert.equal(q('#fedStarterSource').options.length, 1);
    assert.equal(q('#fedStarterShow').options.length, 0);
    assert.equal(q('[data-fed-action="starter-list"]').disabled, false);
});

test('an empty series page cannot prioritize an old selection and allows paging back', async t => {
    const { q, calls } = await setup(t, route => {
        if (route === 'Configuration') return {
            RemoteServers: [{ Id: 'north', Kind: 0, Enabled: true, Name: 'North' }],
            LibraryMappings: [{ LocalLibraryName: 'TV', MediaType: 'Series', AutoManaged: true,
                RemoteLibrarySources: [{ ServerId: 'north', RemoteLibraryId: 'shows', RemoteLibraryName: 'Shows' }] }]
        };
        if (route.startsWith('Starter/Series?')) return route.endsWith('startIndex=0')
            ? { items:[{ id:'one', name:'Series' }], hasMore:true } : { items:[], hasMore:false };
    });
    q('[data-fed-action="starter-list"]').click();
    await settle();
    q('[data-fed-action="starter-next"]').click();
    await settle();
    const prioritize = q('[data-fed-action="starter-prioritize"]');
    assert.equal(q('#fedStarterShow').options.length, 0);
    assert.equal(prioritize.disabled, true);
    prioritize.click();
    assert.equal(calls.some(c => c.route === 'Starter/Prioritize'), false);
    q('[data-fed-action="starter-back"]').click();
    await settle();
    assert.equal(q('#fedStarterShow').value, 'one');
    assert.equal(prioritize.disabled, false);
});

test('Enter checks an address once without sending an invitation or submitting library settings', async t => {
    const { w, q, calls } = await setup(t, route => route === 'Friends/Check'
        ? {checks:[], message:'Ready for review'} : null);
    q('#fedNewFriendOpen').click();
    const url = q('#fedFriendUrl');
    url.value = 'https://friend.invalid/base';
    url.dispatchEvent(new w.KeyboardEvent('keydown', {key:'Enter', isComposing:true, bubbles:true}));
    assert.equal(calls.filter(c => c.route === 'Friends/Check').length, 0);
    const key = new w.KeyboardEvent('keydown', {key:'Enter', cancelable:true, bubbles:true});
    url.dispatchEvent(key);
    await settle();
    assert.equal(key.defaultPrevented, true);
    assert.deepEqual(calls.filter(c => c.options.method === 'POST').map(c => c.route), ['Friends/Check']);
    assert.match(q('#fedFriendReport').textContent, /Ready for review/);
});

test('a failed or malformed starter list retires the old selection and a clean retry restores it', async t => {
    let reads = 0;
    const { q, calls } = await setup(t, route => {
        if (route === 'Configuration') return {
            RemoteServers:[{Id:'peer', Name:'North', Kind:0, Enabled:true}],
            LibraryMappings:[{LocalLibraryName:'Series', MediaType:'Series', RemoteLibrarySources:[
                {ServerId:'peer', RemoteLibraryName:'Recent', RemoteLibraryId:'tv'}
            ]}]
        };
        if (route.startsWith('Starter/Series?')) {
            reads++;
            if (reads === 2) return new Response('private failure', {status:503});
            if (reads === 3) return { items:[{name:'No ID'}] };
            return { items:[{id:'series-' + reads, name:'Séries — 特集'}], hasMore:true };
        }
        if (route === 'Starter/Prioritize') return {success:true, message:'Queued'};
    });
    const list = q('[data-fed-action="starter-list"]');
    const choose = q('[data-fed-action="starter-prioritize"]');
    list.click();
    await settle();
    assert.equal(q('#fedStarterShow').options[0].textContent, 'Séries — 特集');
    for (const action of [q('[data-fed-action="starter-next"]'), list]) {
        action.click();
        await settle();
        assert.equal(q('#fedStarterShow').value, '');
        assert.equal(choose.disabled, true);
        assert.match(q('#fedStarterStatus').textContent, /try again/);
        assert.doesNotMatch(q('#fedStarterStatus').textContent, /private failure/);
        choose.click();
    }
    list.click();
    await settle();
    choose.click();
    await settle();
    const posted = calls.filter(c => c.route === 'Starter/Prioritize');
    assert.equal(posted.length, 1);
    assert.equal(JSON.parse(posted[0].options.body).seriesId, 'series-4');
});
