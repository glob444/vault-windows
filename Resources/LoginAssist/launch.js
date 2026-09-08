'use strict';
// A readiness signal contains no credentials. Only the launched tab can redeem
// the app's short-lived authorization; ordinary visits receive no automatic fill.
(() => {
  if (location.hash || location.port) return;
  const deadline = Date.now() + 120000;
  async function attempt() {
    if (Date.now() >= deadline) return;
    try {
      const result = await chrome.runtime.sendMessage({ type: 'VAULT_AUTO_LOGIN' });
      if (result?.retry) setTimeout(attempt, 500);
    } catch { /* A disconnected or updated extension waits for a fresh launch. */ }
  }
  attempt();
})();
