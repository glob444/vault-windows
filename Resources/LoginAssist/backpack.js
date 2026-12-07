'use strict';
// Read only existing credentials on the signed-in account's API Access page.
// No registration, regeneration, page requests, cookies, or DOM writes. The only storage read is
// the site's sign-in record, used for its SteamID suffix; nothing else from it is kept or sent.
(() => {
  const labels = { backpackAPIKey: 'API Key', backpackAccessToken: 'Access Token' };
  const steamIDPattern = /^7656119\d{10}$/;
  function eligible() {
    return ['https://backpack.tf', 'https://next.backpack.tf'].includes(location.origin) &&
      /^\/account\/api-access\/?$/.test(location.pathname) && !location.search && !location.hash;
  }
  function identity() {
    const candidates = new Set();
    // The header shows a persona name for most accounts, so the session ("Bearer <token>_<SteamID64>")
    // is the account whose credentials the page loaded. Any header or menu ID must agree with it.
    try {
      const match = /^Bearer\s+[A-Za-z0-9]+_(7656119\d{10})$/.exec(localStorage.getItem('auth._token.local') || '');
      if (match) candidates.add(match[1]);
    } catch { }
    // Only signed-in header controls, never profile links in adverts or content.
    for (const info of document.querySelectorAll('.primary-nav .nav-user__wrapper__info')) {
      const match = /^\s*\((7656119\d{10})\)(?:\s|$)/.exec(info.textContent || '');
      if (match) candidates.add(match[1]);
    }
    for (const link of document.querySelectorAll('.primary-nav .nav-user a[href]')) {
      try {
        const url = new URL(link.getAttribute('href'), location.href);
        if (url.origin !== location.origin || url.username || url.password || url.search || url.hash) continue;
        const match = /^\/profiles\/(7656119\d{10})\/?$/.exec(url.pathname);
        if (match) candidates.add(match[1]);
      } catch { }
    }
    return candidates.size === 1 ? [...candidates][0] : null;
  }
  function existingValue(detail) {
    const headings = [...document.querySelectorAll('#content .card__header__title > span:first-child')]
      .filter(node => node.textContent.trim() === labels[detail]);
    if (headings.length !== 1) return null;
    const inputs = headings[0].closest('.card')?.querySelectorAll('.card__content input[readonly]');
    if (inputs?.length !== 1 || !/^[a-f0-9]{24}$/i.test(inputs[0].value || '')) return null;
    return inputs[0].value;
  }
  let busy = false, stopped = false, boundID = null, nextAttempt = 0, retryDelay = 1500;
  const last = new Map();
  async function capture() {
    if (busy || stopped || !eligible() || document.visibilityState === 'hidden' || Date.now() < nextAttempt) return;
    const observed = identity();
    if (observed !== boundID) { last.clear(); boundID = observed; }
    if (!steamIDPattern.test(observed || '')) return;
    busy = true;
    let failed = false;
    try {
      for (const detail of Object.keys(labels)) {
        const value = existingValue(detail);
        if (!value || last.get(detail) === value) continue;
        const context = await chrome.runtime.sendMessage({ type: 'VAULT_CAPTURE_CONTEXT', detail, observedSteamid64: observed });
        if (!context?.ok || context.steamid64 !== observed) { failed = true; continue; }
        if (!eligible() || identity() !== observed || existingValue(detail) !== value) { last.clear(); return; }
        const result = await chrome.runtime.sendMessage({ type: 'VAULT_CAPTURE', detail, value, observedSteamid64: observed });
        if (result?.ok) last.set(detail, value); else failed = true;
      }
    } catch { failed = true; }
    finally {
      busy = false;
      if (failed) { nextAttempt = Date.now() + retryDelay; retryDelay = Math.min(retryDelay * 2, 30000); }
      else { nextAttempt = 0; retryDelay = 1500; }
    }
  }
  const timer = setInterval(capture, 1500);
  const observer = new MutationObserver(() => { void capture(); });
  observer.observe(document.documentElement, { subtree: true, childList: true, characterData: true, attributes: true, attributeFilter: ['value', 'readonly'] });
  window.addEventListener('pagehide', () => { stopped = true; last.clear(); observer.disconnect(); clearInterval(timer); }, { once: true });
  void capture();
})();
