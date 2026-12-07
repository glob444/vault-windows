const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs'), vm = require('node:vm'), path = require('node:path');
const root = path.resolve(__dirname, '../../Resources/LoginAssist');
const flush = () => new Promise(resolve => setImmediate(resolve));

function worker() {
  const listeners = {}, storage = {}, calls = [], tabs = new Map([[1, 'https://store.steampowered.com/join/']]);
  const extensionID = 'a'.repeat(32), accountID = '00000000-0000-0000-0000-000000000001';
  let allowed = true, capture, http = null;
  const chrome = {
    runtime: { id: extensionID, onMessage: { addListener: f => listeners.internal = f }, onMessageExternal: { addListener: f => listeners.external = f },
      sendNativeMessage: async (_host, request) => {
        calls.push(structuredClone(request));
        if (!allowed) return { ok: false };
        const complete = request.action === 'signupComplete';
        return { ok: true, signup: true, accountID, expiresAt: Date.now() + 3600000, complete, ...(complete && capture !== undefined ? { capture } : {}) };
      } },
    storage: { session: {
      get: async () => structuredClone(storage), set: async values => Object.assign(storage, structuredClone(values)),
      remove: async keys => { for (const key of Array.isArray(keys) ? keys : [keys]) delete storage[key]; },
    } },
    tabs: { get: async id => { if (!tabs.has(id)) throw Error('Closed'); return { id, url: tabs.get(id) }; },
      update: async () => {}, remove: async id => tabs.delete(id) },
    action: { setBadgeText: async () => {}, setBadgeBackgroundColor: async () => {}, setTitle: async () => {} },
  };
  vm.runInNewContext(fs.readFileSync(path.join(root, 'background.js'), 'utf8'), { chrome, URL, Date, AbortSignal,
    fetch: (url, init) => { if (!http) throw Error('Signup secrets must never use HTTP'); return http(url, init); } });
  const prep = { type: 'VAULT_PREPARE_SIGNUP', protocolVersion: 2, purpose: 'signup', extensionId: extensionID,
    accountID, targetUrl: 'https://store.steampowered.com/join/', launchToken: 'A'.repeat(43) + '=', expiresAt: Date.now() + 120000 };
  const sender = (id = 1) => ({ id: extensionID, tab: { id, url: tabs.get(id) }, url: tabs.get(id), frameId: 0, documentId: 'fixture-document' });
  const external = { tab: { id: 1 }, url: 'http://127.0.0.1:8123/browser/capture', frameId: 0 };
  const send = (which, message, from) => new Promise(resolve => {
    if (listeners[which](message, from, resolve) === false) resolve({ ok: false });
  });
  return { storage, calls, tabs, prep, external, sender, send, accountID, lock: () => { allowed = false; },
    grant: value => { capture = value; }, http: handler => { http = handler; } };
}

test('signup activation is native-validated, tab-bound, and does not persist entered values', async () => {
  const f = worker();
  for (const change of [{ purpose: 'login' }, { targetUrl: 'https://evil.test/join/' }, { expiresAt: 0 }, { launchToken: 'bad' }]) {
    assert.equal((await f.send('external', { ...f.prep, ...change }, f.external)).ok, false);
  }
  assert.equal((await f.send('external', f.prep, f.external)).ok, true);
  const registration = { email: 'fixture@example.test', password: 'fixture-only-password', login: 'fixture', country: 'TR' };
  const message = { type: 'VAULT_SIGNUP_CAPTURE', registration };
  const result = await f.send('internal', message, f.sender());
  assert.equal(result.ok, true); assert.equal(result.password, undefined);
  assert.deepEqual(f.calls.at(-1).registration, registration);
  assert.equal(f.calls.at(-1).action, 'signupCapture');
  assert.equal(JSON.stringify(f.storage).includes(registration.password), false);
  assert.equal(JSON.stringify(f.storage).includes(registration.email), false);
  f.tabs.set(2, f.tabs.get(1));
  assert.equal((await f.send('internal', message, f.sender(2))).ok, false);
  assert.equal((await f.send('internal', message, { ...f.sender(), frameId: 1 })).ok, false);
  assert.equal((await f.send('internal', message, { ...f.sender(), documentId: undefined })).ok, false);
  for (const url of ['https://store.steampowered.com/login/', 'https://steamcommunity.com/join/', 'http://store.steampowered.com/join/', 'https://store.steampowered.com/join/createaccount/']) {
    f.tabs.set(1, url);
    assert.equal((await f.send('internal', message, f.sender())).ok, false);
  }
  f.tabs.set(1, 'https://store.steampowered.com/join/completesignup?creationid=fixture');
  assert.equal((await f.send('internal', message, f.sender())).ok, true);
  f.lock();
  assert.equal((await f.send('internal', message, f.sender())).ok, false);
});

