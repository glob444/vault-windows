const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs'), vm = require('node:vm'), path = require('node:path');
const root = path.resolve(__dirname, '../../Resources/LoginAssist');
const flush = () => new Promise(resolve => setImmediate(resolve));

function worker() {
  const listeners = {}, storage = {}, calls = [], tabs = new Map([[1, 'https://store.steampowered.com/join/']]);
  const extensionID = 'a'.repeat(32), accountID = '00000000-0000-0000-0000-000000000001';
  let allowed = true;
  const chrome = {
    runtime: { id: extensionID, onMessage: { addListener: f => listeners.internal = f }, onMessageExternal: { addListener: f => listeners.external = f },
      sendNativeMessage: async (_host, request) => {
        calls.push(structuredClone(request));
        return allowed ? { ok: true, signup: true, accountID, expiresAt: Date.now() + 3600000, complete: request.action === 'signupComplete' } : { ok: false };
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
    fetch: () => { throw Error('Signup secrets must never use HTTP'); } });
  const prep = { type: 'VAULT_PREPARE_SIGNUP', protocolVersion: 2, purpose: 'signup', extensionId: extensionID,
    accountID, targetUrl: 'https://store.steampowered.com/join/', launchToken: 'A'.repeat(43) + '=', expiresAt: Date.now() + 120000 };
  const sender = (id = 1) => ({ id: extensionID, tab: { id, url: tabs.get(id) }, url: tabs.get(id), frameId: 0, documentId: 'fixture-document' });
  const external = { tab: { id: 1 }, url: 'http://127.0.0.1:8123/browser/capture', frameId: 0 };
  const send = (which, message, from) => new Promise(resolve => {
    if (listeners[which](message, from, resolve) === false) resolve({ ok: false });
  });
  return { storage, calls, tabs, prep, external, sender, send, lock: () => { allowed = false; } };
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

function content(pathname = '/join/') {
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
    return { ok: false };
  } } };
  const document = { getElementById: id => elements[id], addEventListener: (type, fn) => listeners[type] = fn,
    removeEventListener: type => delete listeners[type], createElement: () => { throw Error('No DOM writes'); } };
  vm.runInNewContext(fs.readFileSync(path.join(root, 'signup.js'), 'utf8'), { chrome, document,
    location: { origin: 'https://store.steampowered.com', pathname, hash: '' }, getComputedStyle: () => ({ visibility: 'visible' }),
    window: { addEventListener: (type, fn) => windows[type] = fn },
    VaultIdentity: { detectSignedInSteamId: () => null }, setInterval: fn => { timers.push(fn); return 1; }, clearInterval: () => {},
  });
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
