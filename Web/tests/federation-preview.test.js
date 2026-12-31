const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { JSDOM } = require('jsdom');

const html = fs.readFileSync(path.join(__dirname, '../admin/configPage.html'), 'utf8');
const tick = () => new Promise(resolve => setImmediate(resolve));

async function setup(t, friendId) {
    const { window: w } = new JSDOM(html, { runScripts: 'outside-only' });
    t.after(() => w.close());
    const page = w.document.querySelector('#federationConfigPage');
    const panel = page.querySelector('#fedPanelLibraries #fedUserPreview');
    const field = id => panel.querySelector('#fedPreview' + id);
    const calls = [];
    w.dashboardActive = () => true;
    w.currentConfig = {
        RemoteServers: [
            { Id: 'flex', Name: 'Account', Kind: 3 },
            { Id: 'link', Name: 'Borrowed', Kind: 0, IsThroughLink: true },
            { Id: 'first', Name: 'One', Kind: 0 },
            { Id: 'second', Name: 'Two', Kind: 0 }
        ],
        LibraryMappings: [
            { LocalLibraryName: 'Films', RemoteLibrarySources: [{ ServerId: 'first' }] },
            { LocalLibraryName: 'Shows', RemoteServerIds: ['second'] }
        ]
    };
    w.readJson = async r => r;
    w.fedFetch = async (url, options) => {
        calls.push({ url, method: options.method, data: options.body && JSON.parse(options.body) });
        if (url === '/Users') return [{ Id: 'one', Name: 'Admin' }, { Id: 'two', Name: 'Viewer' }];
        assert.equal(url, '/Plugins/Federation/UserPreview');
        return JSON.parse(options.body).Offset === 0
            ? { items: [{ name: '<img src=x>', browse: true, play: true, download: false, downloadReason: 'Downloads disabled' }],
                hasMore: true, nextOffset: 25, message: 'Owner approval pending' }
            : { Items: [{ Name: 'Secret', Browse: false, Reason: 'Library blocked' }], HasMore: false };
    };
    w.eval(html.split('/* User preview:start */')[1].split('/* User preview:end */')[0]);
    w.initUserPreview(page);
    assert.equal(calls.length, 0);
    const opened = new Promise(resolve => panel.addEventListener('toggle', resolve, { once: true }));
    if (friendId) page.openUserPreview(friendId);
    else panel.open = true;
    await opened;
    await tick();
    return { w, page, panel, field, calls };
}

test('preview uses saved libraries and paginates local decisions without playback or download requests', async t => {
    const { w, panel, field, calls } = await setup(t);
    assert.equal(field('Friend').options.length, 2);
    assert.equal(field('Library').value, 'Films');
    field('Friend').value = 'second';
    field('Friend').dispatchEvent(new w.Event('change'));
    assert.equal(field('Library').value, 'Shows');
    field('User').value = 'two';
    field('Search').value = '  title  ';
    const enter = new w.KeyboardEvent('keydown', { key: 'Enter', cancelable: true, bubbles: true });
    field('Search').dispatchEvent(enter);
    assert.ok(enter.defaultPrevented, 'Enter must not submit library settings');
    await tick();
    assert.deepEqual(calls[1], { url: '/Plugins/Federation/UserPreview', method: 'POST',
        data: { UserId: 'two', ServerId: 'second', MappingName: 'Shows', Search: 'title', Offset: 0 } });
    assert.equal(panel.querySelector('img'), null);
    assert.match(field('Rows').textContent, /<img src=x>.*Downloads disabled/);
    assert.match(field('Status').textContent, /Owner approval pending/);
    assert.equal(field('More').hidden, false);
    field('More').click();
    await tick();
    assert.equal(calls[2].data.Offset, 25);
    assert.equal(calls.length, 3);
    assert.match(field('Rows').textContent, /Library blocked/);
    assert.doesNotMatch(field('Rows').textContent, /Secret|Downloads disabled/);
    assert.equal(field('More').hidden, true);
});

test('changing viewer and leaving the dashboard discard pending checks and sensitive errors', async t => {
    const { w, page, panel, field } = await setup(t);
    let respond, signal;
    w.fedFetch = (_, options) => new Promise(resolve => { respond = resolve; signal = options.signal; });
    field('Check').click();
    field('User').value = 'two';
    field('User').dispatchEvent(new w.Event('change'));
    assert.ok(signal.aborted);
    respond({ Items: [{ Browse: true, Name: 'Old result' }] });
    await tick();
    assert.equal(field('Rows').textContent, '');
    const pending = w.fedFetch;
    w.fedFetch = async () => { throw new Error('Private upstream details'); };
    field('Check').click();
    await tick();
    assert.doesNotMatch(panel.textContent, /Private upstream/);
    assert.match(field('Status').textContent, /retry/);
    w.fedFetch = pending;
    field('Check').click();
    page.userPreviewDispose();
    assert.ok(signal.aborted);
    respond({ Items: [{ Browse: true, Name: 'Stale result' }] });
    await tick();
    assert.equal(field('User').options.length, 0);
    assert.equal(field('Rows').textContent, '');
    assert.equal(panel.open, false);
});

