'use strict';
// A single operation, a private stdin/stdout pipe, and no stored session data.
const SteamUser = require('steam-user');
const TF2 = require('@tf2autobot/tf2');
const readline = require('node:readline');
const { snapshot, useExpanders, validBatch } = require('./engine.cjs');
const { deviceIdentity } = require('./identity.cjs');
// Port 443 only: most proxy plans pass no other Steam port, and a refused
// first server ends the run.
const user = new SteamUser({ dataDirectory: null, autoRelogin: false, enablePicsCache: false, renewRefreshTokens: false, webCompatibilityMode: true });
const tf2 = new TF2(user);
let request, finished = false, started = false, loggedOn = false, accountLoaded = false, backpackLoaded = false;
// `sent` is true only while a use is waiting for Steam's confirmation.
let guardCallback, guardAttempts = 0, sent = false, used = 0, usedSlots;
const emit = value => { if (!finished) process.stdout.write(JSON.stringify(value) + '\n'); };
function finish(value) {
  if (finished) return;
  emit(value); finished = true;
  try { user.gamesPlayed([]); user.logOff(); } catch {}
  // stdout is flushed before shutdown; the hard exit also closes retry timers.
  setTimeout(() => process.exit(value.event === 'result' ? 0 : 1), 150);
}
const fail = code => finish({ event: 'error', code: sent ? 'USE_UNCERTAIN' : code, ...(used ? { used, slots: usedSlots } : {}) });
let deadline = setTimeout(() => fail(!loggedOn ? 'TIMEOUT' : !tf2.haveGCSession ? 'GC_TIMEOUT' : !backpackLoaded ? 'BACKPACK_TIMEOUT' : !accountLoaded ? 'ACCOUNT_TIMEOUT' : 'TIMEOUT'), 90000);
process.on('SIGTERM', () => fail('CANCELLED'));
process.on('SIGINT', () => fail('CANCELLED'));
process.on('uncaughtException', () => fail('CONNECTION_FAILED'));
process.on('unhandledRejection', () => fail('CONNECTION_FAILED'));
user.on('error', error => {
  const codes = { 5: 'BAD_PASSWORD', 6: 'SIGNED_IN_ELSEWHERE', 63: 'EMAIL_GUARD', 84: 'RATE_LIMITED', 85: 'GUARD_REJECTED' };
  fail(codes[error.eresult] || 'CONNECTION_FAILED');
});
user.on('disconnected', () => { if (!finished) fail('CONNECTION_LOST'); });
user.on('playingState', blocked => { if (blocked) fail('GAME_RUNNING'); });
user.on('steamGuard', (domain, callback, lastCodeWrong) => {
  if (domain) return fail('EMAIL_GUARD');
  if (++guardAttempts > 2) return fail('GUARD_REJECTED');
  guardCallback = callback;
  emit({ event: 'guard', waitForNext: Boolean(lastCodeWrong) });
});
user.on('loggedOn', () => {
  if (finished) return;
  if (user.steamID?.getSteamID64() !== request.steamID) return fail('ACCOUNT_MISMATCH');
  if (user.playingState.blocked) return fail('GAME_RUNNING');
  loggedOn = true;
  emit({ event: 'progress', phase: 'backpack' });
  // Never force/kick another playing session.
  user.gamesPlayed([440], false);
});
tf2.on('disconnectedFromGC', () => { if (started && !finished) fail('GC_DISCONNECTED'); });
async function ready() {
  if (finished || started || !accountLoaded || !backpackLoaded || !tf2.haveGCSession) return;
  started = true;
  try {
    if (user.steamID?.getSteamID64() !== request.steamID) return fail('ACCOUNT_MISMATCH');
    if (user.playingState.blocked) return fail('GAME_RUNNING');
    let result;
    if (request.operation === 'inspect') result = snapshot(tf2, request.steamID);
    else {
      // Each use has its own 25-second confirmation limit; this bounds the batch.
      clearTimeout(deadline);
      deadline = setTimeout(() => fail('TIMEOUT'), request.assetIDs.length * 30000 + 5000);
      result = await useExpanders(tf2, request, {
        onSent: (index, total) => { sent = true; emit({ event: 'progress', phase: 'using', index, total }); },
        onUsed: (count, slots) => { sent = false; used = count; usedSlots = slots; emit({ event: 'progress', phase: 'used', used: count, slots }); }
      });
    }
    clearTimeout(deadline);
    finish({ event: 'result', ...result });
  } catch (error) {
    const allowed = ['BACKPACK_UNAVAILABLE','GC_DISCONNECTED','ITEM_UNAVAILABLE','MAX_CAPACITY','BACKPACK_CHANGED','USE_UNCERTAIN'];
    fail(allowed.includes(error.message) ? error.message : 'CONNECTION_FAILED');
  }
}
tf2.on('connectedToGC', () => { emit({ event: 'progress', phase: 'gc_connected' }); ready(); });
tf2.on('backpackLoaded', () => { backpackLoaded = true; emit({ event: 'progress', phase: 'backpack_loaded' }); ready(); });
tf2.on('accountLoaded', () => { accountLoaded = true; emit({ event: 'progress', phase: 'account_loaded' }); ready(); });
let inputBytes = 0;
process.stdin.on('data', chunk => { inputBytes += chunk.length; if (inputBytes > 32768) fail('INVALID_REQUEST'); });
const input = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
input.on('close', () => { if (!finished) fail('CANCELLED'); });
input.on('line', line => {
  if (finished) return;
  try {
    const value = JSON.parse(line);
    if (value.operation === 'guard' && guardCallback && /^[23456789BCDFGHJKMNPQRTVWXY]{5}$/.test(value.code)) {
      const callback = guardCallback; guardCallback = undefined; callback(value.code); return;
    }
    if (request || !Number.isInteger(value.relayPort) || value.relayPort < 1 || value.relayPort > 65535 || !['inspect','use'].includes(value.operation) ||
        !/^[A-Za-z0-9][A-Za-z0-9_]{0,63}$/.test(value.login) ||
        !/^7656119[0-9]{10}$/.test(value.steamID) || typeof value.password !== 'string' || !value.password.length || value.password.length > 4096 ||
        (value.operation === 'use' && (value.confirm !== true || !validBatch(value.assetIDs) || !Number.isSafeInteger(value.expectedSlots))))
      return fail('INVALID_REQUEST');
    request = { operation: value.operation, steamID: value.steamID, assetIDs: value.assetIDs, expectedSlots: value.expectedSlots };
    emit({ event: 'progress', phase: 'login' });
    user.setOption('socksProxy', `socks5h://127.0.0.1:${value.relayPort}`);
    user.logOn({ accountName: value.login, password: value.password, twoFactorCode: value.code, rememberPassword: false, ...deviceIdentity(value.steamID) });
    value.password = ''; value.code = '';
  } catch { fail('INVALID_REQUEST'); }
});
