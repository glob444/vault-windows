'use strict';
// Makes every tab report the "Google Chrome" brand through the browser's own
// override, so request headers, pages, frames and workers all agree.
importScripts('brand.js');
const HEADER = 1, COVERED = 2, OFF_PAGE = 3, HOLD = 4, RELEASE = 5;
const SITE = '^https://|^http://localhost[:/]';
const PAGE_REQUESTS = ['main_frame', 'sub_frame', 'stylesheet', 'script', 'image', 'font', 'object', 'xmlhttprequest', 'ping', 'media', 'other'];
const WATCH = { autoAttach: true, waitForDebuggerOnStart: true, flatten: true };
// pending: attaching. set: the override is on, but the page showing may have
// started before it. covered: a page load began after the override.
const tabs = new Map(), quiet = () => {};
// Tabs the browser reopened by itself. Each stays blocked until the override is on.
const held = new Set();
const metadata = (async () => {
  const high = await navigator.userAgentData.getHighEntropyValues(['architecture', 'bitness', 'formFactors', 'fullVersionList', 'model', 'platformVersion', 'uaFullVersion', 'wow64']);
  const brands = self.vaultBrandList(high.brands), fullVersionList = self.vaultBrandList(high.fullVersionList);
  if (!brands || !fullVersionList) return null;
  return { brands, fullVersionList, fullVersion: high.uaFullVersion, platform: high.platform, platformVersion: high.platformVersion,
    architecture: high.architecture, model: high.model, mobile: high.mobile, bitness: high.bitness, wow64: high.wow64, formFactors: high.formFactors };
})();
const override = (target, meta) => chrome.debugger.sendCommand(target, 'Emulation.setUserAgentOverride', { userAgent: navigator.userAgent, userAgentMetadata: meta });
const watch = target => chrome.debugger.sendCommand(target, 'Target.setAutoAttach', WATCH);

// Two rules are kept across restarts, because the browser reopens its old tabs
// before this script runs. HOLD blocks every page until this session lifts it
// (RELEASE), so a reopened tab loads only once its override is on. HEADER sets
// the request header for a page that still starts early, such as a tab a page
// opens itself. Priorities: RELEASE beats HOLD, HEADER outlasts RELEASE, and
// COVERED and OFF_PAGE switch HEADER off.
const persist = meta => chrome.declarativeNetRequest.updateDynamicRules({ removeRuleIds: [HEADER, HOLD], addRules: meta ? [
  { id: HEADER, priority: 3,
    action: { type: 'modifyHeaders', requestHeaders: [{ header: 'sec-ch-ua', operation: 'set', value: meta.brands.map(entry => `"${entry.brand}";v="${entry.version}"`).join(', ') }] },
    condition: { regexFilter: '^https://|^http://(localhost|127\\.0\\.0\\.1)[:/]', resourceTypes: PAGE_REQUESTS } },
  { id: HOLD, priority: 1, action: { type: 'block' }, condition: { regexFilter: SITE, resourceTypes: ['main_frame'] } }] : [] });
// Worker requests never carry the header in Chrome, so HEADER steps aside
// where the override already does the work.
let allowing = Promise.resolve();
function allow() {
  return allowing = allowing.then(() => {
    const covered = [...tabs].filter(([, state]) => state === 'covered').map(([id]) => id);
    const rules = [{ id: OFF_PAGE, priority: 4, action: { type: 'allow' }, condition: { tabIds: [chrome.tabs.TAB_ID_NONE], excludedResourceTypes: ['main_frame', 'image'] } },
      { id: RELEASE, priority: 2, action: { type: 'allow' }, condition: { resourceTypes: ['main_frame'], ...(held.size ? { excludedTabIds: [...held] } : {}) } }];
    if (covered.length) rules.push({ id: COVERED, priority: 4, action: { type: 'allow' }, condition: { tabIds: covered } });
    return chrome.declarativeNetRequest.updateSessionRules({ removeRuleIds: [COVERED, OFF_PAGE, RELEASE], addRules: rules });
  // Never leave pages blocked: if the session rules cannot be set, drop the block itself.
  }).catch(() => chrome.declarativeNetRequest.updateDynamicRules({ removeRuleIds: [HOLD] }).catch(quiet));
}
// With no RELEASE yet the browser has just started: every site tab open now was
// reopened by it. Otherwise only this script restarted, and RELEASE names the
// tabs still waiting.
const ready = (async () => {
  const [rules, list] = await Promise.all([chrome.declarativeNetRequest.getSessionRules(), chrome.tabs.query({})]);
  const release = rules.find(rule => rule.id === RELEASE), waiting = new Set(release?.condition.excludedTabIds || []);
  for (const tab of list) if (release ? waiting.has(tab.id) : new RegExp(SITE).test(tab.pendingUrl || tab.url || '')) held.add(tab.id);
})().catch(quiet).then(allow);
async function attach(tabId) {
  if (tabs.has(tabId)) return;
  tabs.set(tabId, 'pending');
  await ready;
  const target = { tabId };
  const reached = (async () => {
    const meta = await metadata;
    if (!meta) throw new Error('no brand to add');
    await chrome.debugger.attach(target, '1.3').catch(error => { if (!/already attached/i.test(error.message)) throw error; });
    await override(target, meta);
    await watch(target);
    if (tabs.get(tabId) === 'pending') tabs.set(tabId, 'set');
  })().catch(() => { if (tabs.get(tabId) === 'pending') tabs.delete(tabId); });
  if (!held.has(tabId)) return;
  // A reopened tab loads now, once: with the override, or after 5 s without it.
  await Promise.race([reached, new Promise(done => setTimeout(done, 5000))]);
  if (!held.delete(tabId)) return;
  await allow();
  chrome.tabs.reload(tabId).catch(quiet);
}
function forget(tabId) { if (tabs.delete(tabId) | held.delete(tabId)) allow(); }
chrome.debugger.onEvent.addListener((source, method, params) => {
  if (method !== 'Target.attachedToTarget') return;
  // A frame or worker waits here. Queue its override before letting it run.
  const child = { tabId: source.tabId, sessionId: params.sessionId };
  metadata.then(meta => {
    if (meta) { override(child, meta).catch(quiet); watch(child).catch(quiet); }
    chrome.debugger.sendCommand(child, 'Runtime.runIfWaitingForDebugger').catch(quiet);
  });
});
chrome.debugger.onDetach.addListener(source => { if (!source.sessionId && source.tabId !== undefined) forget(source.tabId); });
chrome.tabs.onCreated.addListener(tab => attach(tab.id));
chrome.tabs.onUpdated.addListener((tabId, change) => {
  if (change.status === 'loading' && tabs.get(tabId) === 'set') { tabs.set(tabId, 'covered'); allow(); }
  else attach(tabId);
});
chrome.tabs.onReplaced.addListener((added, removed) => { if (held.has(removed)) held.add(added); forget(removed); attach(added); });
chrome.tabs.onRemoved.addListener(forget);
// The block is added only after this session's release is in place.
ready.then(() => metadata).then(persist).catch(quiet);
// A tab the browser reopened but has not loaded yet is picked up when it loads.
chrome.tabs.query({}).then(list => list.forEach(tab => { if (!tab.discarded && tab.status !== 'unloaded') attach(tab.id); }));