test('only visible downloadable titles get a size estimate, with separate owner and availability checks', async t => {
    const { w, field } = await setup(t);
    const replies = [
        {
            availability: 'online', message: 'Owner approval pending',
            items: [
                { name: 'Episode', browse: true, download: true, estimatedBytes: 2 * 1024 ** 3 },
                { name: 'Song', browse: true, download: true, estimatedBytes: null },
                { name: 'Blocked', browse: true, download: false, estimatedBytes: 1024 ** 3 },
                { name: 'Hidden', browse: false, download: true, estimatedBytes: 1024 ** 3 }
            ]
        },
        { Items: [], Availability: 'offline', Message: 'Retry after reconnecting.' },
        {
            Items: [
                { Name: 'Clip', Browse: true, Download: true, EstimatedBytes: 16 * 1024 ** 2 },
                { Name: 'Unknown', Browse: true, Download: true, EstimatedBytes: -1 }
            ],
            Availability: 'unknown'
        }
    ];
    w.fedFetch = async () => replies.shift();
    field('Check').click();
    await tick();
    const list = field('Rows').children;
    assert.match(field('Status').textContent, /online at last check.*Owner approval pending/);
    assert.match(list[0].textContent, /Estimated download size 2 GiB/);
    assert.match(list[1].textContent, /Download size unknown/);
    assert.doesNotMatch(list[2].textContent, /size|GiB/);
    assert.doesNotMatch(list[3].textContent, /Hidden|allowed locally|size|GiB/);
    field('Check').click();
    await tick();
    assert.equal(list.length, 0);
    assert.match(field('Status').textContent, /offline at last check.*Retry after reconnecting/);
    field('Check').click();
    await tick();
    assert.match(field('Status').textContent, /availability unknown/);
    assert.match(list[0].textContent, /Estimated download size 16 MiB/);
    assert.match(list[1].textContent, /Download size unknown/);
});

test('a friend checklist opens the selected mapping and config reloads invalidate in-flight decisions', async t => {
    const { w, page, field, calls } = await setup(t, 'second');
    assert.equal(field('Friend').value, 'second');
    assert.equal(field('Library').value, 'Shows');
    assert.equal(calls.length, 1, 'the checklist never runs a preview by itself');
    field('User').value = 'two';
    field('Search').value = 'a show';
    let finish, pending;
    w.fedFetch = (_, options) => new Promise(resolve => { finish = resolve; pending = options.signal; });
    field('Check').click();
    page.refreshUserPreview();
    assert.ok(pending.aborted);
    assert.equal(field('User').value, 'two');
    assert.equal(field('Search').value, 'a show');
    assert.equal(field('Library').value, 'Shows');
    finish({ Items: [{ Browse: true, Name: 'Stale title' }] });
    await tick();
    assert.equal(field('Rows').textContent, '');
    page.openUserPreview('first');
    assert.equal(field('Search').value, '');
    assert.equal(field('Library').value, 'Films');
    w.currentConfig.RemoteServers = w.currentConfig.RemoteServers.filter(s => s.Id !== 'first');
    page.refreshUserPreview();
    assert.equal(field('Friend').value, '', 'no silent switch to another server');
    assert.equal(field('Check').disabled, true);
    assert.match(field('Status').textContent, /no longer available/);
});

test('the sanitized linked friend field is excluded and removing a library never selects its sibling', async t => {
    const { w, page, field, calls } = await setup(t);
    w.currentConfig.RemoteServers.push({ Id:'loan', Name:'Loan', Kind:0, ViaLinkedServerId:'other' });
    w.currentConfig.LibraryMappings = [{ LocalLibraryName:'Family', RemoteServerIds:['first'] }];
    page.refreshUserPreview();
    assert.deepEqual(Array.from(field('Friend').options, o => o.value), ['first', 'second']);
    assert.equal(field('Library').value, '');
    assert.equal(field('Check').disabled, true);
    assert.match(field('Status').textContent, /saved library changed/i);
    field('Check').click();
    assert.equal(calls.length, 1);
    field('Library').value = 'Family';
    field('Library').dispatchEvent(new w.Event('change'));
    field('Check').click();
    await tick();
    assert.equal(calls.at(-1).data.MappingName, 'Family');
});

test('an access check that completes after the owner changes cannot render a private title', async t => {
    const { w, field } = await setup(t);
    const response = Promise.withResolvers();
    w.fedFetch = () => response.promise;
    field('Check').click();
    w.dashboardActive = () => false;
    response.resolve({ Items:[{Name:'Old private listing', Browse:true}], HasMore:false });
    await tick();
    assert.equal(field('Rows').textContent, '');
});
