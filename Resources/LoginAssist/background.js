'use strict';
// Page capture remains write-only. Receipts and credentials use the native host;
// receipt values go only to the extension popup and never into browser storage.
const KEY = 'vaultReadOnlyCapture';
const LAUNCH_KEY = 'vaultAutomaticLogin';
const SIGNUP_KEY = 'vaultSteamSignup';
const DETAILS = ['tradeURL', 'apiKey', 'profileURL', 'walletCode', 'gameKey', 'backpackAPIKey', 'backpackAccessToken'];
const DETAIL_LABELS = { tradeURL: 'Trade URL', apiKey: 'API key', profileURL: 'Profile URL', walletCode: 'Wallet code', gameKey: 'Game key', backpackAPIKey: 'backpack.tf API key', backpackAccessToken: 'backpack.tf access token' };
let queue = Promise.resolve();
const serialize = operation => {
  const result = queue.then(operation, operation);
  queue = result.catch(() => {});
  return result;
};
const read = async () => (await chrome.storage.session.get(KEY))[KEY];
const write = capture => chrome.storage.session.set({ [KEY]: capture });
function steamPage(value) {
  try { const u = new URL(value); return u.protocol === 'https:' && !u.port && !u.username && !u.password && ['steamcommunity.com', 'store.steampowered.com'].includes(u.hostname); } catch { return false; }
}
function backpackPage(value) {
  try { const u = new URL(value); return u.protocol === 'https:' && !u.port && !u.username && !u.password &&
    ['backpack.tf', 'next.backpack.tf'].includes(u.hostname) && /^\/account\/api-access\/?$/.test(u.pathname) && !u.search && !u.hash; } catch { return false; }
}
const launchPage = value => steamPage(value) || backpackPage(value);
function launchFragmentMatches(hash, message) {
  if (!hash) return true;
  try {
    const payload = JSON.parse(decodeURIComponent(hash.slice(1)));
    return ['protocolVersion', 'purpose', 'nonce', 'extensionId', 'accountID', 'accountName', 'steamid64', 'targetUrl', 'endpoint', 'token', 'launchToken', 'expiresAt']
      .every(key => payload[key] === message[key]) && JSON.stringify(payload.selected) === JSON.stringify(message.selected);
  } catch { return false; }
}
function validPreparation(message, sender) {
  try {
    const from = new URL(sender.url), endpoint = new URL(message.endpoint);
    return sender.tab?.id !== undefined && (sender.frameId ?? 0) === 0 && message.type === 'VAULT_PREPARE' && message.protocolVersion === 2 &&
      from.protocol === 'http:' && from.hostname === '127.0.0.1' && !from.username && !from.password &&
      from.pathname === '/browser/capture' && !from.search && launchFragmentMatches(from.hash, message) &&
      endpoint.origin === from.origin && endpoint.pathname === '/api/browser/capture' && !endpoint.search && !endpoint.hash && !endpoint.username && !endpoint.password &&
      message.extensionId === chrome.runtime.id && /^[A-Za-z0-9_-]{43}$/.test(message.token) &&
      /^[A-Za-z0-9_]{1,64}$/.test(message.accountName) && /^7656119\d{10}$/.test(message.steamid64) &&
      /^[0-9a-f-]{36}$/i.test(message.accountID) && launchPage(message.targetUrl) &&
      Number.isFinite(message.expiresAt) && message.expiresAt > Date.now() && message.expiresAt <= Date.now() + 8 * 3600000 &&
      Array.isArray(message.selected) && message.selected.length > 0 && message.selected.length <= DETAILS.length && message.selected.every(detail => DETAILS.includes(detail));
  } catch { return false; }
}
chrome.runtime.onMessageExternal.addListener((message, sender, respond) => {
  if (message?.type === 'VAULT_PREPARE_SIGNUP') {
    serialize(() => prepareSignup(message, sender)).then(respond).catch(() => respond({ ok: false }));
    return true;
  }
  if (message?.type === 'VAULT_PREPARE_LOGIN') {
    serialize(() => prepareLaunch(message, sender)).then(respond).catch(() => respond({ ok: false }));
    return true;
  }
  if (message?.type === 'VAULT_OPEN_PASSWORDS') {
    try {
      const from = new URL(sender.url);
      if (!sender.tab || (sender.frameId ?? 0) !== 0 || message.protocolVersion !== 2 || message.purpose !== 'passwords' ||
          message.extensionId !== chrome.runtime.id || message.targetUrl !== 'chrome://password-manager/passwords' ||
          !/^[0-9a-f-]{36}$/i.test(message.nonce) || !Number.isFinite(message.expiresAt) || message.expiresAt <= Date.now() || message.expiresAt > Date.now() + 120000 ||
          from.protocol !== 'http:' || from.hostname !== '127.0.0.1' || from.username || from.password || from.search ||
          from.pathname !== '/browser/capture' || !launchFragmentMatches(from.hash, message)) { respond({ ok: false }); return false; }
      // Open Chrome's own UI; this never reads passwords or fills a Steam form.
      chrome.tabs.update(sender.tab.id, { url: 'chrome://password-manager/passwords' })
        .then(() => respond({ ok: true, protocolVersion: 2 })).catch(() => respond({ ok: false }));
      return true;
    } catch { respond({ ok: false }); return false; }
  }
  if (!validPreparation(message, sender)) { respond({ ok: false }); return false; }
  serialize(async () => {
    // Explicit fields prevent legacy login grants or unexpected values entering storage.
    await write({ accountID: message.accountID, accountName: message.accountName, steamid64: message.steamid64,
      targetUrl: message.targetUrl, endpoint: message.endpoint, token: message.token, expiresAt: message.expiresAt, selected: message.selected });
    return { ok: true, captureReady: true, protocolVersion: 2 };
  }).then(respond).catch(() => respond({ ok: false }));
  return true;
});
function captureDetail(page) {
  if (!steamPage(page)) return null;
  const url = new URL(page);
  if (url.hash) return null;
  if (url.hostname === 'store.steampowered.com' && /^\/account\/redeemwalletcode\/?$/.test(url.pathname)) return 'walletCode';
  if (url.hostname === 'store.steampowered.com' && /^\/account\/registerkey\/?$/.test(url.pathname)) return 'gameKey';
  if (url.hostname !== 'steamcommunity.com') return null;
  if (/^\/dev\/apikey\/?$/.test(url.pathname)) return 'apiKey';
  if (/^\/(my|profiles\/\d{17}|id\/[A-Za-z0-9_-]+)\/tradeoffers\/privacy\/?$/.test(url.pathname)) return 'tradeURL';
  if (/^\/(my|profiles\/\d{17}|id\/[A-Za-z0-9_-]+)\/?$/.test(url.pathname)) return 'profileURL';
  return null;
}
async function post(pending, page, detail, fields, status = false) {
  const response = await fetch(pending.endpoint + (status ? '/status' : ''), {
    method: 'POST', credentials: 'omit', cache: 'no-store', redirect: 'error', signal: AbortSignal.timeout(5000),
    headers: { 'content-type': 'application/json' },
    body: JSON.stringify({ token: pending.token, accountID: pending.accountID, accountName: pending.accountName,
      steamid64: pending.steamid64, targetUrl: pending.targetUrl, pageUrl: page, detail, ...fields }),
  });
  const result = await response.json();
  return response.ok ? result : { ok: false };
}
async function captureBadge(tabID, detail, accountName, outcome) {
  const success = ['saved', 'alreadySaved'].includes(outcome);
  try {
    await chrome.action.setBadgeBackgroundColor({ tabId: tabID, color: success ? '#217a55' : '#986117' });
    await chrome.action.setBadgeText({ tabId: tabID, text: success ? '✓' : '!' });
    const label = { saved: 'saved', alreadySaved: 'already saved', kept: 'existing value kept', conflict: 'needs review',
      unconfirmed: 'not confirmed', wrongAccount: 'account mismatch', failed: 'save failed' }[outcome] || 'needs attention';
    await chrome.action.setTitle({ tabId: tabID, title: `${DETAIL_LABELS[detail]} · ${label} · ${accountName}\nOpen Vault to review` });
  } catch { /* A closed tab must not turn a completed save into a retry. */ }
}
async function handle(message, sender) {
  const pending = await read();
  if (!pending || pending.expiresAt <= Date.now()) return { ok: false };
  const page = sender.url;
  const detail = backpackPage(page) && ['backpackAPIKey', 'backpackAccessToken'].includes(message.detail)
    ? message.detail : captureDetail(page);
  const tab = await chrome.tabs.get(sender.tab.id);
  if (tab.url !== page || sender.tab.url !== page || !detail || !pending.selected.includes(detail)) return { ok: false };
  const observed = message.observedSteamid64;
  if (message.type === 'VAULT_CAPTURE_CONTEXT') {
    const status = observed === pending.steamid64 ? 'ready' : observed ? 'wrongAccount' : 'signedOut';
    const result = await post(pending, page, detail, { status, observedSteamid64: observed || '' }, true);
    if (status === 'wrongAccount' && result.ok) await captureBadge(tab.id, detail, pending.accountName, status);
    if (status !== 'ready' || !result.ok || (await chrome.tabs.get(sender.tab.id)).url !== page) return { ok: false };
    return { ok: true, steamid64: pending.steamid64, expiresAt: pending.expiresAt };
  }
  if (observed !== pending.steamid64 || message.detail !== detail) return { ok: false };
  if (message.type === 'VAULT_CAPTURE_STATUS') {
    if (message.status !== 'unconfirmed' || !['walletCode', 'gameKey'].includes(detail)) return { ok: false };
    const result = await post(pending, page, detail, { status: 'unconfirmed', observedSteamid64: observed }, true);
    if (result.ok) await captureBadge(tab.id, detail, pending.accountName, 'unconfirmed');
    return result;
  }
  if (typeof message.value !== 'string' || !message.value || message.value.length > 1000) return { ok: false };
  const isRedemption = ['walletCode', 'gameKey'].includes(detail);
  if (isRedemption && message.redemptionConfirmed !== true) return { ok: false };
  const result = await post(pending, page, detail, { observedSteamid64: observed, value: message.value,
    redemptionConfirmed: isRedemption && message.redemptionConfirmed === true });
  if ((await chrome.tabs.get(sender.tab.id)).url !== page) return { ok: false };
  await captureBadge(tab.id, detail, pending.accountName, result.ok ? result.outcome : 'failed');
  return { ok: result.ok === true, outcome: result.outcome };
}
chrome.runtime.onMessage.addListener((message, sender, respond) => {
  if (['VAULT_SIGNUP_CONTEXT', 'VAULT_SIGNUP_CAPTURE', 'VAULT_SIGNUP_COMPLETE'].includes(message?.type)) {
    if (sender.id !== chrome.runtime.id || !sender.tab || sender.frameId !== 0 || !sender.documentId || !steamPage(sender.url)) return false;
    serialize(() => signupMessage(message, sender)).then(respond).catch(() => respond({ ok: false }));
    return true;
  }
  if (['VAULT_PASSWORD_CONTEXT', 'VAULT_PASSWORD_FILL', 'VAULT_CAPTURE_RECEIPTS'].includes(message?.type)) return handlePasswordPopup(message, sender, respond);
  if (message?.type === 'VAULT_AUTO_LOGIN') {
    if (sender.id !== chrome.runtime.id || !sender.tab || sender.frameId !== 0 || !sender.documentId || !loginPage(sender.url)) return false;
    serialize(() => automaticLogin(sender)).then(respond).catch(() => respond({ ok: false }));
    return true;
  }
  if (sender.id !== chrome.runtime.id || !sender.tab || sender.frameId !== 0 ||
      !['VAULT_CAPTURE_CONTEXT', 'VAULT_CAPTURE', 'VAULT_CAPTURE_STATUS'].includes(message?.type)) return false;
  serialize(() => handle(message, sender)).then(respond).catch(() => respond({ ok: false }));
  return true;
});

