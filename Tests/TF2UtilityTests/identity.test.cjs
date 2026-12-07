'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs'), os = require('node:os');
const root = '../../Resources/TF2Utility/';
const { deviceIdentity } = require(root + 'identity.cjs');
const ids = Array.from({ length: 2000 }, (_, i) => String(76561198000000000n + BigInt(i * 7919)));
test('each account has its own stable device name and session address', () => {
  const first = deviceIdentity(ids[0]);
  assert.deepEqual(deviceIdentity(ids[0]), first);
  const seen = ids.map(id => deviceIdentity(id));
  assert.equal(new Set(seen.map(v => v.machineName)).size, ids.length);
  assert.ok(new Set(seen.map(v => v.logonID)).size > ids.length - 3);
  for (const value of seen) {
    assert.match(value.machineName, /^DESKTOP-[A-Z0-9]{7}$/);
    // The exact form steam-user converts the way a Steam client hides its LAN address.
    assert.match(value.logonID, /^\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}$/);
    const [a, b, c, d] = value.logonID.split('.').map(Number);
    assert.equal(a, 10);
    assert.ok(b >= 1 && b <= 254 && c <= 255 && d >= 2 && d <= 254, value.logonID);
    assert.equal(value.clientOS, 20);
  }
});
test('nothing comes from this Mac, and both helpers use the same identity', () => {
  const source = fs.readFileSync(require.resolve(root + 'identity.cjs'), 'utf8');
  assert.equal(/require\((?!'node:crypto'\))/.test(source), false);
  assert.equal(/hostname|process\.|os\./.test(source.replace(/\/\/.*$/gm, '')), false);
  const { getSpoofedHostname } = require(root + 'node_modules/steam-session/dist/helpers.js');
  assert.notEqual(deviceIdentity(ids[0]).machineName, getSpoofedHostname());
  assert.equal(os.hostname().length > 0, true);
  for (const file of ['worker.cjs', 'login.cjs']) {
    const helper = fs.readFileSync(require.resolve(root + file), 'utf8');
    assert.equal(helper.includes('...deviceIdentity(value.steamID)'), true, file);
    assert.equal(/0x5641554c|logonID\s*:/.test(helper), false, file);
  }
});
// Encodes the logon message only; nothing here connects to Steam.
test('the logon message carries the name, Windows 11 and the hidden address', () => {
  const StdLib = require(root + 'node_modules/@doctormckay/stdlib');
  const Schema = require(root + 'node_modules/steam-user/protobufs/generated/_load.js');
  const logon = fs.readFileSync(require.resolve(root + 'node_modules/steam-user/components/09-logon.js'), 'utf8');
  const mask = Number(logon.match(/PRIVATE_IP_OBFUSCATION_MASK = (0x[0-9a-f]+);/)[1]);
  for (const part of ['details.machineName', 'details.clientOS', 'stringToInt(logonId) ^ PRIVATE_IP_OBFUSCATION_MASK']) assert.equal(logon.includes(part), true, part);
  assert.equal(require(root + 'node_modules/steam-user/enums/EOSType.js').Win11, 20);
  for (const id of ids.slice(0, 50)) {
    const value = deviceIdentity(id);
    const sent = StdLib.IPv4.stringToInt(value.logonID) ^ mask;
    const decoded = Schema.CMsgClientLogon.decode(Schema.CMsgClientLogon.encode({
      obfuscated_private_ip: { v4: sent }, machine_name: value.machineName, client_os_type: value.clientOS }).finish());
    assert.equal(StdLib.IPv4.intToString((decoded.obfuscated_private_ip.v4 ^ mask) >>> 0), value.logonID);
    assert.equal(decoded.machine_name, value.machineName);
    assert.equal(decoded.client_os_type, 20);
  }
});
