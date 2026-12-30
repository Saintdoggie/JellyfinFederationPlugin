'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { JSDOM } = require('jsdom');
const fs = require('node:fs');
const path = require('node:path');
const code = fs.readFileSync(path.join(__dirname, '../client/federation-badge.js'), 'utf8');

function pollingPage(t) {
    const dom = new JSDOM('<body></body>', {
        runScripts: 'outside-only', url: 'http://localhost/web/index.html#/movies', pretendToBeVisual: true
    });
    const w = dom.window;
    t.after(() => w.close());
    const polls = [], intervals = {}, pending = new Map();
    const timeout = w.setTimeout.bind(w), cancel = w.clearTimeout.bind(w);
    let viewer = 'one', hidden = false, serial = 0, changed;
    Object.defineProperty(w.document, 'hidden', { get: () => hidden });
    Object.defineProperty(w.document, 'visibilityState', { get: () => hidden ? 'hidden' : 'visible' });
    w.setTimeout = (fn, delay) => {
        if (delay !== 500 && delay !== 25000) return timeout(fn, delay);
        pending.set(--serial, { fn, delay });
        return serial;
    };
    w.clearTimeout = id => { if (!pending.delete(id)) cancel(id); };
    w.setInterval = fn => { intervals[fn.name] = fn; };
    w.requestAnimationFrame = fn => timeout(fn, 0);
    w.ApiClient = {
        accessToken: () => viewer,
        getCurrentUser: async () => ({ Policy: {} }),
        subscribe: (events, callback) => { if (events.includes('LibraryChanged')) changed = callback; }
    };
    w.fetch = async (url, options) => {
        if (!url.includes('/ClientCatalog')) return Response.json({ useJellyfinLayout: true });
        // Simulate a transport which can reply even after an abort.
        return new Promise(resolve => polls.push({ options, reply(status = 200) {
            resolve(new Response(status === 304 ? null : '{"items":{}}', { status }));
        } }));
    };
    w.eval(code);
    return {
        polls, intervals, changed: () => changed(),
        settle: () => new Promise(resolve => setImmediate(resolve)),
        visibility(value) {
            hidden = value;
            w.document.dispatchEvent(new w.Event('visibilitychange'));
        },
        login(value) { viewer = value; intervals.watchSession(); },
        fire(delay = 500) {
            const ready = [...pending].filter(([, job]) => job.delay === delay);
            for (const [key, job] of ready) if (pending.delete(key)) job.fn();
            return ready.length;
        }
    };
}

test('events arriving during a slow catalog poll produce just one later read', async t => {
    const h = pollingPage(t);
    h.changed(); h.changed();
    h.fire();
    assert.equal(h.polls.length, 1);
    h.polls[0].reply();
    await h.settle();
    h.changed();
    assert.equal(h.fire(), 1);
    assert.equal(h.polls.length, 2);
    h.polls[1].reply();
    await h.settle();
    assert.equal(h.fire(), 0);
});

test('hidden catalog events wait for visibility, including a tab hidden during debounce', async t => {
    const h = pollingPage(t);
    h.polls[0].reply();
    await h.settle();
    h.changed();
    h.visibility(true);
    h.fire();
    h.changed(); h.changed();
    h.intervals.refreshCatalogIfVisible();
    h.fire();
    assert.equal(h.polls.length, 1);
    h.visibility(false);
    assert.equal(h.fire(), 1);
    assert.equal(h.polls.length, 2);
    h.polls[1].reply();
    await h.settle();
    h.visibility(true); h.visibility(false);
    assert.equal(h.fire(), 0, 'no changes since the recent successful poll');
});

test('a queued change survives timeout, but old completions and login changes cannot replay it', async t => {
    const h = pollingPage(t);
    h.changed();
    h.fire();
    assert.equal(h.fire(25000), 1);
    assert.equal(h.polls[0].options.signal.aborted, true);
    assert.equal(h.fire(), 1);
    assert.equal(h.polls.length, 2);
    h.changed();
    h.login('two');
    assert.equal(h.polls.length, 3);
    h.polls[0].reply();
    h.polls[1].reply();
    h.polls[2].reply();
    await h.settle();
    assert.equal(h.fire(), 0);
    assert.equal(h.polls.length, 3);
});

test('periodic read consumes earlier changes and a failed read releases newer ones', async t => {
    const h = pollingPage(t);
    h.polls[0].reply();
    await h.settle();
    h.changed();
    h.intervals.refreshCatalogIfVisible();
    assert.equal(h.polls.length, 2);
    assert.equal(h.fire(), 0);
    h.changed();
    h.polls[1].reply(503);
    await h.settle();
    assert.equal(h.fire(), 1);
    assert.equal(h.polls.length, 3);
});

