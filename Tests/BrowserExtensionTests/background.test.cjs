const test = require('node:test');
const assert = require('node:assert/strict');
const vm = require('node:vm');
const fs = require('node:fs');
const crypto = require('node:crypto');
const path = require('node:path');
const root = path.resolve(__dirname, '../../Resources/LoginAssist');
const manifest = JSON.parse(fs.readFileSync(path.join(root, 'manifest.json')));
const extensionID = crypto.createHash('sha256').update(Buffer.from(manifest.key, 'base64')).digest().subarray(0, 16).toString('hex').replace(/[0-9a-f]/g, c => String.fromCharCode(97 + parseInt(c, 16)));
const login = 'https://steamcommunity.com/login/home/';
function fixture() {
  const listeners = {}, calls = [], opened = [], badges = [], titles = [];
  let storage = {}, tabURL = login, clock = Date.now();
  class TestDate extends Date { static now() { return clock; } }
  const chrome = { runtime: { id: extensionID,
    onMessage: { addListener: f => listeners.internal = f },
    onMessageExternal: { addListener: f => listeners.external = f } },
    action: { setBadgeBackgroundColor: async () => {}, setBadgeText: async value => badges.push(value), setTitle: async value => titles.push(value) },
    storage: { session: { get: async () => structuredClone(storage), set: async value => { storage = structuredClone(value); } } },
    tabs: { update: async (id, properties) => { opened.push({id, ...properties}); }, get: async id => ({ id, url: tabURL }), onRemoved: { addListener: f => listeners.removed = f } } };
  vm.runInNewContext(fs.readFileSync(path.join(root, 'background.js'), 'utf8'), { chrome, URL, Date: TestDate, Number, Promise, Math, Boolean, AbortSignal,
    fetch: async (url, options) => { calls.push({ url, options, body: JSON.parse(options.body) }); return { ok: true, json: async () => ({ ok: true, outcome: 'saved' }) }; } });
  const prep = { type: 'VAULT_PREPARE', protocolVersion: 2, selected: ['tradeURL', 'apiKey', 'profileURL', 'walletCode', 'gameKey'], extensionId: extensionID, accountID: '00000000-0000-0000-0000-000000000001', accountName: 'account_one', steamid64: '76561198000000001', targetUrl: 'https://steamcommunity.com/my/inventory/', endpoint: 'http://127.0.0.1:8123/api/browser/capture', token: 'T'.repeat(43), expiresAt: Date.now() + 120000 };
  const external = { url: 'http://127.0.0.1:8123/browser/capture', tab: { id: 1 }, frameId: 0 };
  const sender = () => ({ id: extensionID, url: tabURL, tab: { id: 1, url: tabURL }, frameId: 0 });
  const send = (which, message, from) => new Promise(resolve => { if (listeners[which](message, from, resolve) === false) resolve({ ok: false }); });
  return { calls, opened, badges, titles, prep, external, sender, send, storage: () => storage, setURL: value => tabURL = value, advance: ms => clock += ms };
}
test('backpack captures both selected credentials only for the bound account and exact API page', async () => {
  const f = fixture();
  const page = 'https://next.backpack.tf/account/api-access';
  f.prep.targetUrl = page;
  f.prep.selected = ['backpackAPIKey', 'backpackAccessToken'];
  assert.equal((await f.send('external', f.prep, f.external)).ok, true);
  f.setURL(page);
  for (const detail of f.prep.selected) {
    const context = await f.send('internal', { type: 'VAULT_CAPTURE_CONTEXT', detail, observedSteamid64: f.prep.steamid64 }, f.sender());
    assert.equal(context.ok, true);
    assert.equal(context.token, undefined);
    const message = { type: 'VAULT_CAPTURE', detail, observedSteamid64: f.prep.steamid64, value: 'a'.repeat(24) };
    assert.equal((await f.send('internal', { ...message, observedSteamid64: '76561198000000002' }, f.sender())).ok, false);
    assert.equal((await f.send('internal', message, f.sender())).ok, true);
    for (const invalid of [page + '?x=1', page + '#other', page.replace('next.backpack.tf', 'evil.backpack.tf'), 'https://steamcommunity.com/dev/apikey']) {
      f.setURL(invalid);
      assert.equal((await f.send('internal', message, f.sender())).ok, false);
    }
    f.setURL(page);
  }
  assert.equal(f.calls.filter(c => c.body.value).length, 2);
  assert.equal(JSON.stringify(f.storage()).includes('a'.repeat(24)), false);
  assert.equal((await f.send('internal', { type: 'VAULT_FILL_LOGIN' }, f.sender())).ok, false);
  f.prep.selected = ['backpackAPIKey'];
  await f.send('external', f.prep, f.external);
  assert.equal((await f.send('internal', { type: 'VAULT_CAPTURE_CONTEXT', detail: 'backpackAccessToken', observedSteamid64: f.prep.steamid64 }, f.sender())).ok, false);
});
test('bootstrap is bound to loopback endpoint, extension, top-level tab and TTL', async () => {
  const f = fixture();
  for (const change of [{ endpoint: 'http://127.0.0.1:9999/api/browser/capture' }, { endpoint: 'https://evil.test/api/browser/capture' }, { extensionId: 'b'.repeat(32) }, { expiresAt: 0 }]) {
    assert.equal((await f.send('external', { ...f.prep, ...change }, f.external)).ok, false);
  }
  assert.equal((await f.send('external', f.prep, { ...f.external, frameId: 1 })).ok, false);
  assert.equal((await f.send('external', f.prep, f.external)).ok, true);
});
test('capture bootstrap checks its exact fragment and rejects the retired login protocol', async () => {
  const f = fixture();
  const { type, ...payload } = f.prep;
  const from = { ...f.external, url: f.external.url + '#' + encodeURIComponent(JSON.stringify(payload)) };
  assert.equal((await f.send('external', f.prep, from)).ok, true);
  for (const change of [{ token: 'X'.repeat(43) }, { accountName: 'different_account' }, { steamid64: '76561198000000002' }, { endpoint: 'http://127.0.0.1:9999/api/browser/capture' }, { targetUrl: login }, { selected: ['password'] }, { protocolVersion: 1 }]) {
    const mismatch = { ...f.external, url: f.external.url + '#' + encodeURIComponent(JSON.stringify({ ...payload, ...change })) };
    assert.equal((await f.send('external', f.prep, mismatch)).ok, false);
  }
  assert.equal((await f.send('external', { ...f.prep, protocolVersion: undefined }, f.external)).ok, false);
  assert.equal((await f.send('external', { ...f.prep, selected: ['password'] }, f.external)).ok, false);
  assert.equal((await f.send('external', { ...f.prep, expiresAt: Date.now() + 9 * 3600000 }, f.external)).ok, false);
});
test('no tab can request passwords, Guard codes, or legacy autofill capabilities', async () => {
  const f = fixture(); await f.send('external', f.prep, f.external);
  for (const type of ['VAULT_CONTEXT', 'VAULT_FILL_LOGIN', 'VAULT_FILL_GUARD', 'VAULT_REFILL_GUARD']) {
    assert.equal((await f.send('internal', { type, userInitiated: true }, f.sender())).ok, false);
  }
  assert.equal(f.calls.length, 0);
  assert.equal(JSON.stringify(f.storage()).includes('refill'), false);
});
test('new tabs in the isolated account profile can write a detail without receiving login credentials', async () => {
  const f = fixture(); await f.send('external', f.prep, f.external);
  f.setURL('https://steamcommunity.com/dev/apikey');
  const sender = { ...f.sender(), tab: { id: 2, url: 'https://steamcommunity.com/dev/apikey' } };
  const value = '0123456789BCDFGF0123456789BCDFGF';
  const result = await f.send('internal', { type: 'VAULT_CAPTURE', observedSteamid64: f.prep.steamid64, detail: 'apiKey', value }, sender);
  assert.equal(result.ok, true); assert.equal(result.password, undefined); assert.equal(result.value, undefined);
  assert.equal(f.calls[0].url, 'http://127.0.0.1:8123/api/browser/capture');
  assert.equal(f.calls[0].body.token, 'T'.repeat(43));
  assert.equal(f.calls[0].body.value, value);
  assert.equal(JSON.stringify(f.storage()).includes(value), false);
  assert.equal(f.badges.at(-1).text, '✓');
  assert.equal(f.badges.at(-1).tabId, 2);
  assert.match(f.titles.at(-1).title, /API key · saved · account_one/);
  assert.equal(JSON.stringify(f.titles).includes(value), false);
  assert.equal((await f.send('internal', { type: 'VAULT_FILL_LOGIN' }, sender)).ok, false);
  assert.equal(f.calls.length, 1);
});
test('wallet capture requires a confirmed redemption on the matching account’s exact store page', async () => {
  const f = fixture(); await f.send('external', f.prep, f.external);
  const page = 'https://store.steampowered.com/account/redeemwalletcode';
  const value = 'AAAAA-BBBBB-CCCCC';
  f.setURL(page);
  const message = { type: 'VAULT_CAPTURE', detail: 'walletCode', value, observedSteamid64: f.prep.steamid64 };
  assert.equal((await f.send('internal', message, f.sender())).ok, false);
  message.redemptionConfirmed = true;
  assert.equal((await f.send('internal', { ...message, observedSteamid64: '76561198000000002' }, f.sender())).ok, false);
  for (const url of [page + '/other', page.replace('https:', 'http:'), page.replace('store.steampowered.com', 'steamcommunity.com')]) {
    f.setURL(url); assert.equal((await f.send('internal', message, f.sender())).ok, false);
  }
  f.setURL(page);
  assert.equal((await f.send('internal', message, f.sender())).ok, true);
  assert.equal(f.calls.length, 1);
  assert.equal(f.calls[0].body.redemptionConfirmed, true);
  assert.equal(f.calls[0].body.value, value);
  assert.equal(JSON.stringify(f.storage()).includes(value), false);
});
test('game key capture requires a confirmed activation on the matching account’s exact store page', async () => {
  const f = fixture(); await f.send('external', f.prep, f.external);
  const page = 'https://store.steampowered.com/account/registerkey';
  const value = 'AAAAA-BBBBB-CCCCC';
  f.setURL(page);
  const message = { type: 'VAULT_CAPTURE', detail: 'gameKey', value, observedSteamid64: f.prep.steamid64 };
  assert.equal((await f.send('internal', message, f.sender())).ok, false);
  message.redemptionConfirmed = true;
  assert.equal((await f.send('internal', { ...message, observedSteamid64: '76561198000000002' }, f.sender())).ok, false);
  for (const url of [page + '/other', page.replace('https:', 'http:'), page.replace('store.steampowered.com', 'steamcommunity.com')]) {
    f.setURL(url); assert.equal((await f.send('internal', message, f.sender())).ok, false);
  }
  f.setURL(page);
  assert.equal((await f.send('internal', message, f.sender())).ok, true);
  assert.equal(f.calls.length, 1);
  assert.equal(f.calls[0].body.redemptionConfirmed, true);
  assert.equal(f.calls[0].body.value, value);
  assert.equal(JSON.stringify(f.storage()).includes(value), false);
});
test('capture rejects missing/mismatched identity, unrelated pages, unselected fields, stale tabs and frames', async () => {
  const f = fixture(); f.prep.selected = ['apiKey']; await f.send('external', f.prep, f.external);
  f.setURL('https://steamcommunity.com/dev/apikey');
  const message = { type: 'VAULT_CAPTURE', observedSteamid64: f.prep.steamid64, detail: 'apiKey', value: '0123456789BCDFGF0123456789BCDFGF' };
  for (const change of [{ observedSteamid64: undefined }, { observedSteamid64: '76561198000000002' }, { detail: 'tradeURL' }, { value: 'x'.repeat(1001) }]) {
    assert.equal((await f.send('internal', { ...message, ...change }, f.sender())).ok, false);
  }
  assert.equal((await f.send('internal', message, { ...f.sender(), frameId: 1 })).ok, false);
  assert.equal((await f.send('internal', message, { ...f.sender(), tab: { id: 1, url: login } })).ok, false);
  for (const url of ['https://steamcommunity.com/market/', 'https://steamcommunity.com.evil.test/dev/apikey', 'https://store.steampowered.com/dev/apikey']) {
    f.setURL(url); assert.equal((await f.send('internal', message, f.sender())).ok, false);
  }
  assert.equal(f.calls.length, 0);
});

