'use strict';
// One client login, private pipes, no cache or saved session.
const SteamUser = require('steam-user');
const { deviceIdentity } = require('./identity.cjs');
let user, expectedID, refreshToken, loggedOn = false, started = false, finished = false;
let pending = Buffer.alloc(0), inputBytes = 0;
const deadline = setTimeout(() => fail('TIMEOUT'), 90000);
function finish(value) {
  if (finished) return;
  finished = true;
  clearTimeout(deadline);
  const exitCode = value.event === 'result' ? 0 : 1;
  process.stdout.write(JSON.stringify(value) + '\n');
  refreshToken = undefined;
  pending.fill(0); pending = Buffer.alloc(0);
  try { user?.logOff(); } catch {}
  setTimeout(() => process.exit(exitCode), 150);
}
const fail = code => finish({event:'error',code});
function ready() {
  if (finished || !loggedOn || !refreshToken) return;
  if (user.steamID?.getSteamID64() !== expectedID) return fail('ACCOUNT_MISMATCH');
  finish({event:'result',refreshToken});
}
process.on('SIGTERM', () => fail('CANCELLED'));
process.on('SIGINT', () => fail('CANCELLED'));
process.on('uncaughtException', () => fail('CONNECTION_FAILED'));
process.on('unhandledRejection', () => fail('CONNECTION_FAILED'));
process.stdin.on('end', () => { if (!finished) fail('CANCELLED'); });
process.stdin.on('error', () => fail('CANCELLED'));
process.stdin.on('data', chunk => {
  if (finished) return;
  inputBytes += chunk.length;
  if (inputBytes > 32768) { chunk.fill(0); return fail('INVALID_REQUEST'); }
  const combined = Buffer.concat([pending, chunk]);
  pending.fill(0); chunk.fill(0); pending = combined;
  const end = pending.indexOf(10);
  if (end < 0) return;
  if (started || end !== pending.length - 1) return fail('INVALID_REQUEST');
  let value;
  try {
    value = JSON.parse(pending.subarray(0,end).toString('utf8'));
    pending.fill(0); pending = Buffer.alloc(0);
    if (!value || value.operation !== 'login' || !Number.isInteger(value.relayPort) || value.relayPort < 1 || value.relayPort > 65535 ||
        typeof value.login !== 'string' || !/^[A-Za-z0-9][A-Za-z0-9_]{0,63}$/.test(value.login) ||
        typeof value.steamID !== 'string' || !/^7656119[0-9]{10}$/.test(value.steamID) ||
        typeof value.password !== 'string' || !value.password.length || value.password.length > 4096 ||
        typeof value.code !== 'string' || !/^[23456789BCDFGHJKMNPQRTVWXY]{5}$/.test(value.code)) return fail('INVALID_REQUEST');
    started = true; expectedID = value.steamID;
    // Port 443 only: most proxy plans pass no other Steam port.
    user = new SteamUser({dataDirectory:null, autoRelogin:false, enablePicsCache:false, renewRefreshTokens:false, webCompatibilityMode:true,
      socksProxy:`socks5h://127.0.0.1:${value.relayPort}`});
    user.on('error', error => {
      const codes = {5:'BAD_PASSWORD',6:'SIGNED_IN_ELSEWHERE',63:'EMAIL_GUARD',84:'RATE_LIMITED',85:'GUARD_REJECTED'};
      fail(codes[error.eresult] || 'CONNECTION_FAILED');
    });
    user.on('disconnected', () => { if (!finished) fail('CONNECTION_LOST'); });
    user.on('steamGuard', domain => fail(domain ? 'EMAIL_GUARD' : 'GUARD_REJECTED'));
    user.on('refreshToken', token => {
      if (finished) return;
      if (typeof token !== 'string' || !token.length || token.length > 16384 || !/^[A-Za-z0-9_.-]+$/.test(token)) return fail('CONNECTION_FAILED');
      refreshToken = token; ready();
    });
    user.on('loggedOn', () => {
      if (finished) return;
      if (user.steamID?.getSteamID64() !== expectedID) return fail('ACCOUNT_MISMATCH');
      loggedOn = true; ready();
    });
    user.logOn({accountName:value.login, password:value.password, twoFactorCode:value.code, rememberPassword:false, ...deviceIdentity(value.steamID)});
  } catch { fail(started ? 'CONNECTION_FAILED' : 'INVALID_REQUEST'); }
  finally { if (value && typeof value === 'object') { value.password = ''; value.code = ''; } }
});
