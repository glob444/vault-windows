const test = require('node:test');
const assert = require('node:assert/strict');
const vm = require('node:vm');
const fs = require('node:fs');
const path = require('node:path');
const source = fs.readFileSync(path.resolve(__dirname, '../../Resources/LoginAssist/backpack.js'), 'utf8');
const flush = () => new Promise(resolve => setImmediate(resolve));
function fixture(configure = () => {}) {
  const requests = [], callbacks = [];
  const state = { id: '76561198000000001', expected: '76561198000000001', duplicate: false, readonly: true,
    api: 'a'.repeat(24), token: 'b'.repeat(24), fail: false, visible: 'visible', links: [], session: null };
  const location = { origin: 'https://next.backpack.tf', pathname: '/account/api-access', search: '', hash: '', href: 'https://next.backpack.tf/account/api-access' };
  const immutable = value => new Proxy(value, { set() { throw Error('DOM write'); } });
  const headings = Object.entries({ 'API Key': 'api', 'Access Token': 'token' }).map(([label, field]) => immutable({
    textContent: label, closest(selector) { assert.equal(selector, '.card'); return immutable({ querySelectorAll(selector) {
      assert.equal(selector, '.card__content input[readonly]'); return state.readonly ? [immutable({ value: state[field] })] : [];
    } }); },
  }));
  const document = immutable({ documentElement: {}, get visibilityState() { return state.visible; },
    querySelectorAll(selector) {
      if (selector === '.primary-nav .nav-user__wrapper__info') return [immutable({ textContent: state.id ? `(${state.id}) User` : 'playful.name User' })];
      if (selector === '.primary-nav .nav-user a[href]') return state.links.map(href => immutable({ getAttribute: () => href }));
      if (selector === '#content .card__header__title > span:first-child') return state.duplicate ? [...headings, headings[0]] : headings;
      throw Error('Unexpected selector');
    }, createElement() { throw Error('DOM write'); },
  });
  configure({ state, location });
  vm.runInNewContext(source, { location, document, URL, Map, Set, Date, Math,
    localStorage: { getItem(key) { assert.equal(key, 'auth._token.local'); return state.session; } },
    chrome: { runtime: { sendMessage: async message => {
      requests.push(message);
      if (state.fail) return { ok: false };
      return message.type === 'VAULT_CAPTURE_CONTEXT' ? { ok: true, steamid64: state.expected } : { ok: true };
    } } }, window: { addEventListener() {} },
    MutationObserver: class { constructor(f) { callbacks.push(f); } observe() {} disconnect() {} },
    setInterval: f => { callbacks.push(f); return 1; }, clearInterval() {},
    fetch() { throw Error('Capture must not request anything from the site'); },
  });
  return { state, location, requests, tick: async () => { callbacks.forEach(f => f()); await flush(); } };
}
test('both existing credentials are identified by labels, captured independently and deduplicated', async () => {
  const f = fixture(); await flush();
  const saved = f.requests.filter(m => m.type === 'VAULT_CAPTURE');
  assert.deepEqual(saved.map(m => m.detail), ['backpackAPIKey', 'backpackAccessToken']);
  assert.deepEqual(saved.map(m => m.value), [f.state.api, f.state.token]);
  await f.tick(); assert.equal(f.requests.length, 4);
});
test('wrong account, ambiguous labels, editable fields and wrong origins cannot save', async () => {
  for (const change of [f => f.state.expected = '76561198000000002', f => f.state.id = '',
    f => f.state.readonly = false, f => f.location.origin = 'https://next.backpack.tf.evil.test',
    f => f.location.pathname = '/profiles/76561198000000001', f => f.location.search = '?token=fixture']) {
    const f = fixture(change); await flush();
    assert.equal(f.requests.filter(m => m.type === 'VAULT_CAPTURE').length, 0);
  }
  const f = fixture(f => f.state.duplicate = true); await flush();
  assert.equal(f.requests.filter(m => m.type === 'VAULT_CAPTURE' && m.detail === 'backpackAPIKey').length, 0);
});
test('SPA navigation into API Access captures without a page reload', async () => {
  const f = fixture(); await flush(); f.requests.length = 0;
  f.location.pathname = '/'; f.state.api = 'c'.repeat(24); await f.tick(); assert.equal(f.requests.length, 0);
  f.location.pathname = '/account/api-access'; await f.tick();
  assert.equal(f.requests.filter(m => m.type === 'VAULT_CAPTURE').length, 1);
});
test('named accounts wait for a unique same-origin profile link in the account menu', async () => {
  const f = fixture(f => { f.state.id = ''; }); await flush();
  assert.equal(f.requests.length, 0);
  f.state.links = ['/profiles/76561198000000001', '/profiles/76561198000000001/user'];
  await f.tick();
  assert.equal(f.requests.filter(m => m.type === 'VAULT_CAPTURE').length, 2);
  for (const links of [['https://evil.test/profiles/76561198000000001'], ['/profiles/76561198000000001', '/profiles/76561198000000002']]) {
    const blocked = fixture(f => { f.state.id = ''; f.state.links = links; }); await flush();
    assert.equal(blocked.requests.length, 0);
  }
});
test('named accounts are identified by the site session without opening the account menu', async () => {
  const session = `Bearer ${'d'.repeat(24)}_76561198000000001`;
  const f = fixture(f => { f.state.id = ''; f.state.session = session; }); await flush();
  const saved = f.requests.filter(m => m.type === 'VAULT_CAPTURE');
  assert.deepEqual(saved.map(m => m.detail), ['backpackAPIKey', 'backpackAccessToken']);
  assert.ok(f.requests.every(m => m.observedSteamid64 === '76561198000000001' && !JSON.stringify(m).includes('d'.repeat(24))));
});
test('the site session cannot override a different account or save when malformed', async () => {
  const other = `Bearer ${'d'.repeat(24)}_76561198000000002`;
  for (const change of [f => f.state.session = other,
    f => { f.state.id = ''; f.state.session = other; f.state.links = ['/profiles/76561198000000001']; },
    f => { f.state.id = ''; f.state.session = other; f.state.expected = '76561198000000001'; }]) {
    const f = fixture(change); await flush();
    assert.equal(f.requests.filter(m => m.type === 'VAULT_CAPTURE').length, 0);
  }
  for (const session of ['false', '76561198000000001', `${'d'.repeat(24)}_76561198000000001`,
    `Bearer ${'d'.repeat(24)}_76561198000000001x`, `Bearer ${'d'.repeat(24)}_7656119800000000`, `Bearer _76561198000000001`]) {
    const f = fixture(f => { f.state.id = ''; f.state.session = session; }); await flush();
    assert.equal(f.requests.length, 0, session);
  }
});
