'use strict';
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const test = require('node:test');
const { JSDOM } = require('jsdom');
// The onboarding helper below delimits functions with LF on every platform.
const html = fs.readFileSync(path.join(__dirname, '../admin/configPage.html'), 'utf8').replace(/\r\n/g, '\n');
const start = html.indexOf('/* Friend privacy: start */');
const stop = html.indexOf('/* Friend privacy: end */');
const deadline = '2030-06-12T22:13:25.123Z';
const library = '12345678-9012-3456-7890-123456789012';
const state = {
    Settings: { Revision: 'old', UserVisibility: 'Selected', UserIds: [library], FriendVisibility: 'None', FriendIds: [],
        ViewerReports: 'Anonymous', ShareFavorites: false, SharePopular: true, ExpiresUtc: deadline,
        LibraryExpirations: [{ LibraryId: library, ExpiresUtc: deadline }] },
    users: [{ Id: library.replaceAll('-', ''), Name: '<img src=x onerror=alert(1)>' }], friends: [{ id: 'peer', name: 'Another' }],
    Libraries: [{ id: library.replaceAll('-', ''), name: 'Films' }], rules: [{ Id: 'rule', Name: 'Limited' }],
    preview: { Active: true, libraries: ['Films'], Users: ['Visible'], friends: [], Titles: ['<script>bad()</script>'],
        viewerReports: 'Anonymous', downloads: false, bulk: false, favorites: false, popular: true }
};
function setup(postStatus = 200) {
    assert.ok(start > 0 && stop > start);
    const dom = new JSDOM('<main data-privacy-peer="one/two"></main>', { runScripts: 'outside-only' });
    const calls = [];
    const { window } = dom;
    window.fedFetch = async (url, options = {}) => {
        calls.push({ url, options });
        const status = options.method === 'POST' ? postStatus : 200;
        return { status, ok: status === 200, data: options.method === 'POST' ? { success: true } : structuredClone(state) };
    };
    window.readJson = async response => { if (!response.ok) throw new Error('private details'); return response.data; };
    window.eval(html.slice(start, stop) + '\nwindow.api = { privacyMount, privacyRemember, privacyChanges, privacyDownloadChange };');
    return { window, root: window.document.querySelector('main'), calls };
}
const settle = () => new Promise(resolve => setImmediate(resolve));

test('Manage uses a scoped, escaped, saved preview with selection and UTC round-trip', async () => {
    const { window, root, calls } = setup();
    await window.api.privacyMount(root);
    assert.match(calls[0].url, /Friends\/one%2Ftwo\/Privacy$/);
    assert.equal(root.querySelector('img,script'), null);
    assert.match(root.textContent, /Visible/);
    assert.match(root.textContent, /<script>bad/);
    assert.ok(root.querySelector('[data-privacy-user]').checked);
    const scope = root.querySelector('[data-privacy-field="friendVisibility"]');
    scope.value = 'Selected';
    scope.dispatchEvent(new window.Event('change'));
    root.querySelector('[data-privacy-friend]').checked = true;
    root.querySelector('[data-privacy-field="viewerReports"]').value = 'Off';
    root.querySelector('[data-privacy-save]').click();
    await settle();
    const saved = JSON.parse(calls[1].options.body);
    assert.deepEqual(saved.friendIds, ['peer']);
    assert.deepEqual(saved.userIds, [library]);
    assert.equal(saved.libraryExpirations[0].libraryId, library);
    assert.equal(saved.revision, 'old');
    assert.equal(saved.viewerReports, 'Off');
    assert.equal(saved.expiresUtc, deadline);
    assert.equal(saved.libraryExpirations[0].expiresUtc, deadline);
    assert.equal(saved.shareFavorites, false);
    assert.equal(saved.sharePopular, true);
    assert.equal(calls.length, 3);
    window.close();
});

test('conflicts keep the draft and require a deliberate reload, not a broader retry', async () => {
    const { window, root, calls } = setup(409);
    await window.api.privacyMount(root);
    root.querySelector('[data-privacy-save]').click();
    await settle();
    assert.match(root.textContent, /changed.*reload/i);
    assert.doesNotMatch(root.textContent, /private details/);
    assert.equal(calls.length, 2);
    assert.ok(root.querySelector('[data-privacy-save]').disabled);
    window.close();
});

