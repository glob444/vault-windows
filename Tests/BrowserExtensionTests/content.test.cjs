const test = require('node:test');
const assert = require('node:assert/strict');
const vm = require('node:vm');
const fs = require('node:fs');
const path = require('node:path');
const source = fs.readFileSync(path.resolve(__dirname, '../../Resources/LoginAssist/capture.js'), 'utf8');
const flush = () => new Promise(resolve => setImmediate(resolve));
function fixture(pathname = '/dev/apikey', label = 'Key: ') {
  const requests = [];
  const immutable = object => new Proxy(Object.freeze(object), { set() { throw Error('A read-only capture attempted a DOM write'); } });
  const value = '0123456789ABCDEF0123456789ABCDEF';
  const paragraph = immutable({ textContent: label + value });
  const document = immutable({ visibilityState: 'visible', documentElement: immutable({}),
    createElement() { throw Error('Read-only capture must not create page elements'); },
    getElementById: () => null,
    querySelector: () => null,
    querySelectorAll: () => [paragraph],
    addEventListener() {}, removeEventListener() {},
  });
  const chrome = { runtime: { sendMessage: async message => {
    requests.push(message);
    return message.type === 'VAULT_CAPTURE_CONTEXT' ? { ok: true, steamid64: '76561198000000001', expiresAt: Date.now() + 3600000 } : { ok: true, outcome: 'saved' };
  } } };
  vm.runInNewContext(source, { chrome, document, location: { origin: 'https://steamcommunity.com', pathname, hash: '' },
    VaultIdentity: { detectSignedInSteamId: () => '76561198000000001' },
    window: { addEventListener() {} }, MutationObserver: class { observe() {} disconnect() {} },
    setInterval: () => 1, clearInterval() {}, Date });
  return { requests, value };
}
test('capture reads saved details without modifying the document or requesting credentials', async () => {
  const f = fixture(); await flush();
  assert.deepEqual(f.requests.map(request => request.type), ['VAULT_CAPTURE_CONTEXT', 'VAULT_CAPTURE']);
  assert.equal(f.requests[1].value, f.value);
});
test('localized API key labels are captured', async () => {
  for (const label of ['Schlüssel: ', 'Clé : ', 'Ключ: ', 'Anahtar: ']) {
    const f = fixture('/dev/apikey', label); await flush();
    assert.equal(f.requests[1]?.value, f.value, label);
  }
});
test('login pages are untouched and do not request any capability', async () => {
  const f = fixture('/login/home/'); await flush();
  assert.equal(f.requests.length, 0);
});
