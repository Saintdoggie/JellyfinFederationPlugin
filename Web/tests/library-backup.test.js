const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { JSDOM } = require('jsdom');
const html = fs.readFileSync(path.resolve(__dirname, '../admin/configPage.html'), 'utf8');
const tick = () => new Promise(resolve => setImmediate(resolve));

function setup() {
    const dom = new JSDOM(html, { runScripts: 'outside-only' });
    const w = dom.window;
    const page = w.document.querySelector('#federationConfigPage');
    const script = html.split('/* Library backup:start */')[1];
    assert.ok(script, 'actual embedded backup block');
    w.eval(script.split('/* Library backup:end */')[0]);
    const calls = [];
    const peer = { Handle: 'pair', Name: '<img src=x>', Revision: 'r1', Status: 'off', CanGrant: true, CanPull: true,
        Options: { AllowBackup: false, Pull: false, Selections: [], StartUtc: 1, EndUtc: 6, QuotaGiB: 5, ReserveGiB: 2, KiBPerSecond: 256 },
        Libraries: [{ Id: 'lib', Name: 'Films' }] };
    w.fedFetch = async (url, options) => {
        const body = options && options.body ? JSON.parse(options.body) : null;
        calls.push({ url, body });
        if (url.endsWith('/Preview')) return { rows: [{ title: 'film', label: '<b>Test</b>', mapping: 'Films', size: 4096, status: 'eligible' }], planned: 4096, used: 0 };
        if (body) return { revision: 'r2' };
        return { Peers: [peer] };
    };
    w.readJson = async r => r;
    w.backupInit(page);
    const q = id => page.querySelector('#fedBackup' + id);
    const change = el => el.dispatchEvent(new w.Event('change', { bubbles: true }));
    async function open() {
        q('Panel').open = true;
        await new Promise(resolve => setTimeout(resolve, 15));
        q('Peer').value = 'pair'; change(q('Peer')); await tick();
    }
    return { w, q, page, change, open, calls, peer };
}

test('Downloads backup picks and preview do not authorize a transfer until explicit save', async t => {
    const { w, q, page, open, calls } = setup();
    t.after(() => w.close());
    assert.ok(page.querySelector('#fedPanelBrowse #fedBackupPanel'));
    assert.equal(calls.length, 0);
    await open();
    assert.equal(q('AllowBackup').checked, false);
    assert.equal(q('Pull').checked, false);
    assert.equal(q('Panel').querySelector('img'), null);
    q('Libraries').querySelector('input').click();
    q('Titles').click(); await tick();
    assert.equal(q('Rows').querySelector('b'), null);
    assert.match(q('Rows').textContent, /<b>Test<.b>/);
    q('Rows').querySelector('input').click();
    q('Pull').click();
    q('Preview').click(); await tick();
    assert.equal(calls.filter(c => c.body && !c.url.endsWith('/Preview')).length, 0);
    assert.equal(calls.at(-1).body.Choices, false);
    q('Save').click(); await tick();
    const saved = calls.find(c => c.url.endsWith('/Backup') && c.body).body;
    assert.deepEqual(saved.Options.Selections.sort(), ['film', 'lib']);
    assert.equal(saved.Options.AllowBackup, false);
    assert.equal(saved.Options.Pull, true);
    assert.equal(saved.Options.KiBPerSecond, 256);
    assert.equal(saved.Revision, 'r1');
    assert.equal(saved.Handle, 'pair');
    assert.equal(saved.UserId, undefined);
    w.backupDispose();
    assert.equal(q('Panel').open, false);
    assert.equal(q('Rows').children.length, 0);
});

test('denied controls cannot opt in and stale results are discarded after view teardown', async t => {
    const { w, q, open, peer } = setup();
    t.after(() => w.close());
    peer.CanGrant = false;
    await open();
    assert.equal(q('AllowBackup').disabled, true);
    let reply;
    w.fedFetch = () => new Promise(resolve => { reply = resolve; });
    q('Titles').click();
    w.backupDispose();
    reply({ Rows: [{ Label: 'do not render', Title: 'item' }] });
    await tick();
    assert.doesNotMatch(q('Panel').textContent, /do not render/);
});
