'use strict';
// Explicitly armed by Create Steam account in Vault. Observes only the bound
// signup tab; never submits a form, changes Steam's page, or reads other tabs.
(() => {
  const signup = location.origin === 'https://store.steampowered.com' && !location.hash &&
    /^\/join(?:\/completesignup)?\/?$/.test(location.pathname);
  let stopped = false, busy = false, authorized = false, changedWhileBusy = false;
  let lastSaved = '', submitted = false, pendingSubmission = null;
  const visible = element => !!element && element.getClientRects().length > 0 &&
    getComputedStyle(element).visibility !== 'hidden';
  const fields = { login: 'accountname', password: 'password', email: 'email', country: 'country', parentalEmail: 'parental_email' };
  const touched = new Set();
  function snapshot() {
    const values = {};
    for (const [key, id] of Object.entries(fields)) {
      const element = document.getElementById(id);
      if (visible(element) && typeof element.value === 'string' && (element.value || touched.has(id))) {
        values[key] = key === 'password' ? element.value : element.value.trim();
      }
    }
    if (values.login !== undefined || values.password !== undefined) values.submitted = submitted;
    return values;
  }
  async function capture() {
    if (stopped || busy) return;
    busy = true;
    try {
      if (!authorized) {
        const context = await chrome.runtime.sendMessage({ type: 'VAULT_SIGNUP_CONTEXT' });
        if (!context?.ok || stopped) return;
        authorized = true;
      }
      if (signup) {
        const values = pendingSubmission || snapshot();
        const signature = JSON.stringify(values);
        if (!Object.keys(values).length || signature === lastSaved) return;
        const result = await chrome.runtime.sendMessage({ type: 'VAULT_SIGNUP_CAPTURE', registration: values });
        if (result?.ok) {
          lastSaved = signature;
          if (pendingSubmission === values) pendingSubmission = null;
        }
      }
      const steamID = globalThis.VaultIdentity?.detectSignedInSteamId(document);
      const name = steamID && globalThis.VaultIdentity?.detectSignedInAccountName?.(document);
      if (steamID && name) {
        const result = await chrome.runtime.sendMessage({ type: 'VAULT_SIGNUP_COMPLETE', observedSteamID: steamID, observedAccountName: name });
        if (result?.complete) stop();
      }
    } catch { /* Keep page values available; retry while this document is open. */ }
    finally {
      busy = false;
      if (changedWhileBusy && !stopped) { changedWhileBusy = false; void capture(); }
    }
  }
  function input(event) {
    if (!event.isTrusted || !Object.values(fields).includes(event.target?.id)) return;
    touched.add(event.target.id);
    if (['accountname', 'password'].includes(event.target.id)) { submitted = false; pendingSubmission = null; }
    if (busy) changedWhileBusy = true;
    else void capture();
  }
  function submission(event) {
    if (!event.isTrusted || !signup || !authorized) return;
    const name = document.getElementById('accountname'), password = document.getElementById('password');
    const confirm = document.getElementById('reenter_password');
    if (!visible(name) || !visible(password) || !name.value || !password.value || password.value !== confirm?.value) return;
    const form = password.form;
    const triggered = (event.type === 'submit' && event.target === form) ||
      (event.type === 'click' && event.target.closest?.('#createAccountButton')) ||
      (event.type === 'keydown' && event.key === 'Enter' && event.target.form === form && !!form);
    if (!triggered) return;
    submitted = true; pendingSubmission = snapshot();
    if (busy) changedWhileBusy = true;
    else void capture();
  }
  function stop() {
    stopped = true; pendingSubmission = null; lastSaved = '';
    clearInterval(interval);
    for (const type of ['input', 'change']) document.removeEventListener(type, input, true);
    for (const type of ['submit', 'click', 'keydown']) document.removeEventListener(type, submission, true);
  }
  if (signup) {
    for (const type of ['input', 'change']) document.addEventListener(type, input, true);
    for (const type of ['submit', 'click', 'keydown']) document.addEventListener(type, submission, true);
  }
  const interval = setInterval(capture, 1500);
  window.addEventListener('pagehide', stop, { once: true });
  void capture();
})();
