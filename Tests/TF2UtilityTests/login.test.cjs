'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { EventEmitter } = require('node:events');
const fs = require('node:fs'), vm = require('node:vm');
const source = fs.readFileSync(require.resolve('../../Resources/TF2Utility/login.cjs'), 'utf8');
const steamID = '76561198000000000';
const { deviceIdentity } = require('../../Resources/TF2Utility/identity.cjs');
const request = { operation: 'login', login: 'testaccount', password: 'synthetic-password', code: 'BCDFG', steamID, relayPort: 23456 };
function run() {
  const lines = [], timers = [], stdin = new EventEmitter();
  let user;
  class Steam extends EventEmitter {
    constructor(options) { super(); user = this; this.options = options; this.steamID = { getSteamID64: () => steamID }; this.logons = []; }
    logOn(value) { this.logons.push(value); }
    logOff() { this.loggedOff = true; }
  }
  const process = Object.assign(new EventEmitter(), { stdin, stdout: { write: line => lines.push(JSON.parse(line)) }, exit: () => {} });
  vm.runInNewContext(source, { require: name => name === 'steam-user' ? Steam : name === './identity.cjs' ? require('../../Resources/TF2Utility/identity.cjs') : require(name), process, Buffer,
    setTimeout: (fn, delay) => { const timer = {fn, delay}; timers.push(timer); return timer; }, clearTimeout: () => {} });
  return { lines, timers, process, get user() { return user; }, send: value => stdin.emit('data', Buffer.from(JSON.stringify(value)+'\n')) };
}
test('login waits for token and verified account in either event order, with no persistence or renewal', () => {
  for (const first of ['refreshToken', 'loggedOn']) {
    const ctx = run(); ctx.send(request);
    assert.equal(ctx.user.options.dataDirectory, null);
    for (const flag of ['autoRelogin', 'enablePicsCache', 'renewRefreshTokens']) assert.equal(ctx.user.options[flag], false);
    assert.equal(ctx.user.options.socksProxy, 'socks5h://127.0.0.1:23456');
    assert.equal(ctx.user.options.webCompatibilityMode, true, 'only port-443 Steam servers, which proxy plans let through');
  assert.equal(new (require('../../Resources/TF2Utility/node_modules/socks-proxy-agent').SocksProxyAgent)(ctx.user.options.socksProxy).shouldLookup, false);
    assert.equal(ctx.user.logons[0].rememberPassword, false);
    assert.deepEqual({...ctx.user.logons[0], accountName: 0, password: 0, twoFactorCode: 0, rememberPassword: 0}, {accountName: 0, password: 0, twoFactorCode: 0, rememberPassword: 0, ...deviceIdentity(steamID)});
    assert.equal(ctx.user.logons[0].twoFactorCode, request.code);
    ctx.user.emit(first, 'synthetic.token.signature');
    assert.equal(ctx.lines.length, 0);
    ctx.user.emit(first === 'loggedOn' ? 'refreshToken' : 'loggedOn', 'synthetic.token.signature');
    assert.deepEqual(ctx.lines, [{event:'result',refreshToken:'synthetic.token.signature'}]);
    assert.equal(ctx.user.loggedOff, true);
    ctx.user.emit('error', {eresult:5});
    assert.equal(ctx.lines.length, 1);
  }
});
test('wrong account never releases a token', () => {
  const ctx = run(); ctx.send(request); ctx.user.emit('refreshToken', 'synthetic.token.signature');
  ctx.user.steamID = {getSteamID64: () => '76561198000000001'}; ctx.user.emit('loggedOn');
  assert.deepEqual(ctx.lines, [{event:'error',code:'ACCOUNT_MISMATCH'}]);
});
test('email or fresh-code challenges fail without sending or retrying a code', () => {
  for (const domain of ['example.test', null]) {
    const ctx = run(); ctx.send(request); let called = false;
    ctx.user.emit('steamGuard', domain, () => {called = true;});
    assert.equal(called, false);
    assert.equal(ctx.lines[0].code, domain ? 'EMAIL_GUARD' : 'GUARD_REJECTED');
    assert.equal(JSON.stringify(ctx.lines).includes('example.test'), false);
  }
});
test('invalid, oversized and duplicate commands cannot create extra logins', () => {
  for (const change of [{relayPort:0},{relayPort:'1234'},{relayPort:65536},{code:'wrong!'},{password:''},{steamID:'other'},{operation:'inspect'}]) {
    const ctx = run(); ctx.send({...request,...change}); assert.equal(ctx.user, undefined); assert.equal(ctx.lines[0].code,'INVALID_REQUEST');
  }
  const huge = run(); huge.process.stdin.emit('data', Buffer.alloc(32769, 32)); assert.equal(huge.lines[0].code,'INVALID_REQUEST');
  const twice = run(); twice.send(request); twice.send(request); assert.equal(twice.user.logons.length,1); assert.equal(twice.lines[0].code,'INVALID_REQUEST');
});
test('deadline, pipe closure and unknown errors disclose only fixed codes', () => {
  const timeout = run(); timeout.send(request); timeout.timers.find(t=>t.delay===90000).fn(); assert.equal(timeout.lines[0].code,'TIMEOUT');
  const closed = run(); closed.send(request); closed.process.stdin.emit('end'); assert.equal(closed.lines[0].code,'CANCELLED');
  const error = run(); error.send(request); error.user.emit('error',{message:request.password,eresult:9999}); assert.deepEqual(error.lines,[{event:'error',code:'CONNECTION_FAILED'}]);
});
