'use strict';

const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const test = require('node:test');
const { JSDOM } = require('jsdom');

const html = fs.readFileSync(path.resolve(__dirname, '../admin/configPage.html'), 'utf8');
const section = html.match(/\/\* Playback cache settings \*\/([\s\S]*?)\/\* End playback cache settings \*\//);

function view() {
  const page = new JSDOM(html).window.document;
  const budget = page.querySelector('#fedPlaybackCacheBudget');
  assert.ok(budget && budget.closest('[data-fed-group="playback"]'));
  assert.equal(budget.closest('[data-fed-save]').dataset.fedSave, 'playback-cache');
  assert.match(html, /'playback-cache': function \(\) \{ playbackCacheSettings\(true\); \}/);
  assert.match(html, /playbackCacheSettings\(false\);/);
  assert.equal(budget.disabled, true);
  assert.deepEqual(Array.from(budget.options, option => option.value), ['0', '4', '8', '16', '32', '64']);
  assert.equal(budget.value, '0');
  const next = page.querySelector('#fedPlaybackCacheNextEpisode');
  assert.ok(next && next.closest('[data-fed-save]') === budget.closest('[data-fed-save]'));
  assert.equal(next.checked, false);
  assert.equal(next.disabled, true);
  const requests = [];
  const replies = [];
  const fetch = (url, options) => {
    requests.push({ url, options });
    return Promise.resolve(replies.shift());
  };
  const settings = new Function('pageEl', 'fedFetch', 'readJson', 'autosaveTimers',
    section[1] + '\nreturn playbackCacheSettings;')(page, fetch, x => x, {});
  return { budget, next, settings, requests, replies, status: page.querySelector('#fedPlaybackCacheStatus') };
}

test('settings opt in, round-trip either casing and turn off without posting other fields', async () => {
  const { budget, next, settings, requests, replies, status } = view();
  replies.push({ budgetMiB: 8 }, { BudgetMiB: 16, NextEpisode: true }, { budgetMiB: 0, nextEpisode: false });
  await settings(false);
  assert.equal(budget.value, '8');
  assert.equal(budget.disabled, false);
  assert.equal(next.disabled, false);
  assert.equal(next.checked, false);
  next.checked = true;
  budget.value = '16';
  await settings(true);
  assert.equal(budget.value, '16');
  assert.match(status.textContent, /Saved/);
  assert.equal(next.checked, true);
  budget.value = '0';
  await settings(true);
  assert.equal(next.checked, false);
  assert.equal(next.disabled, true);
  assert.deepEqual(requests.slice(1).map(r => JSON.parse(r.options.body)), [{ BudgetMiB: 16, NextEpisode: true }, { BudgetMiB: 0, NextEpisode: false }]);
  assert.ok(requests.every(r => r.url === '/Plugins/Federation/Settings/PlaybackCache'));
});

test('unavailable or invalid settings stay disabled and never echo raw failures', async () => {
  const { budget, settings, replies, status } = view();
  replies.push({ budgetMiB: '<script>private</script>' });
  await settings(false);
  assert.equal(budget.disabled, true);
  assert.doesNotMatch(status.textContent, /private/);
  assert.match(status.textContent, /unavailable/i);
});
