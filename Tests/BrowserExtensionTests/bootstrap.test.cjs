const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const swift = fs.readFileSync(path.join(__dirname, '../../Sources/VaultApp/AccountBrowserService.swift'), 'utf8');
const script = swift.split('<script>')[1].split('</script>')[0];
function run(readyAfter) {
  let now = Date.now(), calls = 0, destination;
  const timers = [], status = {}, button = {};
  const payload = { extensionId: 'a'.repeat(32), targetUrl: 'https://steamcommunity.com/login/home/', expiresAt: now + 120000 };
  const chrome = { runtime: { sendMessage(id, message, callback) {
    calls++;
    chrome.runtime.lastError = calls <= readyAfter ? { message: 'Could not establish connection. Receiving end does not exist.' } : undefined;
    callback(calls <= readyAfter ? undefined : { ok: true, captureReady: true, protocolVersion: 2 });
    chrome.runtime.lastError = undefined;
  } } };
  const location = { hash: '#' + encodeURIComponent(JSON.stringify(payload)), pathname: '/browser/capture', replace: url => destination = url };
  vm.runInNewContext(script, { chrome, document: { getElementById: id => id === 'status' ? status : button }, location, history: { replaceState() {} }, URL, JSON, Number, Date: { now: () => now }, setTimeout: (fn, delay) => timers.push({ fn, delay }) });
  for (let count = 0; timers.length && count < 100; count++) { const timer = timers.shift(); now += timer.delay; timer.fn(); }
  return { calls, destination, status, button, timers };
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
