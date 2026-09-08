'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { EventEmitter } = require('node:events');
const fs = require('node:fs');
const vm = require('node:vm');
const source = fs.readFileSync(require.resolve('../../Resources/TF2Utility/worker.cjs'), 'utf8');
const steamID = '76561198000000000';
const request = { operation: 'inspect', login: 'testaccount', password: 'test-only', steamID, code: 'ABCDE', relayPort: 23456 };
function run(t, configure = () => {}) {
  const lines = [], stdin = new EventEmitter(), input = new EventEmitter(), timers = new Set();
  let user, tf2;
  class Steam extends EventEmitter {
    constructor(options) { super(); user = this; this.options = options; this.playingState = { blocked: false }; this.steamID = { getSteamID64: () => steamID }; this.games = []; this.logons = []; }
    setOption(name, value) { this.options[name] = value; }
    logOn(value) { this.logons.push(value); configure(this, tf2); }
    gamesPlayed(...args) { this.games.push(args); }
    logOff() { this.loggedOff = true; }
  }
  class TF2 extends EventEmitter {
    constructor() { super(); tf2 = this; this.haveGCSession = true; this.backpackSlots = 300; this.premium = true; this.backpack = [{ id: '123', def_index: 5050 }]; this.used = []; }
    useItem(id) { this.used.push(id); }
  }
  const process = Object.assign(new EventEmitter(), {
    stdin, stdout: { write: line => { lines.push(JSON.parse(line)); } }, exit: () => {}
  });
  vm.runInNewContext(source, {
    require: name => name === 'steam-user' ? Steam : name === '@tf2autobot/tf2' ? TF2 : name === 'node:readline' ? { createInterface: () => input } : require('../../Resources/TF2Utility/engine.cjs'),
    process, setTimeout: (fn, delay) => { const id = setTimeout(fn, delay); timers.add(id); return id; }, clearTimeout
  });
  t.after(() => { for (const timer of timers) clearTimeout(timer); });
  return { user, tf2, lines, input, process, send: value => input.emit('line', JSON.stringify(value)), load: () => {
    user.emit('loggedOn'); tf2.emit('accountLoaded'); tf2.emit('backpackLoaded');
  }};
}
test('inspection logs into only the requested account, disables persistence, and never consumes an item', t => {
  const ctx = run(t); ctx.send(request); ctx.load();
  assert.equal(ctx.user.options.dataDirectory, null);
  assert.equal(ctx.user.options.autoRelogin, false);
  assert.equal(ctx.user.options.renewRefreshTokens, false);
  assert.equal(ctx.user.options.socksProxy, "socks5h://127.0.0.1:23456");
  assert.equal(new (require('../../Resources/TF2Utility/node_modules/socks-proxy-agent').SocksProxyAgent)(ctx.user.options.socksProxy).shouldLookup, false);
  assert.equal(ctx.user.logons.length, 1);
  assert.equal(ctx.user.logons[0].rememberPassword, false);
  assert.equal(JSON.stringify(ctx.user.games[0]), JSON.stringify([[440], false]));
  assert.equal(ctx.lines.at(-1).event, 'result');
  assert.equal(ctx.lines.at(-1).steamID, steamID);
  assert.deepEqual(ctx.tf2.used, []);
  assert.equal(JSON.stringify(ctx.lines).includes(request.password), false);
});
test('wrong account cannot launch TF2 or use an item', t => {
  const ctx = run(t, user => { user.steamID = { getSteamID64: () => '76561198000000001' }; });
  ctx.send({ ...request, operation: 'use', assetID: '123', expectedSlots: 300, confirm: true }); ctx.load();
  assert.equal(ctx.lines.at(-1).code, 'ACCOUNT_MISMATCH');
  assert.equal(ctx.user.games.some(([ids]) => ids.includes(440)), false);
  assert.deepEqual(ctx.tf2.used, []);
});
test('an active game elsewhere is not kicked', t => {
  const ctx = run(t, user => { user.playingState.blocked = true; }); ctx.send(request); ctx.load();
  assert.equal(ctx.lines.at(-1).code, 'GAME_RUNNING');
  assert.equal(ctx.user.games.some(([ids]) => ids.includes(440)), false);
});
test('unconfirmed consumption and second commands are rejected', t => {
  const ctx = run(t); ctx.send({ ...request, operation: 'use', assetID: '123', expectedSlots: 300 });
  assert.equal(ctx.lines.at(-1).code, 'INVALID_REQUEST');
  assert.equal(ctx.user.logons.length, 0);
  const second = run(t); second.send(request); second.send(request);
  assert.equal(second.lines.at(-1).code, 'INVALID_REQUEST');
  assert.equal(second.user.logons.length, 1);
});
test('used Guard codes require a fresh code; email guard stops explicitly', t => {
  const ctx = run(t); ctx.send(request);
  let received;
  ctx.user.emit('steamGuard', null, code => { received = code; }, true);
  assert.equal(ctx.lines.at(-1).waitForNext, true);
  ctx.send({ operation: 'guard', code: 'BCDFG' });
  assert.equal(received, 'BCDFG');
  ctx.user.emit('steamGuard', 'example.test', () => {}, false);
  assert.equal(ctx.lines.at(-1).code, 'EMAIL_GUARD');
});
test('Vault pipe closure logs off and discards the session', t => {
  const ctx = run(t); ctx.send(request); ctx.input.emit('close');
  assert.equal(ctx.lines.at(-1).code, 'CANCELLED');
  assert.equal(ctx.user.loggedOff, true);
});

test('missing or invalid relay ports cannot start a Steam login', t => {
  for (const relayPort of [undefined, 0, -1, 65536, '1234']) {
    const ctx = run(t); ctx.send({ ...request, relayPort });
    assert.equal(ctx.lines.at(-1).code, 'INVALID_REQUEST');
    assert.equal(ctx.user.logons.length, 0);
  }
});

test('readiness progress exposes only fixed phases, never account credentials', t => {
  const ctx = run(t); ctx.send(request);
  ctx.tf2.emit('connectedToGC'); ctx.load();
  const phases = ctx.lines.filter(line => line.event === 'progress').map(line => line.phase);
  assert.ok(phases.includes('gc_connected'));
  assert.ok(phases.includes('account_loaded'));
  assert.ok(phases.includes('backpack_loaded'));
  assert.equal(JSON.stringify(ctx.lines).includes(request.password), false);
  assert.equal(JSON.stringify(ctx.lines).includes(request.code), false);
});