test('onboarding starts at the existing grant and never upgrades selected libraries to all future libraries', async () => {
    const { window, root, calls } = setup();
    const a = html.indexOf('function renderOnboarding(server)');
    const b = html.indexOf('\n                    }\n', html.indexOf('function finishOnboarding(', a)) + '\n                    }'.length;
    const server = { Id: 'peer', Name: 'Friend', SharingRevision: 'opened', ShareAllLibraries: false, SharedLibraryFolderIds: ['films'] };
    Object.assign(window, { q: () => root, pickerLibs: [], pickerUnavailableServerIds: [], localLibrariesCache: [
        { id: 'films', name: 'Films' }, { id: 'shows', name: 'Shows' }
    ], escapeHtml: String, onboardCurrentId: 'peer', pickerLoaded:false, onboardRevision:0, libraryRevision:0, librariesDirty:false, savingLibraries:false, pendingLibrarySave:null, dashboardActive:()=>true, currentConfig: { RemoteServers: [server] },
    showNextOnboarding() {}, loadConfiguration() {}, showError: assert.fail });
    window.eval(html.slice(a, b) + '\nwindow.draw = renderOnboarding; window.done = finishOnboarding;');
    window.draw(server);
    const boxes = root.querySelectorAll('.fedOnbShare');
    assert.equal(boxes[0].checked, true);
    assert.equal(boxes[1].checked, false);
    boxes[1].checked = true;
    server.SharingRevision = 'newer';
    window.done(true);
    await settle();
    const sent = JSON.parse(calls[0].options.body);
    assert.equal(sent.SharingRevision, 'opened');
    assert.equal(sent.ShareAll, false);
    assert.deepEqual(sent.FolderIds, ['films', 'shows']);
    window.close();
});

test('the sharing autosave retains its original revision and cannot default to Share everything', async () => {
    const { window, calls } = setup(409);
    const a = html.indexOf('function saveSharing(serverId)');
    const b = html.indexOf('function showRemoteTranscodeStatus', a);
    window.pendingSharing = { peer: { SharingRevision: library, ShareAll: false, FolderIds: [], ExcludedItems: [] } };
    let message;
    window.setSharingStatus = (_, text) => { message = text; };
    window.eval(html.slice(a, b) + '\nwindow.save = saveSharing;');
    window.save('missing');
    window.save('peer');
    await settle();
    assert.equal(calls.length, 1);
    assert.match(message, /changed.*reload/i);
    assert.doesNotMatch(message, /private details/);
    assert.deepEqual(JSON.parse(calls[0].options.body), { SharingRevision: library, ShareAll: false, FolderIds: [], ExcludedItemIds: [] });
    window.close();
});

test('bulk changes cannot resubmit stale permission to download', () => {
    const { window } = setup();
    const { privacyDownloadChange, privacyChanges } = window.api;
    privacyDownloadChange('friend', true, true);
    assert.equal(JSON.stringify(privacyChanges('download:friend')), '{"AllowBulkDownloads":true}');
    privacyDownloadChange('friend', false, false);
    assert.equal(JSON.stringify(privacyChanges('download:friend')), '{"AllowDownloads":false,"AllowBulkDownloads":false}');
    window.close();
});

