"use strict";

const assert = require('node:assert/strict');
const test = require('node:test');
const fs = require('node:fs');
const path = require('node:path');
const { JSDOM } = require('jsdom');
const source = file => fs.readFileSync(path.join(__dirname, '..', file), 'utf8');
const badge = source('client/federation-badge.js');
const html = source('admin/configPage.html');
const route = 'a'.repeat(32);
const item = 'b'.repeat(32);
const key = 'c'.repeat(32);
const base = '/Plugins/Federation/MovieRequests';
const settle = () => new Promise(resolve => setTimeout(resolve, 16));

async function viewer(t, answer) {
    const dom = new JSDOM('<div class="headerRight"><button class="headerSearchButton"></button></div><div class="page searchPage"></div>',
        { runScripts: 'outside-only', url: 'https://local.invalid/web/index.html#!/search.html' });
    const w = dom.window;
    t.after(() => w.close());
    let user = 'first';
    const calls = [];
    const ticks = [];
    w.ApiClient = { accessToken: () => user, getCurrentUserId: () => user, getCurrentUser: async () => ({ Policy: {} }) };
    w.setInterval = fn => ticks.push(fn);
    w.requestAnimationFrame = fn => w.setTimeout(fn, 0);
    w.fetch = async (url, options) => {
        const uri = new URL(url).pathname;
        if (!uri.startsWith(base)) return { ok: true, json: async () => ({}) };
        assert.ok(options.headers.Authorization);
        const call = { path: uri.slice(base.length), data: options.body && JSON.parse(options.body), user };
        calls.push(call);
        const result = await answer(call);
        return { ok: true, json: async () => result };
    };
    w.eval(badge);
    const $ = selector => w.document.querySelector(selector);
    // A loaded runner may need more than one frame to mount the header.
    const deadline = Date.now() + 2000;
    while (!$('#fedMovieRequestsButton') && Date.now() < deadline) await settle();
    assert.ok($('#fedMovieRequestsButton'), 'Movie request button did not mount');
    await settle();
    return { $, calls, change: async () => { user = 'second'; ticks.forEach(f => f()); await settle(); } };
}

async function search($) {
    $('#fedMovieRequestsButton').click();
    $('#fedMovieRequestsTitle').value = 'Paper Sky';
    $('#fedMovieRequestsYear').value = '2024';
    $('#fedMovieRequestsSearch').click();
    await settle();
}

test('search before submit; only an explicit choice sends to one owner', async t => {
    let sent = false;
    const { $, calls } = await viewer(t, ({ path }) => {
        if (path === '/Search') return { Routes: [route] };
        if (path === '/Submit') sent = true;
        return sent ? [{ id: key, film: { title: 'Paper Sky', year: 2024 }, state: 'Pending' }] : [];
    });
    await search($);
    assert.deepEqual(calls.find(c => c.path === '/Search').data, { Title: 'Paper Sky', Year: 2024 });
    assert.equal(sent, false);
    const send = $('#fedMovieRequestsResult button');
    send.click(); send.click();
    await settle();
    assert.deepEqual(calls.filter(c => c.path === '/Submit').map(c => c.data), [{ Route: route, Film: { Title: 'Paper Sky', Year: 2024 } }]);
    assert.match($('#fedMovieRequestsList').textContent, /Paper Sky.*Pending/);
});

test('a catalog hit links only to Jellyfin and never offers to send', async t => {
    const { $ } = await viewer(t, ({ path }) => path === '/Search' ? { itemId: item, routes: [route] } : []);
    await search($);
    assert.equal($('#fedMovieRequestsResult button'), null);
    assert.equal($('#fedMovieRequestsResult a').getAttribute('href'), '#/details?id=' + item);
});

test('only verified availability notifies, supports dismissal and clears when viewers switch', async t => {
    let dismissed = false;
    const { $, change } = await viewer(t, ({ path, user }) => {
        if (path === '/' + key + '/Seen') dismissed = true;
        return dismissed || user !== 'first' ? [] : [
            { Id: key, Film: { Title: '<img src=x>', Year: 2024 }, State: 'Available', Unread: true, ItemId: item },
            { Id: route, Film: { Title: 'Private', Year: 2025 }, State: 'Approved', ItemId: 'https://remote.invalid' }
        ];
    });
    assert.match($('#fedMovieRequestsButton').textContent, /1/);
    assert.match($('#fedMovieRequestsNotice').textContent, /requested movie is available/);
    assert.doesNotMatch($('#fedMovieRequestsNotice').textContent, /Private|img/);
    $('#fedMovieRequestsButton').click();
    await settle();
    assert.equal($('#fedMovieRequestsList img'), null);
    assert.equal($('#fedMovieRequestsList a').getAttribute('href'), '#/details?id=' + item);
    assert.doesNotMatch($('#fedMovieRequestsList').innerHTML, /remote.invalid/);
    $('#fedMovieRequestsList button').click();
    await settle();
    assert.equal(dismissed, true);
    assert.equal($('#fedMovieRequestsNotice'), null);
    await change();
    assert.equal($('#fedMovieRequestsDialog'), null);
    assert.doesNotMatch($('body').textContent, /Private/);
});