test('read-only context reports status only to Vault, without values or credentials', async () => {
  const f = fixture(); await f.send('external', f.prep, f.external);
  f.setURL('https://steamcommunity.com/dev/apikey');
  for (const observed of [undefined, '76561198000000002', f.prep.steamid64]) {
    const result = await f.send('internal', { type: 'VAULT_CAPTURE_CONTEXT', observedSteamid64: observed }, f.sender());
    assert.equal(result.ok, observed === f.prep.steamid64);
    assert.equal(result.token, undefined); assert.equal(result.password, undefined);
  }
  assert.deepEqual(f.calls.map(call => call.body.status), ['signedOut', 'wrongAccount', 'ready']);
  assert.ok(f.calls.every(call => call.url === 'http://127.0.0.1:8123/api/browser/capture/status' && call.body.value === undefined));
  assert.equal((await f.send('internal', { type: 'VAULT_CAPTURE_STATUS', detail: 'apiKey', status: 'saved', observedSteamid64: f.prep.steamid64 }, f.sender())).ok, false);
  f.advance(8 * 3600000);
  assert.equal((await f.send('internal', { type: 'VAULT_CAPTURE_CONTEXT', observedSteamid64: f.prep.steamid64 }, f.sender())).ok, false);
});

test('password-manager shortcut opens only Chrome native UI and never requests credentials', async () => {
  const f = fixture();
  const message = { type: 'VAULT_OPEN_PASSWORDS', protocolVersion: 2, purpose: 'passwords', extensionId: extensionID,
    nonce: '00000000-0000-0000-0000-000000000123', targetUrl: 'chrome://password-manager/passwords', expiresAt: Date.now() + 60000 };
  for (const change of [{ targetUrl: 'https://evil.test' }, { targetUrl: 'chrome://settings' }, { expiresAt: 0 }, { nonce: 'bad' }]) {
    assert.equal((await f.send('external', { ...message, ...change }, f.external)).ok, false);
  }
  assert.equal((await f.send('external', message, { ...f.external, frameId: 1 })).ok, false);
  const { type, ...payload } = message;
  const from = { ...f.external, url: f.external.url + '#' + encodeURIComponent(JSON.stringify(payload)) };
  assert.equal((await f.send('external', message, from)).ok, true);
  assert.deepEqual(f.opened, [{ id: 1, url: 'chrome://password-manager/passwords' }]);
  assert.equal(f.calls.length, 0);
});