test('unrelated settings autosaves never echo stale shares or friend introductions', () => {
    const { window } = setup();
    window.api.privacyRemember({ id: 'fedChkShowFriendsViewers', checked: true }, 'viewers');
    window.api.privacyRemember({ id: 'fedChkSharePopularWithFriends', checked: false }, 'favorites');
    assert.equal(JSON.stringify(window.api.privacyChanges('viewers')), '{"ShowFriendsViewers":true}');
    assert.equal(JSON.stringify(window.api.privacyChanges('favorites')), '{"SharePopularWithFriends":false}');
    assert.equal(JSON.stringify(window.api.privacyChanges('favorites')), '{}');
    assert.doesNotMatch(html, /AllowFriendsOfFriends: q\(/);
    window.close();
});

test('edits during a sharing save send one trailing snapshot with the new revision', async t => {
    const { window: w } = setup(); t.after(() => w.close());
    const a = html.indexOf('function saveSharing(serverId)');
    const b = html.indexOf('function showRemoteTranscodeStatus', a);
    const draft = { SharingRevision: 'r1', ShareAll: false, FolderIds: ['movies'], ExcludedItems: [] };
    w.pendingSharing = { peer: draft };
    w.setSharingStatus = () => {};
    let refreshes = 0;
    w.loadConfiguration = () => { refreshes++; };
    const posted = [], finish = [];
    w.fedFetch = (url, options) => new Promise(resolve => {
        posted.push(JSON.parse(options.body));
        finish.push(revision => resolve({ status: 200, ok: true, data: { success: true, sharingRevision: revision } }));
    });
    w.eval(html.slice(a, b) + '\nwindow.save = saveSharing;');
    const saved = w.save('peer');
    draft.FolderIds.push('shows');
    w.save('peer');
    draft.ExcludedItems.push({ id: 'excluded' });
    w.save('peer');
    assert.equal(posted.length, 1);
    finish[0]('r2');
    await settle();
    assert.equal(refreshes, 0);
    assert.deepEqual(posted[1], { SharingRevision: 'r2', ShareAll: false, FolderIds: ['movies', 'shows'], ExcludedItemIds: ['excluded'] });
    finish[1]('r3');
    await saved;
    w.save('peer');
    assert.equal(posted.length, 2);
    assert.equal(refreshes, 1);
    assert.equal(draft.SharingRevision, 'r3');
});

test('an open sharing panel resolves saved IDs once and treats titles as text', async t => {
    const { window: w } = setup(); t.after(() => w.close());
    const a = html.indexOf('function resolveExcludedNames(');
    const b = html.indexOf('function renderSharingBlock(', a);
    const tag = '<em>title</em>';
    const node = w.document.createElement('span');
    w.q = () => node;
    w.cssEscape = s => s;
    const draft = { ExcludedItems: [{ id: library, name: library }, { id: 'removed', name: 'removed' }] };
    w.pendingSharing = { peer: draft };
    let requests = 0;
    w.fedFetch = async url => {
        requests++;
        assert.ok(url.includes('Ids=' + library.replaceAll('-', '')));
        return { ok: true, data: { Items: [{ Id: library, Name: tag, ProductionYear: 2025 }] } };
    };
    w.eval(html.slice(a, b) + '\nwindow.resolveNames = resolveExcludedNames;');
    await w.resolveNames('peer', draft);
    await w.resolveNames('peer', draft);
    assert.equal(node.textContent, tag + ' (2025)');
    assert.equal(node.querySelector('em'), null);
    assert.equal(draft.ExcludedItems[1].name, 'removed');
    assert.equal(requests, 1);
});

test('a setup save error retains choices and a pending request cannot be submitted twice', async t => {
    const { window, root, calls } = setup(409);
    t.after(() => window.close());
    const begin = html.indexOf('function renderOnboarding(server)');
    const end = html.indexOf('\n                    }\n', html.indexOf('function finishOnboarding(', begin)) + '\n                    }'.length;
    const server = { Id:'peer', Name:'Friend', ShareAllLibraries:false, SharingRevision:'opened', SharedLibraryFolderIds:[] };
    let skipped = 0;
    Object.assign(window, { q:() => root, pickerLibs:[], pickerUnavailableServerIds:[],
        localLibrariesCache:[{id:'movies',name:'Movies'}], escapeHtml:String, onboardCurrentId:'peer',
        pickerLoaded:true, onboardRevision:0, libraryRevision:0, librariesDirty:false, savingLibraries:false,
        pendingLibrarySave:null, dashboardActive:()=>true, currentConfig:{RemoteServers:[server]},
        showNextOnboarding(){ skipped++; }, loadConfiguration:assert.fail, showError:assert.fail });
    window.eval(html.slice(begin, end) + '\nwindow.draw = renderOnboarding; window.done = finishOnboarding;');
    window.draw(server);
    const choice = root.querySelector('.fedOnbShare');
    choice.checked = true;
    window.done(true);
    window.done(true);
    window.done(false);
    assert.equal(calls.length, 1);
    assert.equal(choice.disabled, true);
    await settle();
    assert.equal(skipped, 0);
    assert.equal(choice.disabled, false);
    assert.equal(choice.checked, true);
    assert.match(root.querySelector('[role=alert]').textContent, /Could not save/);
});