test('reconnect keeps the original signup tab and successful completion ends capture', async () => {
  const f = worker();
  await f.send('external', f.prep, f.external);
  f.tabs.set(1, 'https://store.steampowered.com/join/completesignup?creationid=fixture');
  f.tabs.set(2, 'http://127.0.0.1:8123/browser/capture');
  assert.equal((await f.send('external', { ...f.prep, launchToken: 'B'.repeat(43) + '=' }, { ...f.external, tab: { id: 2 } })).ok, true);
  assert.equal(f.storage.vaultSteamSignup.tabID, 1);
  assert.equal(f.tabs.has(2), false);
  f.tabs.set(1, 'https://store.steampowered.com/');
  const result = await f.send('internal', { type: 'VAULT_SIGNUP_COMPLETE', observedSteamID: '76561198000000001', observedAccountName: 'fixture' }, f.sender());
  assert.equal(result.complete, true);
  assert.equal(f.storage.vaultSteamSignup, undefined);
});

const complete = { type: 'VAULT_SIGNUP_COMPLETE', observedSteamID: '76561198000000001', observedAccountName: 'FIXTURE' };
const grant = f => ({ accountID: f.accountID, accountName: 'fixture', steamid64: '76561198000000001', targetUrl: 'https://steamcommunity.com/',
  endpoint: 'http://127.0.0.1:8123/api/browser/capture', token: 'T'.repeat(43), expiresAt: Date.now() + 8 * 3600000 - 1000,
  selected: ['tradeURL', 'apiKey'] });
const plain = value => JSON.parse(JSON.stringify(value));
async function finish(capture) {
  const f = worker();
  await f.send('external', f.prep, f.external);
  f.tabs.set(1, 'https://store.steampowered.com/');
  f.grant(typeof capture === 'function' ? capture(f) : capture);
  // Replies come from the worker's own realm; compare them as plain data.
  return { f, result: plain(await f.send('internal', complete, f.sender())) };
}

test('completion keeps the capture grant from Vault so details save without reopening the browser', async () => {
  const { f, result } = await finish(f => ({ ...grant(f), unexpected: 'dropped' }));
  // The page learns only that signup finished; the grant stays in the worker.
  assert.deepEqual(result, { ok: true, complete: true });
  assert.equal(f.storage.vaultSteamSignup, undefined);
  assert.deepEqual(f.storage.vaultReadOnlyCapture, { ...grant(f), expiresAt: f.storage.vaultReadOnlyCapture.expiresAt });
  assert.ok(f.storage.vaultReadOnlyCapture.expiresAt > Date.now());
  assert.equal(f.storage.vaultReadOnlyCapture.accountName, 'fixture', 'the login as Vault saved it, not as the page shows it');
  // The API key page opened in the same browser now reaches Vault with that grant.
  const posts = [];
  f.http(async (url, init) => { posts.push({ url, body: JSON.parse(init.body) }); return { ok: true, json: async () => ({ ok: true, outcome: 'saved' }) }; });
  f.tabs.set(1, 'https://steamcommunity.com/dev/apikey');
  const key = '0123456789ABCDEF0123456789ABCDEF';
  const saved = plain(await f.send('internal', { type: 'VAULT_CAPTURE', detail: 'apiKey', observedSteamid64: complete.observedSteamID, value: key }, f.sender()));
  assert.deepEqual(saved, { ok: true, outcome: 'saved' });
  assert.equal(posts.length, 1);
  assert.equal(posts[0].url, 'http://127.0.0.1:8123/api/browser/capture');
  assert.deepEqual(posts[0].body, { token: 'T'.repeat(43), accountID: f.accountID, accountName: 'fixture', steamid64: complete.observedSteamID,
    targetUrl: 'https://steamcommunity.com/', pageUrl: 'https://steamcommunity.com/dev/apikey', detail: 'apiKey',
    observedSteamid64: complete.observedSteamID, value: key, redemptionConfirmed: false });
  // Another account signed in on that page is still refused before any request.
  const other = await f.send('internal', { type: 'VAULT_CAPTURE', detail: 'apiKey', observedSteamid64: '76561198000000009', value: key }, f.sender());
  assert.equal(other.ok, false); assert.equal(posts.length, 1);
});

