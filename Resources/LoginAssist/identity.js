'use strict';

// Steam exposes the signed-in user in its global account controls. Only those
// controls are considered here: profile/user links elsewhere on a page may
// belong to buyers, friends, commenters, or group members.
(() => {
  const COMMUNITY_ORIGIN = 'https://steamcommunity.com';
  const STEAM_ID_PATTERN = /^7656119\d{10}$/;
  const PROFILE_LINK_SELECTORS = [
    '#global_actions a.user_avatar[href]',
    '#global_actions a.playerAvatar[href]',
    '#global_actions a[href*="/profiles/"]',
    '#global_header a.user_avatar[href]',
    '#global_header a.playerAvatar[href]',
    '#account_pulldown[href]',
  ];
  const MINIPROFILE_SELECTORS = [
    '#global_actions [data-miniprofile]',
    '#global_header [data-miniprofile]',
    '#account_pulldown[data-miniprofile]',
  ];
  // Steam login names: letters, digits and underscores (background.js checks the same).
  const ACCOUNT_NAME_PATTERN = /^[A-Za-z0-9_]{1,64}$/;
  const STEAM_ID64_BASE = 76561197960265728n;
  const MAX_ACCOUNT_ID = 4294967295n;

  function fromProfileHref(value) {
    if (typeof value !== 'string' || value.length > 500) return null;
    try {
      const url = new URL(value, `${COMMUNITY_ORIGIN}/`);
      if (url.origin !== COMMUNITY_ORIGIN || url.username || url.password) return null;
      const match = /^\/profiles\/(7656119\d{10})(?:\/|$)/.exec(url.pathname);
      return match && STEAM_ID_PATTERN.test(match[1]) ? match[1] : null;
    } catch {
      return null;
    }
  }

  function fromMiniProfile(value) {
    if (typeof value !== 'string') return null;
    const normalized = value.trim();
    if (STEAM_ID_PATTERN.test(normalized)) return normalized;
    if (!/^\d{1,10}$/.test(normalized)) return null;
    try {
      const accountId = BigInt(normalized);
      if (accountId < 1n || accountId > MAX_ACCOUNT_ID) return null;
      const steamid64 = String(STEAM_ID64_BASE + accountId);
      return STEAM_ID_PATTERN.test(steamid64) ? steamid64 : null;
    } catch {
      return null;
    }
  }

  function detectSignedInSteamId(documentRoot) {
    const candidates = new Set();
    // Vanity profile links do not contain an ID. Steam's inline global session
    // declaration is another account-specific source; never execute page scripts.
    for (const script of documentRoot.querySelectorAll('script:not([src])')) {
      const match = /(?:^|[;\n])\s*(?:var\s+)?g_steamID\s*=\s*["'](7656119\d{10})["']\s*;/.exec(script.textContent || '');
      if (match) candidates.add(match[1]);
    }
    for (const selector of PROFILE_LINK_SELECTORS) {
      for (const element of documentRoot.querySelectorAll(selector)) {
        const steamid64 = fromProfileHref(element.getAttribute('href'));
        if (steamid64) candidates.add(steamid64);
      }
    }
    for (const selector of MINIPROFILE_SELECTORS) {
      for (const element of documentRoot.querySelectorAll(selector)) {
        const steamid64 = fromMiniProfile(element.getAttribute('data-miniprofile'));
        if (steamid64) candidates.add(steamid64);
      }
    }
    // Conflicting signed-in-user evidence is unsafe. Do not pick one.
    return candidates.size === 1 ? [...candidates][0] : null;
  }

  // Steam gives new accounts a random display name, so the persona shown in
  // #account_pulldown is not the login. The account menu's "Account details"
  // entry names the login itself on both store and community pages.
  function detectSignedInAccountName(documentRoot) {
    const candidates = new Set();
    for (const element of documentRoot.querySelectorAll('#account_dropdown .account_name')) {
      const value = (element.textContent || '').trim();
      if (!ACCOUNT_NAME_PATTERN.test(value)) return null;
      candidates.add(value);
    }
    return candidates.size === 1 ? [...candidates][0] : null;
  }

  globalThis.VaultIdentity = Object.freeze({
    detectSignedInAccountName,
    detectSignedInSteamId,
    fromMiniProfile,
    fromProfileHref,
  });
})();
