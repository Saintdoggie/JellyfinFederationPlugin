'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { JSDOM } = require('jsdom');
const fs = require('node:fs');
const path = require('node:path');
const code = fs.readFileSync(path.join(__dirname, '../client/federation-badge.js'), 'utf8');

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