const NATIVE_HOST = 'local.vault.browser';
function loginPage(value) {
  if (!steamPage(value)) return false;
  const url = new URL(value);
  return !url.hash && /^\/login(?:\/|$)/.test(url.pathname);
}
async function native(request) {
  try { return await chrome.runtime.sendNativeMessage(NATIVE_HOST, request); }
  catch { return { ok: false, error: 'Unlock Vault and reopen this account’s browser from Vault. If you just updated, close and reopen the account browser once.' }; }
}
function signupPage(value) {
  if (!steamPage(value)) return false;
  const url = new URL(value);
  return url.hostname === 'store.steampowered.com' && !url.hash && /^\/join(?:\/completesignup)?\/?$/.test(url.pathname);
}
async function prepareSignup(message, sender) {
  const from = new URL(sender.url);
  if (!sender.tab || (sender.frameId ?? 0) !== 0 || message.protocolVersion !== 2 || message.purpose !== 'signup' ||
      message.extensionId !== chrome.runtime.id || from.protocol !== 'http:' || from.hostname !== '127.0.0.1' ||
      from.username || from.password || from.search || from.pathname !== '/browser/capture' || !launchFragmentMatches(from.hash, message) ||
      message.targetUrl !== 'https://store.steampowered.com/join/' || !/^[0-9a-f-]{36}$/i.test(message.accountID) ||
      typeof message.launchToken !== 'string' || !/^[A-Za-z0-9+/]{43}=$/.test(message.launchToken) ||
      !Number.isFinite(message.expiresAt) || message.expiresAt <= Date.now() || message.expiresAt > Date.now() + 120000) return { ok: false };
  const previous = (await chrome.storage.session.get(SIGNUP_KEY))[SIGNUP_KEY];
  if (previous?.tabID === sender.tab.id && previous.launchToken === message.launchToken && previous.expiresAt > Date.now()) return { ok: true };
  const context = await native({ action: 'prepareSignup', accountID: message.accountID, launchToken: message.launchToken });
  if (!context?.ok || !context.signup || context.accountID !== message.accountID) return { ok: false };
  await chrome.storage.session.remove([KEY, LAUNCH_KEY]);
  // Only an account binding lives here. All entered values go directly to the
  // native encrypted vault and are never cached by the service worker.
  let tabID = sender.tab.id;
  if (previous?.accountID === message.accountID && previous.tabID !== sender.tab.id) {
    try { if (steamPage((await chrome.tabs.get(previous.tabID)).url)) tabID = previous.tabID; } catch {}
  }
  await chrome.storage.session.set({ [SIGNUP_KEY]: { tabID, accountID: message.accountID,
    launchToken: message.launchToken, expiresAt: context.expiresAt } });
  if (tabID !== sender.tab.id) {
    await chrome.tabs.update(tabID, { active: true });
    await chrome.tabs.remove(sender.tab.id);
  }
  return { ok: true };
}
async function signupMessage(message, sender) {
  const pending = (await chrome.storage.session.get(SIGNUP_KEY))[SIGNUP_KEY];
  if (!pending || pending.tabID !== sender.tab.id || pending.expiresAt <= Date.now()) return { ok: false };
  const page = sender.url;
  if (sender.tab.url !== page || (await chrome.tabs.get(sender.tab.id)).url !== page) return { ok: false };
  let request = { accountID: pending.accountID, pageURL: page };
  if (message.type === 'VAULT_SIGNUP_CONTEXT') request.action = 'signupContext';
  else if (message.type === 'VAULT_SIGNUP_CAPTURE') {
    if (!signupPage(page) || !message.registration || typeof message.registration !== 'object') return { ok: false };
    const registration = {};
    for (const [key, limit] of Object.entries({ login: 64, password: 256, email: 255, country: 2, parentalEmail: 255 })) {
      if (message.registration[key] === undefined) continue;
      if (typeof message.registration[key] !== 'string' || message.registration[key].length > limit) return { ok: false };
      registration[key] = message.registration[key];
    }
    if (message.registration.submitted !== undefined) {
      if (typeof message.registration.submitted !== 'boolean') return { ok: false };
      registration.submitted = message.registration.submitted;
    }
    request = { ...request, action: 'signupCapture', registration };
  } else {
    if (!/^7656119\d{10}$/.test(message.observedSteamID) || typeof message.observedAccountName !== 'string' ||
        !/^[A-Za-z0-9_]{1,64}$/.test(message.observedAccountName)) return { ok: false };
    request = { ...request, action: 'signupComplete', observedSteamID: message.observedSteamID, observedAccountName: message.observedAccountName };
  }
  const result = await native(request);
  if (message.type !== 'VAULT_SIGNUP_CONTEXT') {
    try {
      await chrome.action.setBadgeBackgroundColor({ tabId: sender.tab.id, color: result.ok ? '#217a55' : '#986117' });
      await chrome.action.setBadgeText({ tabId: sender.tab.id, text: result.ok ? '✓' : '!' });
      await chrome.action.setTitle({ tabId: sender.tab.id, title: result.ok ? 'Steam signup details saved in Vault' : 'Could not save signup details. Keep this tab open and reconnect from Vault.' });
    } catch {}
  }
  if (result.complete) {
    await chrome.storage.session.remove(SIGNUP_KEY);
    // Vault now knows this account, so it may hand over the same write-only
    // capture binding a reopen from Vault gives. It stays in the worker.
    const capture = signupCaptureBinding(result.capture, pending.accountID, request);
    if (capture) await write(capture);
  }
  return { ok: result.ok === true, complete: result.complete === true };
}
function signupCaptureBinding(capture, accountID, request) {
  try {
    const endpoint = new URL(capture.endpoint);
    if (capture.accountID !== accountID || capture.steamid64 !== request.observedSteamID ||
        !/^[A-Za-z0-9_]{1,64}$/.test(capture.accountName) || capture.accountName.toLowerCase() !== request.observedAccountName.toLowerCase() ||
        endpoint.protocol !== 'http:' || endpoint.hostname !== '127.0.0.1' || !endpoint.port || endpoint.pathname !== '/api/browser/capture' ||
        endpoint.search || endpoint.hash || endpoint.username || endpoint.password ||
        !/^[A-Za-z0-9_-]{43}$/.test(capture.token) || !launchPage(capture.targetUrl) ||
        !Number.isFinite(capture.expiresAt) || capture.expiresAt <= Date.now() || capture.expiresAt > Date.now() + 8 * 3600000 ||
        !Array.isArray(capture.selected) || !capture.selected.length || capture.selected.length > DETAILS.length ||
        !capture.selected.every(detail => DETAILS.includes(detail))) return null;
    // Explicit fields, as for a launch from Vault.
    return { accountID, accountName: capture.accountName, steamid64: capture.steamid64, targetUrl: capture.targetUrl,
      endpoint: capture.endpoint, token: capture.token, expiresAt: capture.expiresAt, selected: capture.selected };
  } catch { return null; }
}
async function activeTab() { return (await chrome.tabs.query({ active: true, lastFocusedWindow: true }))[0]; }
async function prepareLaunch(message, sender) {
  const from = new URL(sender.url);
  if (!sender.tab || (sender.frameId ?? 0) !== 0 || message.protocolVersion !== 2 || message.extensionId !== chrome.runtime.id ||
      from.protocol !== 'http:' || from.hostname !== '127.0.0.1' || from.username || from.password || from.search ||
      from.pathname !== '/browser/capture' || !launchFragmentMatches(from.hash, message) || !launchPage(message.targetUrl) ||
      typeof message.launchToken !== 'string' || !/^[A-Za-z0-9+/]{43}=$/.test(message.launchToken) ||
      !Number.isFinite(message.expiresAt) || message.expiresAt <= Date.now()) return { ok: false };
  const previous = (await chrome.storage.session.get(LAUNCH_KEY))[LAUNCH_KEY];
  // Retry the same bootstrap without consuming its native grant twice.
  if (previous?.tabID === sender.tab.id && previous.launchToken === message.launchToken && previous.expiresAt > Date.now()) return { ok: true };
  const context = await native({ action: 'prepareLogin', accountID: message.accountID, accountName: message.accountName, launchToken: message.launchToken });
  if (!context?.ok || context.accountID !== message.accountID || context.accountName !== message.accountName || !context.fillToken) return { ok: false };
  await chrome.storage.session.set({ [LAUNCH_KEY]: { tabID: sender.tab.id, launchToken: message.launchToken,
    fillToken: context.fillToken, expiresAt: context.expiresAt, accountID: context.accountID, accountName: context.accountName,
    steamid64: context.steamid64 } });
  return { ok: true };
}
async function automaticLogin(sender) {
  const pending = (await chrome.storage.session.get(LAUNCH_KEY))[LAUNCH_KEY];
  if (!pending || pending.tabID !== sender.tab.id || pending.expiresAt <= Date.now()) return { ok: false };
  const tab = await chrome.tabs.get(sender.tab.id);
  if (tab.url !== sender.url) return { ok: false };
  if ((await activeTab())?.id !== tab.id) return { ok: false, retry: true };
  const result = await fillAccount({ kind: 'login', automatic: true, launchToken: pending.fillToken, documentID: sender.documentId }, pending, tab);
  if (!result.retry) await chrome.storage.session.remove(LAUNCH_KEY);
  return result;
}
async function passwordMessage(message) {
  if (message.type === 'VAULT_CAPTURE_RECEIPTS') {
    const result = await native({ action: 'captureReceipts', accountID: message.accountID, accountName: message.accountName });
    if (!result?.ok || result.accountID !== message.accountID || result.accountName !== message.accountName) {
      return { ok: false, error: 'Unlock Vault and reopen this account’s browser to review saved details.' };
    }
    if (message.tabID !== undefined) {
      try { await chrome.action.setBadgeText({ tabId: message.tabID, text: '' }); } catch {}
    }
    return { ok: true, accountID: result.accountID, accountName: result.accountName, displayName: result.displayName,
      receipts: result.receipts || [], notice: result.notice };
  }
  const context = await native({ action: 'context' });
  if (!context?.ok) return context || { ok: false };
  const tab = await activeTab();
  if (message.type === 'VAULT_PASSWORD_CONTEXT') {
    let screen, documentID;
    if (tab && loginPage(tab.url)) {
      const injected = await chrome.scripting.executeScript({ target: { tabId: tab.id, frameIds: [0] }, files: ['identity.js', 'fill.js'] });
      documentID = injected.find(result => result.frameId === 0)?.documentId;
      if (documentID && (await activeTab())?.id === tab.id && (await chrome.tabs.get(tab.id)).url === tab.url) {
        screen = await chrome.tabs.sendMessage(tab.id, { type: 'VAULT_FILL_CONTEXT', accountName: context.accountName,
          steamid64: context.steamid64, pageURL: tab.url }, { documentId: documentID });
      }
    }
    return { ok: true, accountID: context.accountID, accountName: context.accountName, displayName: context.displayName,
      hasPassword: context.hasPassword, hasGuard: context.hasGuard,
      tabID: tab?.id, documentID, pageURL: tab?.url, ready: !!tab && loginPage(tab.url),
      screen: screen?.kind, pageHint: context.signup ? 'Steam signup capture is connected. Review the saved draft in Vault.' : screen?.hint };
  }
  if (!['login', 'guardCode'].includes(message.kind) || !tab || tab.id !== message.tabID || tab.url !== message.pageURL ||
      !loginPage(tab.url) || message.accountID !== context.accountID || message.accountName !== context.accountName) {
    return { ok: false, error: 'The active tab or bound account changed. Reopen the Vault popup.' };
  }
  return fillAccount(message, context, tab);
}
async function fillAccount(message, context, tab) {
  // Pin both the browser tab and document. A navigation during a native request
  // must never deliver credentials to the replacement document.
  const injected = await chrome.scripting.executeScript({ target: { tabId: tab.id, frameIds: [0] }, files: ['identity.js', 'fill.js'] });
  const documentID = injected.find(result => result.frameId === 0)?.documentId;
  if (!documentID || (message.documentID && message.documentID !== documentID) || (await activeTab())?.id !== tab.id || (await chrome.tabs.get(tab.id)).url !== tab.url) return { ok: false, error: 'The page changed. Try again.' };
  const options = { documentId: documentID };
  const inspected = await chrome.tabs.sendMessage(tab.id, { type: 'VAULT_FILL_INSPECT', kind: message.kind,
    automatic: message.automatic === true, pageURL: tab.url, accountName: context.accountName, steamid64: context.steamid64 }, options);
  if (!inspected?.ok) return inspected || { ok: false };
  const credential = await native({ action: message.automatic ? 'autoLogin' : message.kind,
    ...(message.automatic ? { launchToken: message.launchToken } : {}), accountID: context.accountID, accountName: context.accountName,
    pageURL: tab.url, observedAccountName: inspected.observedAccountName, observedSteamID: inspected.observedSteamID });
  if (!credential?.ok) return credential || { ok: false };
  try {
    if (credential.accountID !== context.accountID || credential.accountName !== context.accountName ||
        (await activeTab())?.id !== tab.id || (await chrome.tabs.get(tab.id)).url !== tab.url) return { ok: false, error: 'The account or page changed. Try again.' };
    const result = await chrome.tabs.sendMessage(tab.id, { type: 'VAULT_FILL_APPLY', kind: message.kind,
      planID: inspected.planID, accountName: credential.accountName, steamid64: credential.steamid64,
      ...(message.kind === 'login' ? { password: credential.password } : { code: credential.code, expiresAt: credential.expiresAt }) }, options);
    return { ok: result?.ok === true, error: result?.error };
  } finally {
    // No credentials are persisted or returned to the popup. Only the pinned
    // document receives the field values authorized by this launch or click.
    delete credential.password; delete credential.code;
  }
}
function handlePasswordPopup(message, sender, respond) {
  if (sender.id !== chrome.runtime.id || sender.tab || sender.url !== chrome.runtime.getURL('popup.html') ||
      !['VAULT_PASSWORD_CONTEXT', 'VAULT_PASSWORD_FILL', 'VAULT_CAPTURE_RECEIPTS'].includes(message?.type)) return false;
  serialize(() => passwordMessage(message)).then(respond).catch(() => respond({ ok: false, error: 'Could not fill this page. Reopen the Vault popup and try again.' }));
  return true;
}