test('a delayed response cannot populate the next viewer’s inbox', async t => {
    let release;
    const hold = new Promise(resolve => { release = resolve; });
    const { $, change } = await viewer(t, ({ user }) => user === 'first' ? hold : []);
    await change();
    $('#fedMovieRequestsButton').click();
    release([{ Id: key, Film: { Title: 'Old viewer', Year: 2020 }, State: 'Available', ItemId: item, Unread: true }]);
    await settle();
    assert.doesNotMatch($('body').textContent, /Old viewer/);
});

async function openAdmin(t, fedFetch) {
    const dom = new JSDOM(html, { runScripts: 'outside-only' });
    const w = dom.window;
    t.after(() => w.close());
    const page = w.document.getElementById('federationConfigPage');
    const section = page.querySelector('#fedPanelFriends #fedMovieRequestsAdmin');
    assert.ok(section);
    const script = html.split('/* movie-requests:start */')[1].split('/* movie-requests:end */')[0];
    w.Function('page', 'activePage', 'fedFetch', 'currentConfig', 'getToken', script + ';initMovieRequests(page);initMovieRequests(page);')(
        page, page, fedFetch, { RemoteServers: [{ Id: 'a', Name: 'https://private.invalid' }] }, () => 'admin');
    section.open = true;
    await settle();
    return section;
}

test('a second admin tab must refresh after conflict and never replays the edit', async t => {
    let row = { ServerId: 'a', Send: true, Receive: true, Revision: 'original' };
    const posts = [];
    const fedFetch = async (url, options = {}) => {
        if (url === base + '/Admin') return { ok: true, json: async () => ({ Friends: [{ ...row }] }) };
        const body = JSON.parse(options.body);
        posts.push(body);
        if (body.ExpectedRevision !== row.Revision) return { ok: false, status: 409 };
        row = { ...row, Send: body.Send, Receive: body.Receive, Revision: 'new-' + posts.length };
        return { ok: true, status: 204 };
    };
    const first = await openAdmin(t, fedFetch);
    const second = await openAdmin(t, fedFetch);
    const apply = async (tab, index) => {
        tab.querySelectorAll('input[type=checkbox]')[index].click();
        tab.querySelector('#fedMovieRequestsPolicies button').click();
        await settle();
    };
    await apply(first, 1);
    await apply(second, 0);
    assert.deepEqual(posts.map(p => p.ExpectedRevision), ['original', 'original']);
    assert.match(second.querySelector('#fedMovieRequestsStatus').textContent, /changed.*refresh/i);
    assert.equal(second.querySelector('#fedMovieRequestsPolicies button'), null);
    second.querySelector('#fedMovieRequestsReload').click();
    await settle();
    assert.deepEqual(Array.from(second.querySelectorAll('input'), input => input.checked), [true, false]);
    await apply(second, 0);
    assert.deepEqual(posts[2], { ServerId: 'a', Send: false, Receive: false, ExpectedRevision: 'new-1' });
});

test('an unversioned admin response cannot submit an unconditional policy edit', async t => {
    const calls = [];
    const section = await openAdmin(t, async url => {
        calls.push(url);
        return { ok: true, json: async () => ({ Friends: [{ ServerId: 'a', Send: true, Receive: true }] }) };
    });
    section.querySelector('#fedMovieRequestsPolicies button')?.click();
    await settle();
    assert.deepEqual(calls, [base + '/Admin']);
    assert.match(section.querySelector('#fedMovieRequestsPolicies').textContent, /refresh/i);
});

test('Friends inbox uses scoped admin controls and never treats a title as markup', async t => {
    const calls = [];
    const fedFetch = async (url, options = {}) => {
        calls.push([url, options.body && JSON.parse(options.body)]);
        return { ok: true, json: async () => ({ friends: [{ serverId: 'a', send: false, receive: false, ownerCode: '1a2b3c', revision: 'opened' }],
            Inbox: [{ Id: key, Film: { Title: '<img src=x>', Year: 2022 }, ServerId: 'a', State: 'Pending' }] }) };
    };
    const section = await openAdmin(t, fedFetch);
    assert.equal(calls.length, 1);
    assert.equal(section.querySelector('img'), null);
    assert.doesNotMatch(section.textContent, /private.invalid/);
    assert.match(section.textContent, /owner 1a2b3c/);
    section.querySelector('input[type=checkbox]').click();
    const click = text => Array.from(section.querySelectorAll('button')).find(b => b.textContent === text).click();
    click('Apply'); await settle();
    assert.deepEqual(calls[1], [base + '/Policy', { ServerId: 'a', Send: true, Receive: false, ExpectedRevision: 'opened' }]);
    click('Accept'); await settle();
    assert.deepEqual(calls[3], [base + '/Decide', { Id: key, Accept: true }]);
    click('Deny'); await settle();
    assert.deepEqual(calls[5], [base + '/Decide', { Id: key, Accept: false }]);
    section.open = false; await settle();
    assert.doesNotMatch(section.textContent, /img src/);
});
