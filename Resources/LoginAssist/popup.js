'use strict';
const account = document.getElementById('account'), login = document.getElementById('login');
const status = document.getElementById('status'), loginButton = document.getElementById('fill-login'), guardButton = document.getElementById('fill-guard');
let context;
let refreshingReceipts = false, lastReceiptState = '';
const receipts = document.getElementById('receipts'), captureNotice = document.getElementById('capture-notice');
const captureEmpty = document.getElementById('capture-empty'), receiptCount = document.getElementById('receipt-count');
function element(tag, text, className) {
  const node = document.createElement(tag);
  if (text !== undefined) node.textContent = text;
  if (className) node.className = className;
  return node;
}
function renderReceipt(receipt) {
  const warning = ['kept', 'conflict'].includes(receipt.outcome);
  const card = element('article', undefined, warning ? 'receipt warning' : 'receipt');
  card.dataset.receiptId = receipt.id;
  const heading = element('div', undefined, 'receipt-heading');
  heading.append(element('h3', receipt.label));
  const meta = element('div', undefined, 'receipt-meta');
  const outcome = { saved: '✓ Saved in Vault', alreadySaved: '✓ Already saved', kept: 'Existing value kept', conflict: 'Not saved · check duplicates' }[receipt.outcome];
  const time = element('time', new Date(receipt.recordedAt).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' }));
  time.dateTime = new Date(receipt.recordedAt).toISOString();
  time.title = new Date(receipt.recordedAt).toLocaleString();
  meta.append(element('span', outcome, 'outcome'), time);
  card.append(heading, meta);
  const valueBlock = (label, value) => { card.append(element('span', label, 'value-label'), element('code', value, 'value')); };
  if (typeof receipt.value === 'string') valueBlock(warning ? 'SAVED IN VAULT' : 'SAVED VALUE', receipt.value);
  if (typeof receipt.observedValue === 'string') valueBlock('DETECTED ON STEAM · NOT SAVED', receipt.observedValue);
  if (receipt.fieldLabel && ['walletCode', 'gameKey'].includes(receipt.detail)) {
    card.append(element('p', receipt.fieldLabel, 'receipt-message'));
  } else if (warning) card.append(element('p', receipt.message, 'receipt-message'));
  return card;
}
async function refreshReceipts() {
  if (refreshingReceipts || !context?.ok || document.visibilityState === 'hidden') return;
  refreshingReceipts = true;
  try {
    const result = await send({ type: 'VAULT_CAPTURE_RECEIPTS', accountID: context.accountID, accountName: context.accountName, tabID: context.tabID });
    if (!result?.ok || result.accountID !== context.accountID || result.accountName !== context.accountName) {
      // An open popup must stop displaying values as soon as its grant is denied.
      receipts.replaceChildren(); lastReceiptState = ''; receiptCount.textContent = ''; captureEmpty.hidden = true;
      captureNotice.textContent = result?.error || 'Reconnect to Vault to review saved details.';
      captureNotice.className = 'warning'; context.ready = false; buttons(); return;
    }
    account.textContent = result.displayName || result.accountName;
    const entries = Array.isArray(result.receipts) ? result.receipts : [];
    const next = JSON.stringify(entries);
    if (next !== lastReceiptState) {
      receipts.replaceChildren(...entries.map(renderReceipt)); lastReceiptState = next;
    }
    receiptCount.textContent = entries.length ? `${entries.length} recent` : '';
    captureEmpty.hidden = entries.length > 0;
    captureNotice.textContent = result.notice?.successful ? '' : result.notice?.message || '';
    captureNotice.className = result.notice?.successful === false ? 'warning' : '';
  } finally { refreshingReceipts = false; }
}
async function send(message) {
  try { return await chrome.runtime.sendMessage(message); }
  catch { return { ok: false, error: 'Reopen this account’s browser from Vault to connect.' }; }
}
function buttons(busy = false) {
  loginButton.disabled = busy || !context?.ready || !context?.hasPassword || context?.screen !== 'login';
  guardButton.disabled = busy || !context?.ready || !context?.hasGuard || context?.screen !== 'guard';
}
async function fill(kind, event) {
  if (!event.isTrusted || !context?.ok) return;
  buttons(true); status.textContent = kind === 'login' ? 'Filling login…' : 'Getting a fresh Guard code…';
  const result = await send({ type: 'VAULT_PASSWORD_FILL', kind, tabID: context.tabID, pageURL: context.pageURL,
    accountID: context.accountID, accountName: context.accountName });
  status.textContent = result?.ok ? (kind === 'login' ? 'Login filled. Click Sign in on Steam when ready.' : 'Current Guard code filled.') : result?.error || 'Could not fill this page. Reopen the Vault popup and try again.';
  buttons();
}
loginButton.addEventListener('click', event => fill('login', event));
guardButton.addEventListener('click', event => fill('guardCode', event));
(async () => {
  context = await send({ type: 'VAULT_PASSWORD_CONTEXT' });
  if (!context?.ok) { account.textContent = 'Vault isn’t connected'; status.textContent = context?.error || 'Unlock Vault and reopen this account’s browser.'; captureNotice.textContent = ''; captureEmpty.textContent = 'Unlock Vault and reopen this account’s browser to review saved details.'; return; }
  account.textContent = context.displayName || context.accountName;
  login.textContent = context.accountName;
  if (['guard', 'guardChoice', 'otherAccount'].includes(context.screen)) {
    document.getElementById('actions').prepend(guardButton);
    guardButton.classList.add('primary'); loginButton.classList.remove('primary');
  }
  status.textContent = context.pageHint || (context.ready ? 'Fill from this account without selecting it again.' : 'Open Steam’s login page in this account’s browser to fill.');
  buttons();
  await refreshReceipts();
})();
// This only queries the native app while the user has the popup open.
const receiptTimer = setInterval(refreshReceipts, 2000);
window.addEventListener('pagehide', () => { clearInterval(receiptTimer); receipts.replaceChildren(); lastReceiptState = ''; });
