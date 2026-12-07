const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const swift = fs.readFileSync(path.join(__dirname, '../../Sources/VaultApp/AccountBrowserService.swift'), 'utf8');
const script = swift.split('<script>')[1].split('</script>')[0];
// `brandAfter`: the browser starts reporting the Google Chrome brand this many ms after the page opens.
function run(readyAfter, targetUrl = 'https://steamcommunity.com/login/home/', brandAfter) {
  let now = Date.now(), calls = 0, destination, left;
  const start = now;
  const timers = [], status = {}, button = {};
  const payload = { extensionId: 'a'.repeat(32), targetUrl, expiresAt: now + 120000, brand: brandAfter !== undefined };
  const navigator = { userAgentData: { get brands() { return [{ brand: 'Chromium' }, ...(now - start >= brandAfter ? [{ brand: 'Google Chrome' }] : [])]; } } };
  const chrome = { runtime: { sendMessage(id, message, callback) {
    calls++;
    chrome.runtime.lastError = calls <= readyAfter ? { message: 'Could not establish connection. Receiving end does not exist.' } : undefined;
    callback(calls <= readyAfter ? undefined : { ok: true, captureReady: true, protocolVersion: 2 });
    chrome.runtime.lastError = undefined;
  } } };
  const location = { hash: '#' + encodeURIComponent(JSON.stringify(payload)), pathname: '/browser/capture', replace: url => { destination = url; left = now - start; } };
  vm.runInNewContext(script, { chrome, navigator, document: { getElementById: id => id === 'status' ? status : button }, location, history: { replaceState() {} }, URL, JSON, Number, Date: { now: () => now }, setTimeout: (fn, delay) => timers.push({ fn, delay }) });
  for (let count = 0; timers.length && count < 400; count++) { const timer = timers.shift(); now += timer.delay; timer.fn(); }
  return { calls, destination, left, status, button, timers };
}
test('bootstrap waits for Chrome to register the extension instead of failing once', () => {
  const result = run(3);
  assert.equal(result.calls, 4);
  assert.equal(result.destination, 'https://steamcommunity.com/login/home/');
  assert.equal(result.button.hidden, undefined);
});
test('bootstrap connection retries stop after a bounded wait', () => {
  const result = run(Infinity);
  assert.equal(result.destination, undefined);
  assert.equal(result.button.hidden, false);
  assert.equal(result.calls, 48);
  assert.equal(result.timers.length, 0);
});
test('backpack shortcut allows only its exact account API destination', () => {
  const page = 'https://next.backpack.tf/account/api-access';
  assert.equal(run(0, page).destination, page);
  for (const target of [page + '?x=1', page + '#x', page + '/other', page.replace('next.backpack.tf', 'evil.backpack.tf')]) {
    const result = run(0, target);
    assert.equal(result.destination, undefined);
    assert.equal(result.calls, 0);
  }
});
test('bootstrap leaves for Steam only once the browser reports the Google Chrome brand', () => {
  const page = 'https://steamcommunity.com/login/home/';
  assert.equal(run(0, page).left, 0);
  assert.equal(run(0, page, 0).left, 0);
  const waited = run(0, page, 140);
  assert.equal(waited.destination, page);
  assert.ok(waited.left >= 140 && waited.left <= 175, String(waited.left));
  // A browser that never reports it still opens the page, three seconds later.
  const never = run(0, page, Infinity);
  assert.equal(never.destination, page);
  assert.equal(never.left, 3000);
  assert.equal(never.timers.length, 0);
});
