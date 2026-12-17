'use strict';
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const test = require('node:test');
const vm = require('node:vm');
const page = fs.readFileSync(path.join(__dirname, '../admin/configPage.html'), 'utf8');

test('Free up space keeps both confirmations and explains local progress limits', () => {
  const apply = page.match(/function applySelectedQualityUpgrades\(\) \{[\s\S]*?\n {20}\}/)[0];
  const warnings = [];
  vm.runInNewContext(`${apply}\napplySelectedQualityUpgrades();`, {
    qualitySelectedIds: () => ['id'], qualityUpgradeSelected: { id: true }, qualityUpgradeBusy: false,
    qualityUpgradeCandidates: [{localItemId:'id', itemType:'Episode'}], formatBytes: () => '1 MB', selectedQualityBytes: () => 1,
    window: {confirm: message => warnings.push(message) === 1}
  });
  assert.equal(warnings.length, 2);
  assert.match(warnings[0], /1 episode/);
  assert.match(warnings[1], /delete these exact local media files/);
  assert.match(warnings[1], /progress.*matching.*access/i);
  assert.match(page.match(/<p class="fed-storage-note">(.*?)<\/p>/)[1], /progress stays on this server/i);
});

for (const action of ['confirm-removal', 'full-resync']) {
  test(`${action} explains conditional watch recovery before approval`, () => {
    const block = page.split(`case '${action}':`)[1].split('t.disabled = true;')[0];
    let warning;
    vm.runInNewContext(`switch (1) { case 1: ${block} }`, {
      window: {confirm: message => { warning = message; return false; }}, t: {getAttribute: () => 'QA'}
    });
    assert.match(warning, /progress.*matching.*access/i);
    assert.doesNotMatch(warning, /progress.*is lost/i);
    if (action === 'full-resync') assert.match(warning, /Your own media is not touched/);
  });
}