// The native corner card is metadata-only until a user clicks one of its buttons.
// Reuse the popup's fill path, including account, active-tab and document checks.
let overlayRefreshing = false;
async function refreshAutofillOverlay() {
  if (overlayRefreshing) return;
  overlayRefreshing = true;
  try {
    const window = await chrome.windows.getLastFocused();
    if (!window?.focused) return;
    const context = await passwordMessage({ type: 'VAULT_PASSWORD_CONTEXT' });
    if (!context?.ok) return;
    const overlayPage = { tabID: context.tabID, documentID: context.documentID,
      pageURL: context.ready ? context.pageURL : undefined, screen: context.screen };
    const result = await native({ action: 'overlayPoll', accountID: context.accountID,
      accountName: context.accountName, overlayPage });
    const command = result?.command;
    if (!result?.ok || result.accountID !== context.accountID || result.accountName !== context.accountName || !command ||
        !['login', 'guardCode'].includes(command.kind) || typeof command.id !== 'string') return;
    let filled = { ok: false };
    if ((await chrome.windows.getLastFocused())?.focused && context.documentID) {
      filled = await passwordMessage({ type: 'VAULT_PASSWORD_FILL', kind: command.kind,
        accountID: context.accountID, accountName: context.accountName, tabID: context.tabID,
        pageURL: context.pageURL, documentID: context.documentID });
    }
    await native({ action: 'overlayResult', accountID: context.accountID, accountName: context.accountName,
      commandID: command.id, success: filled?.ok === true });
  } catch { /* The native card hides when its metadata becomes stale. */ }
  finally { overlayRefreshing = false; }
}
// Events wake a suspended worker; polling follows React's login/Guard changes.
// No URLs or content from third-party sites are requested or sent to Vault.
if (chrome.windows?.onFocusChanged && chrome.tabs?.onActivated) {
  const refresh = () => { void serialize(refreshAutofillOverlay); };
  chrome.windows.onFocusChanged.addListener(refresh);
  chrome.tabs.onActivated.addListener(refresh);
  chrome.tabs.onUpdated.addListener((_id, change) => { if (change.status === 'complete') refresh(); });
  setInterval(() => { if (!overlayRefreshing) refresh(); }, 2000);
  refresh();
}
