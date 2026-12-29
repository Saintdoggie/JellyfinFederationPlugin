'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { JSDOM } = require('jsdom');
const fs = require('node:fs');
const path = require('node:path');
const source = fs.readFileSync(path.join(__dirname, '../client/federation-badge.js'), 'utf8');

async function grid(t, count) {
    const dom = new JSDOM('<div class="page libraryPage"><div class="itemsContainer"></div></div><div id="clock"></div>',
        { runScripts: 'outside-only', url: 'http://local.test/web/index.html#/movies', pretendToBeVisual: true });
    const w = dom.window, doc = w.document;
    t.after(() => w.close());
    const list = doc.querySelector('.itemsContainer');
    list.innerHTML = Array.from({ length: count }, (_, i) => '<div class="card" data-id="local' + i + '"></div>').join('');
    const frames = [], timers = {};
    let viewer = 'one', token = 'first';
    w.requestAnimationFrame = fn => frames.push(fn);
    w.setInterval = fn => { timers[fn.name] = fn; };
    w.ApiClient = { accessToken: () => token, getCurrentUserId: () => viewer, getCurrentUser: async () => ({ Policy: {} }) };
    w.fetch = async url => ({ ok:true, json:async () => url.includes('ClientCatalog')
        ? { items:{ a: 'Lake', b: 'Cabin' }, unavailableIds:['down'], hasFriends:true } : { showFederatedCloudBadges:true } });
    const stats = { sweeps:0, reads:0, frames:0 };
    const select = doc.querySelectorAll.bind(doc);
    doc.querySelectorAll = selector => {
        if (/\.card\[|\.listItem\[|^\.itemsContainer$/.test(selector)) stats.sweeps++;
        return select(selector);
    };
    const attr = w.Element.prototype.getAttribute;
    w.Element.prototype.getAttribute = function (name) {
        if (name === 'data-id' && this.classList.contains('card')) stats.reads++;
        return attr.call(this, name);
    };
    async function flush() {
        for (let turn = 0; turn < 12; turn++) {
            await new Promise(resolve => setImmediate(resolve));
            if (!frames.length) return;
            stats.frames += frames.length;
            frames.splice(0).forEach(fn => fn());
        }
        assert.fail('The script kept scheduling itself after the page settled');
    }
    w.eval(source);
    await flush();
    assert.ok(stats.reads >= count, 'the test observes actual card visits');
    function reset() { stats.reads = stats.sweeps = stats.frames = 0; }
    reset();
    return { w, doc, list, flush, timers, stats, reset, switchViewer() { viewer = 'two'; token = 'second'; } };
}

test('5,000 posters stay untouched during 100 unrelated DOM changes and 20 idle timer ticks', async t => {
    const { doc, flush, timers, stats } = await grid(t, 5000);
    const clock = doc.getElementById('clock');
    const start = doc.defaultView.Date.now();
    for (let i = 0; i < 100; i++) {
        doc.defaultView.Date.now = () => start + i * 300;
        clock.textContent = String(i);
        clock.classList.toggle('odd');
        if (i % 5 === 0) timers.scheduleScan();
        await flush();
    }
    assert.deepEqual(stats, { sweeps:0, reads:0, frames:0 });
});

test('incremental scan only visits the appended cards and clears recycled badges, labels and offline state', async t => {
    const { doc, list, flush, stats, reset } = await grid(t, 300);
    const wrapper = doc.createElement('div');
    wrapper.innerHTML = '<div class="card" data-id="a"></div><div class="listItem" data-id="b"></div>';
    list.appendChild(wrapper);
    await flush();
    const card = wrapper.firstElementChild;
    assert.equal(wrapper.querySelectorAll('.federation-badge-corner').length, 2);
    assert.equal(stats.sweeps, 0);
    assert.equal(stats.reads, 1);
    reset();
    card.innerHTML = '<div class="cardImageContainer"></div>';
    await flush();
    assert.match(card.querySelector('.cardImageContainer .federation-badge-corner').title, /Lake/);
    card.querySelector('.cardImageContainer').replaceChildren();
    await flush();
    assert.match(card.querySelector('.federation-badge-corner').title, /Lake/);
    card.dataset.id = 'b';
    await flush();
    assert.match(card.querySelector('.federation-badge-corner').title, /Cabin/);
    card.dataset.id = 'down';
    await flush();
    assert.equal(card.querySelector('.federation-badge-corner'), null);
    assert.equal(card.classList.contains('federation-origin-hidden'), true);
    card.dataset.id = 'local';
    await flush();
    assert.equal(card.classList.contains('federation-origin-hidden'), false);
    assert.equal(stats.sweeps, 0);
    assert.ok(stats.reads >= 5 && stats.reads <= 8, 'only the changed card and its repainted artwork need attention');
});

test('hidden changes are reconciled on return, and pushState, source tabs and new viewers still update the grid', async t => {
    const { w, doc, list, flush, timers, stats, switchViewer, reset } = await grid(t, 24);
    const card = list.firstElementChild;
    let state = 'hidden';
    Object.defineProperty(doc, 'visibilityState', { configurable:true, get:() => state });
    card.dataset.id = 'a';
    timers.scheduleScan();
    await flush();
    assert.deepEqual(stats, { sweeps:0, reads:0, frames:0 });
    state = 'visible';
    doc.dispatchEvent(new w.Event('visibilitychange'));
    await flush();
    assert.match(card.querySelector('.federation-badge-corner').title, /Lake/);
    list.notifyRefreshNeeded = () => {};
    doc.querySelector('[data-origin="local"]').click();
    await flush();
    assert.equal(card.classList.contains('federation-origin-hidden'), true);
    w.history.pushState(null, '', '#/details?id=abc');
    timers.scheduleScan();
    await flush();
    assert.equal(card.classList.contains('federation-origin-hidden'), false);
    reset();
    switchViewer();
    timers.watchSession();
    await flush();
    assert.equal(w.sessionStorage.getItem('federation-origin-filter'), 'all');
    assert.equal(card.querySelectorAll('.federation-badge-corner').length, 1);
    assert.ok(stats.reads >= 24);
});
