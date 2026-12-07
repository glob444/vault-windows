'use strict';
// Installed by the worker for an authorized launch or popup click.
(() => {
  if (globalThis.vaultPasswordFillInstalled) return;
  globalThis.vaultPasswordFillInstalled = true;
  let plan;
  const fail = error => ({ ok: false, error });
  const validPage = () => location.protocol === 'https:' && !location.port && !location.hash &&
    ['steamcommunity.com', 'store.steampowered.com'].includes(location.hostname) && /^\/login(?:\/|$)/.test(location.pathname);
  const visible = input => input?.isConnected && !input.disabled && !input.readOnly &&
    input.type !== 'hidden' && input.getClientRects().length > 0 && getComputedStyle(input).visibility !== 'hidden';
  const inputs = () => [...document.querySelectorAll('input')].filter(visible);
  const observedID = () => globalThis.VaultIdentity?.detectSignedInSteamId(document) || '';
  function challengeName() {
    let names = [...(document.body?.innerText || '').matchAll(/\bAccount:\s*([A-Za-z0-9_]{1,64})\b/gi)].map(match => match[1]);
    // Steam localizes the label ("Konto:", "Compte :") when the browser's
    // language follows the proxy country. Only the Guard screen, which has no
    // password field, may use a label in another language.
    if (!names.length && !loginFields()) {
      names = [...(document.body?.querySelectorAll('h1, h2, h3, h4, div, span, p') || [])]
        .map(element => /^\s*[\p{L}\p{M}][\p{L}\p{M} ]{0,23}\s?[:\uFF1A]\s*([A-Za-z0-9_]{1,64})\s*$/u.exec(element.innerText || '')?.[1])
        .filter(Boolean);
    }
    return new Set(names.map(name => name.toLowerCase())).size === 1 ? names[0] : '';
  }
  function loginFields() {
    const passwords = inputs().filter(input => input.type === 'password' && input.autocomplete !== 'new-password');
    if (passwords.length !== 1) return null;
    const password = passwords[0];
    // Steam's React login may use divs instead of a form. Find the nearest
    // shared container, so the store's search input cannot be mistaken for login.
    for (let scope = password.form || password.parentElement; scope; scope = password.form ? null : scope.parentElement) {
      const candidates = [...scope.querySelectorAll('input')].filter(input => visible(input) && input !== password &&
        ['text', 'email', ''].includes(input.type) && input.maxLength !== 1 && input.autocomplete !== 'one-time-code' &&
        !/search/i.test([input.name, input.id, input.placeholder].join(' ')));
      const named = candidates.filter(input => input.autocomplete === 'username' || /^(username|accountname|login|email)$/i.test(input.name || input.id));
      const username = named.length === 1 ? named[0] : candidates.length === 1 ? candidates[0] : null;
      if (username) return [username, password];
      if (candidates.length) return null;
    }
    return null;
  }
  function guardFields() {
    const candidates = inputs().filter(input => ['text', 'tel', ''].includes(input.type));
    const split = candidates.filter(input => input.maxLength === 1);
    if (split.length === 5 && split.every(input => input.form === split[0].form)) return split;
    const single = candidates.filter(input => input.autocomplete === 'one-time-code' || input.maxLength === 5 || /^(authcode|twofactorcode|steamguard|access_code)$/i.test(input.name || input.id));
    return single.length === 1 ? single : null;
  }
  function pageContext(message) {
    if (!validPage() || location.href !== message.pageURL) return { kind: 'unavailable' };
    const name = challengeName(), signedIn = observedID();
    if ((signedIn && signedIn !== message.steamid64) || (name && name.toLowerCase() !== message.accountName.toLowerCase())) {
      return { kind: 'otherAccount', hint: 'This Steam screen belongs to another account.' };
    }
    if (name) return guardFields() ? { kind: 'guard', hint: 'Click Autofill code to enter this account’s current Steam Guard code.' } :
      { kind: 'guardChoice', hint: 'Choose “Enter a code instead” on Steam, then reopen Vault Autofill.' };
    return loginFields() ? { kind: 'login' } : { kind: 'unavailable', hint: 'Wait for Steam’s login fields, then reopen Vault Autofill.' };
  }
  async function prepare(message) {
    plan = null;
    if (!validPage() || location.href !== message.pageURL || !/^[A-Za-z0-9_]{1,64}$/.test(message.accountName)) return fail('Open Steam’s login page to fill.');
    const observedSteamID = observedID();
    if (observedSteamID && observedSteamID !== message.steamid64) return fail('Steam is signed into a different account in this browser.');
    let fields, observedAccountName;
    if (message.kind === 'login') {
      fields = loginFields();
      if (!fields) return { ...fail('Couldn’t identify one Steam login form. Wait for it to load, then try again.'), retry: message.automatic === true };
      if (message.automatic && fields.some(field => field.value !== '')) return fail('The login form already contains input. Use Autofill login to refill it.');
      observedAccountName = fields[0].value.trim();
      if (observedAccountName && observedAccountName.toLowerCase() !== message.accountName.toLowerCase()) return fail('The login form names another account. Clear its account name before filling.');
    } else if (message.kind === 'guardCode') {
      observedAccountName = challengeName();
      if (observedAccountName.toLowerCase() !== message.accountName.toLowerCase()) return fail('The Steam Guard screen must show this account’s login name before filling.');
      fields = guardFields();
      if (!fields) return fail('Choose “Enter a code instead” on Steam, then click Autofill code.');
    } else return fail('Unsupported fill request.');
    const id = crypto.randomUUID();
    plan = { id, fields, automatic: message.automatic === true, kind: message.kind, accountName: message.accountName, pageURL: location.href, expiresAt: Date.now() + 10000 };
    return { ok: true, planID: id, observedAccountName, observedSteamID };
  }
  function apply(message) {
    const current = plan; plan = null;
    if (!validPage() || !current || current.id !== message.planID || current.kind !== message.kind ||
        current.pageURL !== location.href || current.expiresAt <= Date.now() || !current.fields.every(visible) ||
        current.accountName !== message.accountName) return fail('The login page changed. Click Fill again.');
    const signedIn = observedID();
    if (current.automatic && current.fields.some(field => field.value !== '')) return fail('The login form already contains input. Use Autofill login to refill it.');
    if (signedIn && signedIn !== message.steamid64) return fail('Steam’s signed-in account changed.');
    if (message.kind === 'guardCode' && (challengeName().toLowerCase() !== current.accountName.toLowerCase() ||
        !/^[23456789BCDFGHJKMNPQRTVWXY]{5}$/.test(message.code) || message.expiresAt <= Date.now() + 1000)) return fail('The account or Guard code changed. Click Autofill code again.');
    if (message.kind === 'login' && (typeof message.password !== 'string' || !message.password ||
        (current.fields[0].value.trim() && current.fields[0].value.trim().toLowerCase() !== current.accountName.toLowerCase()))) return fail('The login form changed. Clear its account name before filling.');
    const setValue = (input, value) => {
      input.focus();
      Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set.call(input, value);
      input.dispatchEvent(new Event('input', { bubbles: true }));
      input.dispatchEvent(new Event('change', { bubbles: true }));
    };
    if (message.kind === 'login') {
      setValue(current.fields[0], current.accountName); setValue(current.fields[1], message.password);
    } else if (current.fields.length === 1) setValue(current.fields[0], message.code);
    else current.fields.forEach((field, index) => setValue(field, message.code[index]));
    return { ok: true };
  }
  chrome.runtime.onMessage.addListener((message, sender, respond) => {
    if (sender.id !== chrome.runtime.id || sender.tab || !['VAULT_FILL_CONTEXT', 'VAULT_FILL_INSPECT', 'VAULT_FILL_APPLY'].includes(message?.type)) return false;
    Promise.resolve(message.type === 'VAULT_FILL_CONTEXT' ? pageContext(message) : message.type === 'VAULT_FILL_INSPECT' ? prepare(message) : apply(message)).then(respond).catch(() => respond(fail('The Steam page changed. Try filling again.')));
    return true;
  });
})();