test('catalog poll revalidates only accepted maps, keeps cards on 304 and forgets validators across logins', async t => {
    const dom = new JSDOM('<div class="page libraryPage"><div class="itemsContainer"><div class="card" data-id="abc"></div></div></div>',
        { runScripts: 'outside-only', url: 'http://localhost/web/index.html#/movies', pretendToBeVisual: true });
    const w = dom.window;
    t.after(() => w.close());
    const first = 'W/"' + 'a'.repeat(32) + '"', second = 'W/"' + 'b'.repeat(32) + '"';
    const polls = [], timers = {};
    let viewer = 'one', reads = 0;
    let result = { status: 200, tag: first, data: { items: { abc: 'Cabin' }, hasFriends: true } };
    w.ApiClient = { accessToken: () => viewer, getCurrentUser: async () => ({ Policy: {} }) };
    w.setInterval = fn => { timers[fn.name] = fn; };
    w.requestAnimationFrame = fn => w.setTimeout(fn, 0);
    w.fetch = async (url, options) => {
        if (!url.includes('/ClientCatalog')) return { ok: true, json: async () => ({}) };
        polls.push(options);
        const { status, tag, data } = result;
        return { status, ok: status === 200, headers: new Headers({ ETag: tag }),
            json: async () => { reads++; return data; } };
    };
    // Drain the mock fetch promises before waiting for the scheduled frame.
    const settle = async () => {
        await new Promise(resolve => setImmediate(resolve));
        await new Promise(resolve => w.requestAnimationFrame(resolve));
        await new Promise(resolve => w.requestAnimationFrame(resolve));
    };
    w.eval(code);
    await settle();
    const tabs = () => [...w.document.querySelectorAll('.federation-origin-tab')].map(n => n.textContent);
    const requested = () => polls.at(-1).headers['If-None-Match'];
    assert.equal(requested(), undefined);
    assert.ok(tabs().includes('Cabin'));
    result = { status: 304, tag: first };
    await timers.refreshCatalogIfVisible();
    assert.equal(requested(), first);
    assert.equal(reads, 1);
    assert.ok(tabs().includes('Cabin'));
    result = { status: 200, tag: second, data: {} };
    await timers.refreshCatalogIfVisible();
    result.data = { items: { abc: 'Lake' } };
    await timers.refreshCatalogIfVisible();
    assert.equal(requested(), first, 'a malformed reply does not advance the validator');
    await settle();
    assert.ok(tabs().includes('Lake'));
    await timers.refreshCatalogIfVisible();
    assert.equal(requested(), second);
    viewer = 'two';
    timers.watchSession();
    await settle();
    assert.equal(requested(), undefined);
    assert.equal(polls.at(-1).cache, 'no-store');
    assert.doesNotMatch(JSON.stringify(w.localStorage), /a{32}|b{32}/);
});

test('compact catalog keeps labels, hidden IDs and the last good validator on malformed updates', async t => {
    const first = 'a'.repeat(32), second = 'b'.repeat(32), missing = 'c'.repeat(32);
    const dom = new JSDOM('<div class="page libraryPage"><div class="itemsContainer">'
        + [first, second, missing].map(id => '<div class="card" data-id="' + id + '"><div class="cardImageContainer"></div></div>').join('')
        + '</div></div>', {runScripts:'outside-only',url:'http://localhost/web/index.html#/movies',pretendToBeVisual:true});
    const w = dom.window;
    t.after(() => w.close());
    const timers = {}, calls = [];
    let data = {groups:[{label:'Cinema',ids:[first, second]}], unavailableIds:[missing], idCount:3, hasFriends:true};
    const initial = data;
    const firstTag = 'W/"' + first + '"';
    let tag = firstTag;
    w.setInterval = fn => { timers[fn.name] = fn; };
    w.requestAnimationFrame = fn => w.setTimeout(fn,0);
    w.ApiClient = {accessToken:() => 'one', getCurrentUser:async () => ({Policy:{}})};
    w.fetch = async (url, options) => {
        if (!url.includes('/ClientCatalog')) return Response.json({ showFederatedCloudBadges:true });
        calls.push({url, validator:options.headers['If-None-Match']});
        return Response.json(data, {headers:{ETag:tag}});
    };
    const settle = async () => {
        await new Promise(resolve => setImmediate(resolve));
        await new Promise(resolve => w.requestAnimationFrame(resolve));
        await new Promise(resolve => w.requestAnimationFrame(resolve));
    };
    w.eval(code);
    await settle();
    const card = id => w.document.querySelector('[data-id="' + id + '"]');
    const label = id => card(id).querySelector('.federation-badge-corner').title;
    assert.match(calls[0].url,/ClientCatalog\?compact=true/);
    assert.match(label(first),/Cinema/);
    assert.match(label(second),/Cinema/);
    assert.ok(card(missing).classList.contains('federation-origin-hidden'));
    tag = 'W/"' + second + '"';
    for (const bad of [
        {idCount:2}, {groups:null}, {groups:[{label:7,ids:[first,second]}]},
        {groups:[{label:'Lost',ids:[first,first]}]},
        {groups:[{label:'Lost',ids:[first,'bad-id']}]},
        {unavailableIds:[first]}, {unavailableIds:[missing,missing], idCount:4}
    ]) {
        data = {...initial, ...bad};
        await timers.refreshCatalogIfVisible();
        await settle();
        assert.equal(calls.at(-1).validator, firstTag);
        assert.match(label(first),/Cinema/);
        assert.ok(card(missing).classList.contains('federation-origin-hidden'));
    }
    data = {groups:[{label:'Cabin',ids:[first,second,missing]}], unavailableIds:[], idCount:3, hasFriends:true};
    await timers.refreshCatalogIfVisible();
    await settle();
    assert.equal(calls.at(-1).validator, firstTag);
    assert.match(label(first),/Cabin/);
    assert.ok(!card(missing).classList.contains('federation-origin-hidden'));
    await timers.refreshCatalogIfVisible();
    assert.equal(calls.at(-1).validator, tag);
});
