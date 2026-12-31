const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { JSDOM } = require('jsdom');

const html = fs.readFileSync(path.resolve(__dirname, '../admin/configPage.html'), 'utf8');
const tick = () => new Promise(resolve => setImmediate(resolve));

function setup(t) {
    const panel = html.match(/<details id="fedImportPreview"[\s\S]*?<\/details>/);
    const script = html.match(/\/\* Import preview:start \*\/([\s\S]*?)\/\* Import preview:end \*\//);
    assert.ok(panel && script, 'embedded import UI');
    const { window: w } = new JSDOM(panel[0], { runScripts: 'outside-only' });
    t.after(() => w.close());
    const page = w.document.body;
    const q = suffix => page.querySelector('#fedImport' + suffix);
    w.currentConfig = { LibraryMappings: [
        { LocalLibraryName: 'Disabled', Enabled: false, RemoteLibrarySources: [{}] },
        { LocalLibraryName: 'Empty', RemoteLibrarySources: [] },
        { LocalLibraryName: '<img src=x>', RemoteLibrarySources: [{ ServerId: 'a' }] },
        { LocalLibraryName: 'Shows', RemoteLibrarySources: [{ ServerId: 'b' }] }
    ] };
    w.dashboardActive = () => true;
    w.readJson = response => response;
    w.eval(script[1]);
    w.initImportPreview(page);
    page.refreshImportPreview();
    q('Preview').open = true;
    function select(name) {
        q('Destination').value = name;
        q('Destination').dispatchEvent(new w.Event('change', { bubbles: true }));
    }
    return { page, q, select, w };
}

test('import preview sends only the explicitly requested saved library and renders samples as text', async t => {
    const { page, q, w } = setup(t);
    const before = JSON.stringify(w.currentConfig);
    const calls = [];
    w.fedFetch = async (url, options) => {
        calls.push([url, options.method, JSON.parse(options.body)]);
        return { complete: false, message: 'Friend offline.', added: { count: 3, samples: ['<img src=y>'] },
            Conflicts: { Count: 1, Samples: ['Long cut'] } };
    };
    assert.deepEqual(Array.from(q('Destination').options, opt => opt.value), ['<img src=x>', 'Shows']);
    assert.equal(q('Check').type, 'button');
    assert.equal(calls.length, 0);
    q('Check').click();
    await tick();
    assert.deepEqual(calls, [['/Plugins/Federation/ImportPreview', 'POST', { LocalLibraryName: '<img src=x>' }]]);
    assert.match(q('Summary').textContent, /Incomplete preview.*Friend offline/);
    assert.match(q('Breakdown').textContent, /New titles.*3.*<img src=y>/);
    assert.match(q('Breakdown').textContent, /Separate versions.*Long cut/);
    assert.equal(page.querySelector('img'), null);
    assert.equal(JSON.stringify(w.currentConfig), before);
});

test('switching libraries and leaving the page both cancel work and discard old results', async t => {
    const { page, q, select, w } = setup(t);
    let requests = [];
    w.fedFetch = (_, options) => new Promise(resolve => requests.push({ signal: options.signal, resolve }));
    q('Check').click();
    q('Check').click();
    assert.equal(requests.length, 1);
    select('Shows');
    assert.equal(requests[0].signal.aborted, true);
    q('Check').click();
    requests[0].resolve({ Complete: true, Message: 'Obsolete' });
    await tick();
    assert.doesNotMatch(q('Summary').textContent, /Obsolete/);
    assert.equal(q('Check').disabled, true);
    page.importPreviewDispose();
    assert.equal(requests[1].signal.aborted, true);
    requests[1].resolve({ Complete: true, Message: 'Late reply' });
    await tick();
    assert.equal(q('Summary').textContent, '');
    assert.equal(q('Destination').options.length, 0);
    assert.equal(q('Preview').hidden, true);
});

test('failed preview permits retry without copying upstream errors into the page', async t => {
    const { page, q, select, w } = setup(t);
    w.fedFetch = async () => { throw new Error('upstream diagnostic'); };
    select('Shows');
    q('Check').click();
    await tick();
    assert.match(q('Summary').textContent, /try again/);
    assert.doesNotMatch(page.textContent, /upstream diagnostic/);
    assert.equal(q('Check').disabled, false);
    w.fedFetch = async () => ({ Complete: true, Removals: { Count: 1, Samples: ['Old show'] } });
    q('Check').click();
    await tick();
    assert.match(q('Summary').textContent, /Preview complete/);
    assert.match(q('Breakdown').textContent, /Proposed removals.*Old show/);
    w.currentConfig.LibraryMappings = [];
    page.refreshImportPreview();
    assert.equal(q('Preview').hidden, true);
    assert.equal(q('Breakdown').textContent, '');
});

test('a removed preview target and a malformed result cannot approve another saved library', async t => {
    const { page, q, w, select } = setup(t);
    select('Shows');
    let calls = 0;
    w.fedFetch = async () => { calls++; return { Message:'Misleading success' }; };
    w.currentConfig.LibraryMappings.pop();
    page.refreshImportPreview();
    q('Check').click();
    await tick();
    assert.equal(calls, 0);
    assert.equal(q('Destination').selectedIndex, -1);
    assert.match(q('Summary').textContent, /Select a library/);
    select('<img src=x>');
    q('Check').click();
    await tick();
    assert.equal(calls, 1);
    assert.equal(q('Check').disabled, false);
    assert.match(q('Summary').textContent, /try again/);
    assert.doesNotMatch(q('Summary').textContent, /Misleading success/);
});