test('completion without a usable capture grant still finishes and stores nothing', async () => {
  const bad = [undefined, null, 'grant', {},
    f => ({ ...grant(f), accountID: '00000000-0000-0000-0000-000000000002' }),
    f => ({ ...grant(f), steamid64: '76561198000000009' }),
    f => ({ ...grant(f), accountName: 'someone_else' }),
    f => ({ ...grant(f), accountName: 7 }),
    f => ({ ...grant(f), endpoint: 'https://127.0.0.1:8123/api/browser/capture' }),
    f => ({ ...grant(f), endpoint: 'http://localhost:8123/api/browser/capture' }),
    f => ({ ...grant(f), endpoint: 'http://evil.test:8123/api/browser/capture' }),
    f => ({ ...grant(f), endpoint: 'http://127.0.0.1/api/browser/capture' }),
    f => ({ ...grant(f), endpoint: 'http://127.0.0.1:8123/api/browser/capture/status' }),
    f => ({ ...grant(f), endpoint: 'http://127.0.0.1:8123/api/browser/capture?next=1' }),
    f => ({ ...grant(f), endpoint: 'http://user@127.0.0.1:8123/api/browser/capture' }),
    f => ({ ...grant(f), token: 'short' }),
    f => ({ ...grant(f), targetUrl: 'https://evil.test/' }),
    f => ({ ...grant(f), expiresAt: Date.now() - 1 }),
    f => ({ ...grant(f), expiresAt: Date.now() + 9 * 3600000 }),
    f => ({ ...grant(f), expiresAt: '9999999999999' }),
    f => ({ ...grant(f), selected: [] }),
    f => ({ ...grant(f), selected: 'apiKey' }),
    f => ({ ...grant(f), selected: ['apiKey', 'password'] })];
  for (const [index, capture] of bad.entries()) {
    const { f, result } = await finish(capture);
    assert.deepEqual(result, { ok: true, complete: true }, `case ${index}`);
    assert.equal(f.storage.vaultSteamSignup, undefined, `case ${index}`);
    assert.equal(f.storage.vaultReadOnlyCapture, undefined, `case ${index}`);
  }
});

test('a capture grant is ignored until Vault reports the signup complete', async () => {
  const f = worker();
  await f.send('external', f.prep, f.external);
  f.grant(grant(f));
  const result = await f.send('internal', { type: 'VAULT_SIGNUP_CAPTURE', registration: { login: 'fixture' } }, f.sender());
  assert.equal(result.ok, true);
  assert.equal(f.storage.vaultReadOnlyCapture, undefined);
});

function content(pathname = '/join/', page = null) {
  const requests = [], listeners = {}, windows = {}, timers = [];
  let allowed = false, saveFails = false, reads = 0, saved = 0;
  const form = {}, elements = {};
  for (const id of ['email', 'country', 'accountname', 'password', 'reenter_password']) {
    elements[id] = { id, form, value: '', visible: true, getClientRects() { reads++; return this.visible ? [{}] : []; } };
  }
  elements.country.value = 'TR';
  if (pathname === '/join/') for (const id of ['accountname', 'password', 'reenter_password']) elements[id].visible = false;
  const chrome = { runtime: { sendMessage: async message => {
    requests.push(structuredClone(message));
    if (message.type === 'VAULT_SIGNUP_CONTEXT') return { ok: allowed };
    if (message.type === 'VAULT_SIGNUP_CAPTURE') { if (saveFails) return { ok: false }; saved++; return { ok: true }; }
    if (message.type === 'VAULT_SIGNUP_COMPLETE') return { ok: true, complete: true };
    return { ok: false };
  } } };
  const document = { getElementById: id => elements[id], addEventListener: (type, fn) => listeners[type] = fn,
    removeEventListener: type => delete listeners[type], createElement: () => { throw Error('No DOM writes'); },
    querySelectorAll: selector => page?.[selector] || [] };
  const context = vm.createContext({ chrome, document,
    location: { origin: 'https://store.steampowered.com', pathname, hash: '' }, getComputedStyle: () => ({ visibility: 'visible' }),
    window: { addEventListener: (type, fn) => windows[type] = fn },
    VaultIdentity: { detectSignedInSteamId: () => null }, setInterval: fn => { timers.push(fn); return 1; }, clearInterval: () => {},
  });
  // With a page fixture, run the real identity detection the manifest loads first.
  if (page) vm.runInContext(fs.readFileSync(path.join(root, 'identity.js'), 'utf8'), context);
  vm.runInContext(fs.readFileSync(path.join(root, 'signup.js'), 'utf8'), context);
  return { requests, elements, listeners, windows, reads: () => reads, saved: () => saved, allow: () => { allowed = true; },
    fail: value => { saveFails = value; }, tick: async () => { timers[0](); await flush(); },
    input: id => listeners.input({ type: 'input', isTrusted: true, target: elements[id] }), submit: () => listeners.submit({ type: 'submit', isTrusted: true, target: form }) };
}

