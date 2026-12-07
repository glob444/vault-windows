'use strict';
// Read the page the user opened. No Steam fetches, key creation, form submission,
// clipboard watching, or page HTML transmission. Values live only in memory.
(() => {
  function pageDetail() {
    if (location.origin === 'https://store.steampowered.com' && !location.hash && /^\/account\/redeemwalletcode\/?$/.test(location.pathname)) return 'walletCode';
    if (location.origin === 'https://store.steampowered.com' && !location.hash && /^\/account\/registerkey\/?$/.test(location.pathname)) return 'gameKey';
    if (location.origin !== 'https://steamcommunity.com' || location.hash) return null;
    if (/^\/dev\/apikey\/?$/.test(location.pathname)) return 'apiKey';
    if (/^\/(my|profiles\/\d{17}|id\/[A-Za-z0-9_-]+)\/tradeoffers\/privacy\/?$/.test(location.pathname)) return 'tradeURL';
    if (/^\/(my|profiles\/\d{17}|id\/[A-Za-z0-9_-]+)\/?$/.test(location.pathname)) return 'profileURL';
    return null;
  }
  const detail = pageDetail();
  if (!detail) return;
  const ownSteamID = () => globalThis.VaultIdentity.detectSignedInSteamId(document);
  const send = (type, fields = {}) => chrome.runtime.sendMessage({ type, observedSteamid64: ownSteamID(), ...fields });

  function valueOnPage(steamID) {
    if (detail === 'apiKey') {
      const values = [...document.querySelectorAll('#bodyContents_ex p, #bodyContents p, #mainContents p')]
        // Support key-only paragraphs and key/domain blocks separated by <br>,
        // whose textContent can join the labels without whitespace. Labels may
        // be localized, so match any short label before the 32-hex key.
        .map(element => /^\s*[^:\n]{1,30}[:\uFF1A]\s*([a-f0-9]{32})(?:\s*$|\s*[^:\n]{1,40}[:\uFF1A])/i.exec(element.textContent)?.[1]).filter(Boolean);
      return values.length === 1 ? values[0] : null;
    }
    if (detail === 'tradeURL') {
      const input = document.querySelector('input#trade_offer_access_url');
      if (!input?.value) return null;
      try {
        const url = new URL(input.value);
        const partner = String(BigInt(steamID) - 76561197960265728n);
        if (!['https:', 'http:'].includes(url.protocol) || url.hostname !== 'steamcommunity.com' || url.port || url.username || url.password || url.hash ||
            !/^\/tradeoffer\/new\/?$/.test(url.pathname) || [...url.searchParams].length !== 2 ||
            url.searchParams.get('partner') !== partner || !/^[A-Za-z0-9_-]{6,64}$/.test(url.searchParams.get('token') || '')) return null;
        return `https://steamcommunity.com/tradeoffer/new/?partner=${partner}&token=${url.searchParams.get('token')}`;
      } catch { return null; }
    }
    // The signed-in header also appears on other people's profiles. Only save
    // when this is our own profile (numeric ID, /my, or our header's vanity URL).
    const path = location.pathname.replace(/\/$/, '');
    const own = path === `/profiles/${steamID}` || path === '/my' ||
      [...document.querySelectorAll('#global_actions a.user_avatar[href], #global_actions a.playerAvatar[href], #account_pulldown[href]')]
        .some(element => {
          try { const url = new URL(element.getAttribute('href'), location.href); return url.origin === location.origin && url.pathname.replace(/\/$/, '') === path; }
          catch { return false; }
        });
    return own ? `https://steamcommunity.com/profiles/${steamID}` : null;
  }
  const reportUnconfirmed = () => send('VAULT_CAPTURE_STATUS', { detail, status: 'unconfirmed' }).catch(() => {});

  // Steam's public redeemwalletcode.js clears #wallet_code and opens
  // #redirectStorePageModal only after success == 1 && detail == 0. Remember
  // only codes the user submits, then wait for that transition. Address setup,
  // typing, CAPTCHA failures, and already-redeemed errors are not successes.
  function walletTracker(matchesAccount) {
    let attempt = null;
    const confirmed = [];
    const visible = element => Boolean(element && element.getClientRects().length && getComputedStyle(element).visibility !== 'hidden' && !element.hidden);
    const normalized = value => {
      const code = value.trim().toUpperCase();
      const count = code.replace(/[ -]/g, '').length;
      return /^[A-Z0-9][A-Z0-9 -]{8,63}$/.test(code) && count >= 10 && count <= 50 ? code : null;
    };
    const fingerprint = code => code.replace(/[ -]/g, '');
    function submitted(event) {
      if (!event.isTrusted || !matchesAccount()) return;
      const element = event.target;
      const clicked = event.type === 'click' && element.closest?.('#validate_btn, #address_btn');
      const entered = event.type === 'keydown' && event.key === 'Enter' &&
        (element.matches?.('input#wallet_code') || element.closest?.('#wallet_code_form, #address_form'));
      if (!clicked && !entered) return;
      if (visible(document.getElementById('redirectStorePageModal'))) return;
      const input = document.querySelector('input#wallet_code');
      const code = normalized(input?.value || '');
      if (!code) return;
      attempt = { code, expiresAt: Date.now() + 600000, sawProgress: false,
        oldError: document.getElementById('error_display')?.textContent || '' };
    }
    for (const type of ['click', 'keydown']) document.addEventListener(type, submitted, true);
    return {
      next() {
        if (attempt && Date.now() >= attempt.expiresAt) attempt = null;
        if (attempt) {
          const error = document.getElementById('error_display');
          const progress = visible(document.getElementById('validate_btn_in_progress')) || visible(document.getElementById('address_btn_in_progress'));
          if (progress) attempt.sawProgress = true;
          if (visible(document.getElementById('redirectStorePageModal')) && document.querySelector('input#wallet_code')?.value === '' &&
              !visible(error) && document.getElementById('wallet_current_balance')?.textContent.trim()) {
            if (!confirmed.some(code => fingerprint(code) === fingerprint(attempt.code))) confirmed.push(attempt.code);
            attempt = null;
          } else if (!progress && visible(error) && (attempt.sawProgress || error.textContent !== attempt.oldError)) {
            attempt = null;
            void reportUnconfirmed();
          }
        }
        return confirmed[0] || null;
      },
      saved(value) { if (confirmed[0] === value) confirmed.shift(); },
      stop() {
        attempt = null; confirmed.length = 0;
        for (const type of ['click', 'keydown']) document.removeEventListener(type, submitted, true);
      },
    };
  }
  // registerkey.js displays a populated receipt and hides the entry form only
  // after success == 1. An error (including already-owned/used keys) has no receipt.
  function gameKeyTracker(matchesAccount) {
    let attempt = null;
    const confirmed = [];
    const visible = element => Boolean(element && element.getClientRects().length && getComputedStyle(element).visibility !== 'hidden' && !element.hidden);
    function submitted(event) {
      if (!event.isTrusted || !matchesAccount()) return;
      const element = event.target;
      const clicked = event.type === 'click' && element.closest?.('#register_btn');
      const entered = event.type === 'keydown' && event.key === 'Enter' && element.matches?.('input#product_key');
      if (!clicked && !entered) return;
      if (!visible(document.getElementById('registerkey_form')) || visible(document.getElementById('receipt_form')) ||
          visible(document.getElementById('register_btn_in_progress')) || !document.getElementById('accept_ssa')?.checked) return;
      const code = (document.querySelector('input#product_key')?.value || '').trim().toUpperCase();
      const count = code.replace(/[ -]/g, '').length;
      if (!/^[A-Z0-9][A-Z0-9 -]{8,63}$/.test(code) || count < 10 || count > 50) return;
      attempt = { code, expiresAt: Date.now() + 600000, sawProgress: false,
        oldError: document.getElementById('error_display')?.textContent || '' };
    }
    for (const type of ['click', 'keydown']) document.addEventListener(type, submitted, true);
    return {
      next() {
        if (attempt && Date.now() >= attempt.expiresAt) attempt = null;
        if (attempt) {
          const error = document.getElementById('error_display');
          const progress = visible(document.getElementById('register_btn_in_progress'));
          if (progress) attempt.sawProgress = true;
          if (visible(document.getElementById('receipt_form')) && document.getElementById('registerkey_form') &&
              !visible(document.getElementById('registerkey_form')) && !visible(error) &&
              [...document.querySelectorAll('#registerkey_productlist .registerkey_lineitem')].some(item => item.textContent.trim())) {
            if (!confirmed.includes(attempt.code)) confirmed.push(attempt.code);
            attempt = null;
          } else if (!progress && visible(error) && (attempt.sawProgress || error.textContent !== attempt.oldError)) {
            attempt = null;
            void reportUnconfirmed();
          }
        }
        return confirmed[0] || null;
      },
      saved(value) { if (confirmed[0] === value) confirmed.shift(); },
      stop() {
        attempt = null; confirmed.length = 0;
        for (const type of ['click', 'keydown']) document.removeEventListener(type, submitted, true);
      },
    };
  }
  // No DOM writes, injected UI, synthetic events or Steam requests. Save status
  // belongs to the native Vault window. Transient failures retry locally while
  // this page remains open, preserving confirmed codes only in page memory.
  let context, boundSteamID, redemption, lastValue, busy = false, stopped = false;
  let nextAttemptAt = 0, retryDelay = 2000;
  const matchesAccount = () => pageDetail() === detail && ownSteamID() === boundSteamID;
  function retryLater() {
    context = null;
    nextAttemptAt = Date.now() + retryDelay;
    retryDelay = Math.min(retryDelay * 2, 30000);
  }
  async function capture() {
    if (stopped) return;
    if (pageDetail() !== detail) { stop(); return; }
    if (boundSteamID && !matchesAccount()) {
      redemption?.stop(); redemption = null; context = null; boundSteamID = null; lastValue = undefined;
    }
    // Observe a receipt even while a previous local save is still in flight.
    let value = redemption?.next();
    if (busy || Date.now() < nextAttemptAt || (!redemption && document.visibilityState === 'hidden')) return;
    busy = true;
    try {
      if (!context || Date.now() >= context.expiresAt) {
        const fresh = await send('VAULT_CAPTURE_CONTEXT');
        if (!fresh?.ok) { retryLater(); return; }
        if (boundSteamID && boundSteamID !== fresh.steamid64) { redemption?.stop(); redemption = null; lastValue = undefined; }
        context = fresh; boundSteamID = fresh.steamid64;
        if (!redemption) redemption = detail === 'walletCode' ? walletTracker(matchesAccount) : detail === 'gameKey' ? gameKeyTracker(matchesAccount) : null;
      }
      if (!matchesAccount()) { retryLater(); return; }
      value = redemption ? redemption.next() : valueOnPage(boundSteamID);
      if (!value || value === lastValue) { if (value) redemption?.saved(value); return; }
      const result = await send('VAULT_CAPTURE', { detail, value, redemptionConfirmed: Boolean(redemption) });
      if (!result?.ok) { retryLater(); return; }
      lastValue = value; redemption?.saved(value); retryDelay = 2000; nextAttemptAt = 0;
    } catch { retryLater(); }
    finally { busy = false; }
  }
  const interval = setInterval(capture, 1500);
  const observer = new MutationObserver(() => { void capture(); });
  observer.observe(document.documentElement, { subtree: true, childList: true, characterData: true, attributes: true, attributeFilter: ['value', 'style', 'class', 'hidden'] });
  function stop() { stopped = true; redemption?.stop(); observer.disconnect(); clearInterval(interval); }
  window.addEventListener('pagehide', stop, { once: true });
  void capture();
})();