test('signup does not read fields until authorized and preserves entered password exactly', async () => {
  const f = content('/join/completesignup'); await flush();
  assert.equal(f.reads(), 0);
  f.submit(); assert.equal(f.reads(), 0);
  f.allow(); f.elements.email.value = 'fixture@example.test'; f.elements.accountname.value = 'fixture';
  f.elements.password.value = '  fixture password  '; f.elements.reenter_password.value = f.elements.password.value;
  await f.tick();
  assert.equal(f.requests.at(-1).registration.password, '  fixture password  ');
  assert.equal(f.requests.at(-1).registration.submitted, false);
  f.submit(); await flush();
  assert.equal(f.requests.at(-1).registration.submitted, true);
  f.elements.password.value = 'corrected password'; f.input('password'); await flush();
  assert.equal(f.requests.at(-1).registration.submitted, false);
  assert.equal(f.requests.at(-1).registration.password, 'corrected password');
  f.elements.password.value = ''; f.input('password'); await flush();
  assert.equal(f.requests.at(-1).registration.password, '', 'Intentional clearing is saved');
  assert.equal('reenter_password' in f.requests.at(-1).registration, false);
  f.windows.pagehide();
  const count = f.requests.length; await f.tick(); assert.equal(f.requests.length, count);
});

test('failed saves retry and hidden fields on the next signup step cannot erase previous details', async () => {
  const f = content(); await flush(); f.allow(); f.fail(true); f.elements.email.value = 'fixture@example.test';
  await f.tick(); assert.equal(f.saved(), 0);
  f.fail(false); await f.tick(); assert.equal(f.saved(), 1);
  assert.equal(f.requests.at(-1).registration.email, 'fixture@example.test');
  assert.equal(f.requests.at(-1).registration.password, undefined);
  f.elements.email.visible = false; f.elements.country.visible = false;
  f.elements.accountname.visible = true; f.elements.password.visible = true; f.elements.reenter_password.visible = true;
  f.elements.accountname.value = 'fixture'; f.elements.password.value = 'fixture-password';
  await f.tick();
  assert.equal(f.requests.at(-1).registration.email, undefined);
  f.submit(); await flush();
  assert.equal(f.requests.at(-1).registration.submitted, false, 'Mismatched confirmation is never marked submitted');
});

test('empty fields after reload cannot erase an encrypted signup draft', async () => {
  const f = content('/join/completesignup'); await flush(); f.allow();
  await f.tick();
  const captured = f.requests.find(message => message.type === 'VAULT_SIGNUP_CAPTURE');
  assert.equal(captured.registration.password, undefined);
  assert.equal(captured.registration.email, undefined);
  assert.equal(captured.registration.login, undefined);
});

// Steam now gives new accounts a random display name: the header shows that
// persona, and only the account menu names the login Vault saved.
const signedInPage = (...names) => ({
  'script:not([src])': [{ textContent: "var g_steamID = '76561198000000001';" }],
  '#account_dropdown .account_name': names.map(name => ({ textContent: ` ${name} ` })),
});

test('signup completion reports the login from the account menu, not the random display name', async () => {
  const f = content('/', signedInPage('signed_fixture')); await flush(); f.allow();
  await f.tick();
  const complete = f.requests.find(message => message.type === 'VAULT_SIGNUP_COMPLETE');
  assert.deepEqual(complete, { type: 'VAULT_SIGNUP_COMPLETE', observedSteamID: '76561198000000001', observedAccountName: 'signed_fixture' });
  const count = f.requests.length; await f.tick();
  assert.equal(f.requests.length, count, 'Capture stops once Vault confirms completion');
});

test('signup completion waits when the login is missing, invalid, or conflicting', async () => {
  for (const page of [signedInPage(), signedInPage('petiole-cogent9y'), signedInPage('first_login', 'second_login')]) {
    const f = content('/', page); await flush(); f.allow();
    await f.tick();
    assert.equal(f.requests.some(message => message.type === 'VAULT_SIGNUP_COMPLETE'), false);
  }
  const repeated = content('/', signedInPage('same_login', 'same_login')); await flush(); repeated.allow();
  await repeated.tick();
  assert.equal(repeated.requests.find(message => message.type === 'VAULT_SIGNUP_COMPLETE')?.observedAccountName, 'same_login');
});
