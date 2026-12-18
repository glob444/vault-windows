// Real Chrome for Testing with Vault's launch flags and both packaged extensions.
// Reads back the brand every surface reports. Local pages only, no account data.
'use strict';
const assert = require('node:assert/strict');
const fs = require('node:fs'), path = require('node:path'), os = require('node:os'), http = require('node:http');
const { spawn, spawnSync } = require('node:child_process');
const root = path.resolve(__dirname, '../..'), chrome = process.env.VAULT_TEST_CHROME;
if (!chrome) throw Error('Set VAULT_TEST_CHROME to Chrome for Testing.');
// macOS runs python3. Windows has no real python3 command (only a Store stub), so its test
// runner names the interpreter in VAULT_PYTHON.
const python = process.env.VAULT_PYTHON || 'python3';
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
const CHECK = `(async () => {
  const ctx = new URL(document.currentScript.src).searchParams.get('ctx'), id = ctx + '.' + TAB;
  const names = list => list.map(b => b.brand + ' ' + b.version).join(' | ');
  const out = { ctx, tab: TAB };
  try {
    const data = navigator.userAgentData;
    out.brands = names(data.brands);
    const high = await data.getHighEntropyValues(['architecture', 'bitness', 'formFactors', 'fullVersionList', 'model', 'platformVersion', 'uaFullVersion', 'wow64']);
    out.full = names(high.fullVersionList);
    out.json = names(JSON.parse(JSON.stringify(data)).brands);
    delete high.brands; delete high.fullVersionList;
    out.hints = JSON.stringify(high) + ' ' + navigator.userAgent + ' ' + navigator.platform;
    out.native = Function.prototype.toString.call(Object.getOwnPropertyDescriptor(Object.getPrototypeOf(data), 'brands').get).includes('[native code]');
    const blank = document.createElement('iframe'); document.documentElement.appendChild(blank);
    out.blank = names(blank.contentWindow.navigator.userAgentData.brands);
    const ask = make => new Promise(done => { try { make(done); } catch (error) { done('error ' + error.message); } setTimeout(() => done('timeout'), 6000); });
    out.worker = await ask(done => { const worker = new Worker('/worker.js?from=' + id); worker.onmessage = event => done(event.data); });
    out.shared = await ask(done => { const worker = new SharedWorker('/worker.js?shared=1&from=' + id); worker.port.onmessage = event => done(event.data); worker.port.start(); });
    if (ctx === 'top') out.service = await ask(async done => { const registration = await navigator.serviceWorker.register('/sw.js'); await navigator.serviceWorker.ready;
      const channel = new MessageChannel(); channel.port1.onmessage = event => done(event.data); (registration.active || registration.waiting || registration.installing).postMessage('brands', [channel.port2]); });
    await fetch('/ping?from=' + id + '-fetch');
    if (ctx === 'top') { const link = document.createElement('a'); link.href = '/popup.html?tab=popup-' + LAUNCH; link.target = '_blank'; document.body.appendChild(link); link.click(); }
  } catch (error) { out.error = String(error && error.stack || error); }
  await fetch('http://127.0.0.1:' + PORT + '/report', { method: 'POST', body: JSON.stringify(out) });
})();`;
const WORKER = `const names = list => list.map(b => b.brand + ' ' + b.version).join(' | ');
const read = async () => { await fetch('/ping?from=worker' + encodeURIComponent(self.location.search)); return names(navigator.userAgentData.brands); };
if (self.location.search.includes('shared')) self.onconnect = async event => event.ports[0].postMessage(await read()); else read().then(value => postMessage(value));`;
const SERVICE = `const names = list => list.map(b => b.brand + ' ' + b.version).join(' | ');
self.addEventListener('install', () => self.skipWaiting()); self.addEventListener('activate', event => event.waitUntil(clients.claim()));
self.onmessage = async event => { await fetch('/ping?from=service'); event.ports[0].postMessage(names(navigator.userAgentData.brands)); };`;
// Windows only: what AccountBrowser.CloseAsync of the Windows port does once its wait for Chrome's session file
// is over. The browser process is asked to end its session as Windows asks at sign-out (WM_QUERYENDSESSION, then
// WM_ENDSESSION, to each of its top-level windows: ProcessControl.RequestEndSession), gets the grace time to
// leave, its helpers get their time to write the cookies out, and what is left then is stopped.
const END_SESSION = `param([int]$BrowserId, [string]$Profile, [double]$Grace, [double]$HelperWait)
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
public static class VaultSmokeEndSession {
    private delegate bool WindowCallback(IntPtr window, IntPtr state);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, IntPtr state);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeoutW(IntPtr window, uint message, UIntPtr wParam, IntPtr lParam, uint flags, uint milliseconds, out UIntPtr answer);
    public static bool Ask(uint processId, uint milliseconds) {
        List<IntPtr> windows = new List<IntPtr>();
        EnumWindows(delegate(IntPtr window, IntPtr state) { uint owner; GetWindowThreadProcessId(window, out owner); if (owner == processId) windows.Add(window); return true; }, IntPtr.Zero);
        IntPtr logoff = new IntPtr(0x80000000L); // ENDSESSION_LOGOFF
        const uint flags = 0x0002 | 0x0001 | 0x0020; // SMTO_ABORTIFHUNG | SMTO_BLOCK | SMTO_ERRORONEXIT
        bool refused = false;
        UIntPtr answer;
        foreach (IntPtr window in windows)
            if (SendMessageTimeoutW(window, 0x0011, UIntPtr.Zero, logoff, flags, milliseconds, out answer) != IntPtr.Zero && answer == UIntPtr.Zero) refused = true;
        foreach (IntPtr window in windows)
            SendMessageTimeoutW(window, 0x0016, refused ? UIntPtr.Zero : new UIntPtr(1), logoff, flags, milliseconds, out answer);
        return windows.Count > 0 && !refused;
    }
}
'@
$named = [regex]::Escape('--user-data-dir=' + $Profile) + '(?=["\\s]|$)'
function Get-Left { @(Get-CimInstance Win32_Process -Filter "Name='chrome.exe'" | Where-Object { $_.CommandLine -match $named }) }
function Test-Browser { $null -ne (Get-Process -Id $BrowserId -ErrorAction SilentlyContinue) }
if ([VaultSmokeEndSession]::Ask([uint32]$BrowserId, [uint32]($Grace * 1000))) {
    $until = [DateTime]::UtcNow.AddSeconds($Grace)
    while ((Test-Browser) -and [DateTime]::UtcNow -lt $until) { Start-Sleep -Milliseconds 50 }
    if (-not (Test-Browser)) {
        $until = [DateTime]::UtcNow.AddSeconds($HelperWait)
        while ((Get-Left).Count -gt 0 -and [DateTime]::UtcNow -lt $until) { Start-Sleep -Milliseconds 100 }
    }
}
foreach ($process in Get-Left) { Stop-Process -Id $process.ProcessId -Force -ErrorAction SilentlyContinue }
`;
(async () => {
  const directory = fs.mkdtempSync(path.join(os.tmpdir(), 'vault-brand-chrome-'));
  const login = path.join(directory, 'login'), brand = path.join(directory, 'brand'), template = path.join(directory, 'profile');
  const state = { requests: [], reports: [], launch: 0 };
  let port, child;
  // Git may check sources out with CRLF line endings (Windows); the Swift text has LF.
  const swift = fs.readFileSync(path.join(root, 'Sources/VaultApp/AccountBrowserService.swift'), 'utf8').replace(/\r\n/g, '\n');
  // The wait Vault's start page does before it opens Steam, taken from the app's own page.
  const wait = swift.split('private static let bootstrapHTML = #"""')[1].split('"""#')[0].match(/const branded=.*\n\s*const go=.*/)[0];
  const launcher = fs.readFileSync(path.join(root, 'Sources/VaultCore/AccountBrowser.swift'), 'utf8');
  // The list builds one switch as "--disable-features=" + disabledFeatures.joined(separator: ","), whose
  // "," literal would otherwise become a stray argument that Chrome opens as the first, active tab.
  const swiftConstant = name => launcher.match(new RegExp(`static let ${name} = "([^"]+)"`))[1];
  const features = [...launcher.split('public static let disabledFeatures = [')[1].split(']')[0].matchAll(/"([^"]+)"|([A-Za-z_]\w*)/g)].map(match => match[1] ?? swiftConstant(match[2]));
  const overhead = [...launcher.split('public static let lowOverheadArguments = [')[1].split(']')[0].matchAll(/"([^"]+)"/g)].map(match => match[1])
    .filter(argument => argument.startsWith('--')).map(argument => argument === '--disable-features=' ? argument + features.join(',') : argument);
  const flag = launcher.match(/brandFlag = "([^"]+)"/)[1], restore = launcher.match(/restoreFlag = "([^"]+)"/)[1];
  // The signal Vault closes a browser with. Chrome 158 saves no tabs when it gets SIGTERM instead.
  const closeSignal = launcher.match(/closeSignal = (SIG[A-Z]+)/)[1];
  // Windows has no signals: Node's kill() ends the process at once and Chrome saves nothing, and a request
  // to close the browser's windows (WM_CLOSE, what taskkill sends without /F) makes Chrome on Windows delete
  // its session cookies. Vault's Windows port asks the browser to end its session instead, after the time
  // Chrome needs to put its tabs on disk. The same is done here, with the waits and the one extra launch
  // switch of the port's own AccountBrowser.cs.
  let closeOnWindows, windowsSwitches = [];
  if (process.platform === 'win32') {
    const ported = fs.readFileSync(path.join(root, 'windows/src/Vault.Core/Browsing/AccountBrowser.cs'), 'utf8');
    const saveDelay = Number(ported.match(/const int SessionSaveMilliseconds = (\d+);/)[1]), helperWait = ported.match(/const double HelperExitWait = ([\d.]+);/)[1];
    const grace = ported.match(/CloseAsync\(string profile, string executable, double grace = ([\d.]+)/)[1];
    windowsSwitches = ['--enable-features=' + ported.match(/const string KeepSessionFeature = "([^"]+)";/)[1]];
    const script = path.join(directory, 'end-session.ps1');
    fs.writeFileSync(script, END_SESSION);
    closeOnWindows = async (child, profile) => {
      await sleep(saveDelay);
      spawnSync(path.join(process.env.SystemRoot, 'System32', 'WindowsPowerShell', 'v1.0', 'powershell.exe'),
        ['-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', script, String(child.pid), profile, grace, helperWait], { stdio: 'ignore' });
    };
  }
  const close = (child, profile) => closeOnWindows ? closeOnWindows(child, profile) : child.kill(closeSignal);
  const server = http.createServer((request, response) => {
    const url = new URL(request.url, 'http://localhost'), send = (type, body, extra) => { response.writeHead(200, { 'Content-Type': type, 'Cache-Control': 'no-store', 'Access-Control-Allow-Origin': '*', ...extra }); response.end(body); };
    if (url.pathname === '/report') { let body = ''; request.on('data', chunk => body += chunk); request.on('end', () => { state.reports.push(JSON.parse(body)); send('text/plain', 'ok'); }); return; }
    if (url.pathname === '/browser/capture') return send('text/html', `<!doctype html><title>start</title><script>const payload={brand:true},target={href:'http://localhost:${port}/top.html?tab=top-${state.launch}'};${wait}go();</script>`);
    // The start page's own icon goes to Vault's local server, before any site is opened.
    if ((request.headers.referer || '').includes('/browser/capture')) return send('text/plain', 'ok');
    state.requests.push({ url: request.headers.host.split(':')[0] + request.url, brand: request.headers['sec-ch-ua'], destination: request.headers['sec-fetch-dest'], cookie: request.headers.cookie });
    // Each tab keeps its name in its address: "top-1" was opened by launch 1, so in launch 2 it is a reopened tab.
    const name = url.pathname.match(/^\/(top|frame|popup)\.html$/)?.[1], tab = (url.searchParams.get('tab') || '').replace(/[^a-z0-9-]/g, '');
    if (name) return send('text/html', `<!doctype html><meta charset=utf-8><title>${name}</title><body>${name}${name === 'top' ? `<iframe src="http://127.0.0.1:${port}/frame.html?tab=${tab}"></iframe>` : ''}`
      + `<script>const PORT=${port},TAB='${tab}',LAUNCH=${state.launch};</script><script src="/check.js?ctx=${name}"></script>`,
      // A session cookie, as a site's sign-in often is. Only launch 1 sets it, so a later launch has it only if the browser kept it.
      state.launch === 1 && name === 'top' ? { 'Set-Cookie': 'signedin=1; Path=/' } : undefined);
    if (url.pathname === '/check.js') return send('text/javascript', CHECK);
    if (url.pathname === '/worker.js') return send('text/javascript', WORKER);
    if (url.pathname === '/sw.js') return send('text/javascript', SERVICE);
    send('text/plain', 'ok');
  });
  const isWorker = entry => /worker/.test(entry.destination || '') || /from=(worker|service)/.test(entry.url);
  const has = (run, ctx, tab) => run.reports.some(entry => entry.ctx === ctx && entry.tab === tab);
  // Opens a new tab the way Cmd+T does, then loads an address in it, as when a link is pasted into the address bar.
  async function type(profile, address) {
    const file = path.join(profile, 'DevToolsActivePort');
    for (let i = 0; i < 100 && !fs.existsSync(file); i++) await sleep(100);
    const [debug, browser] = fs.readFileSync(file, 'utf8').trim().split('\n');
    const socket = new WebSocket(`ws://127.0.0.1:${debug}${browser}`), waiting = new Map();
    await new Promise((resolve, reject) => { socket.onopen = resolve; socket.onerror = reject; });
    socket.onmessage = event => { const message = JSON.parse(event.data); waiting.get(message.id)?.(message.result || {}); };
    let id = 0;
    const send = (method, params, sessionId) => new Promise(resolve => { waiting.set(++id, resolve); socket.send(JSON.stringify({ id, method, params, sessionId })); });
    const { targetId } = await send('Target.createTarget', { url: 'chrome://newtab/' });
    await sleep(700);
    const { sessionId } = await send('Target.attachToTarget', { targetId, flatten: true });
    await send('Page.navigate', { url: address }, sessionId);
    socket.close();
  }
  async function open(profile, launch, wanted, typed) {
    state.requests = []; state.reports = []; state.launch = launch;
    child = spawn(chrome, [`--user-data-dir=${profile}`, '--profile-directory=Default', '--no-first-run', '--no-default-browser-check', restore, ...windowsSwitches, ...overhead,
      '--disable-popup-blocking', '--window-position=-3000,-3000', `--disable-extensions-except=${login},${brand}`, `--load-extension=${login},${brand}`, flag, ...(typed ? ['--remote-debugging-port=0'] : []),
      `http://127.0.0.1:${port}/browser/capture`], { stdio: 'ignore' });
    if (typed) {
      for (let i = 0; i < 120 && !has(state, 'top', `top-${launch}`); i++) await sleep(250);
      await type(profile, `http://localhost:${port}/top.html?tab=typed-${launch}`);
    }
    for (let i = 0; i < 120 && !wanted.every(([ctx, tab]) => has(state, ctx, tab)); i++) await sleep(250);
    await sleep(1500);
    // Vault closes an account browser this way, so its tabs come back next time.
    await close(child, profile);
    for (let i = 0; i < 80 && child.exitCode === null && child.signalCode === null; i++) await sleep(100);
    const run = { requests: state.requests.slice(), reports: state.reports.slice() };
    for (const [ctx, tab] of wanted) assert.ok(has(run, ctx, tab), `no reading from ${ctx} in ${tab}`);
    return run;
  }
  let expected, header;
  // What must hold for every tab. Returns the worker requests that carried the header although regular Chrome sends none.
  function check(run, launch, label) {
    const major = expected.match(/Google Chrome (\d+)/)[1], hints = run.reports[0].hints;
    for (const entry of run.reports) {
      const where = `${label}: ${entry.ctx} in ${entry.tab}`;
      assert.equal(entry.error, undefined, entry.error);
      for (const key of ['brands', 'json', 'blank', 'worker']) assert.equal(entry[key], expected, `${where} ${key}`);
      if (entry.ctx === 'top') assert.equal(entry.service, expected, `${where} service worker`);
      assert.match(entry.full, new RegExp(`Google Chrome ${major}\\.\\d+\\.\\d+\\.\\d+`), `${where} full version list`);
      assert.equal(entry.native, true, `${where} reads the brand from the browser itself`);
      assert.equal(entry.hints, hints, `${where} other values unchanged`);
    }
    const sent = run.requests.filter(entry => entry.brand !== undefined);
    assert.ok(sent.length >= 8, `${label}: page requests carry the header`);
    assert.deepEqual(sent.filter(entry => entry.brand !== header), [], `${label}: every header names Google Chrome in the right place`);
    assert.deepEqual(run.requests.filter(entry => !isWorker(entry) && entry.brand === undefined), [], `${label}: no page request lacks the header`);
    assert.ok(run.requests.filter(isWorker).length >= 4);
    // A tab opened by a page or by hand is reached after its page has started; its workers still get the (correct) header.
    const early = run.requests.filter(entry => isWorker(entry) && entry.brand !== undefined);
    assert.deepEqual(early.filter(entry => !new RegExp(`(popup\\.popup|\\.typed)-${launch}`).test(entry.url)), [], `${label}: only a tab opened by a page or by hand may send a brand header for its workers`);
    return early.length;
  }
  try {
    for (const [source, target, files] of [['Resources/LoginAssist', login, []], ['Resources/BrowserBrand', brand, ['brand.js']]]) {
      const packaged = spawnSync(python, [path.join(root, 'scripts/package-login-assist.py'), path.join(root, source), target, ...files], { encoding: 'utf8' });
      assert.equal(packaged.status, 0, packaged.stderr);
    }
    await new Promise(resolve => server.listen(0, '0.0.0.0', resolve)); port = server.address().port;

    // 1. A new profile, as for a new Steam sign-up.
    const first = await open(template, 1, [['top', 'top-1'], ['frame', 'top-1'], ['popup', 'popup-1']]);
    expected = first.reports.find(entry => entry.ctx === 'top').brands;
    assert.match(expected, /Google Chrome \d+/);
    assert.match(expected, /Chromium \d+/);
    assert.equal(expected.split(' | ').length, 3);
    header = expected.split(' | ').map(item => item.replace(/^(.*) (\S+)$/, '"$1";v="$2"')).join(', ');
    let early = check(first, 1, 'new profile'), headers = first.requests.filter(entry => entry.brand !== undefined).length;
    const shared = new Set(first.reports.map(entry => entry.shared));

    // 2. The same profile again. Vault's restore flag makes the browser bring its old tabs and session cookies
    // back. The tabs come back before any extension can act, so they are held and then loaded once. Each round
    // starts from the profile exactly as launch 1 left it, and also opens a new tab by hand.
    const rounds = Number(process.env.VAULT_BRAND_REOPENS || 3);
    for (let round = 1; round <= rounds; round++) {
      const profile = path.join(directory, `reopen-${round}`);
      fs.cpSync(template, profile, { recursive: true, verbatimSymlinks: true, filter: source => !path.basename(source).startsWith('Singleton') });
      const again = await open(profile, 2, [['top', 'top-1'], ['frame', 'top-1'], ['popup', 'popup-1'], ['top', 'top-2'], ['frame', 'top-2'], ['popup', 'popup-2'], ['top', 'typed-2'], ['frame', 'typed-2']], true);
      early += check(again, 2, `reopen ${round}`);
      for (const page of ['top.html?tab=top-1', 'popup.html?tab=popup-1'])
        assert.equal(again.requests.filter(entry => entry.destination === 'document' && entry.url.endsWith(page)).length, 1, `reopen ${round}: ${page} is fetched exactly once`);
      assert.match(again.requests.find(entry => entry.url.endsWith('top.html?tab=top-1')).cookie || '', /signedin=1/, `reopen ${round}: the session cookie from launch 1 is still sent`);
      headers += again.requests.filter(entry => entry.brand !== undefined).length;
      for (const entry of again.reports) shared.add(entry.shared);
      fs.rmSync(profile, { recursive: true, force: true });
    }
    console.log(`PASS: ${expected} in ${headers} request headers, pages, frames, pop-ups, blank frames, workers and service workers; a new profile and ${rounds} reopened ones, each with its old tabs and session cookie back and a hand-opened tab; both extensions loaded.`);
    console.log(`Not covered by the browser's override: shared workers report "${[...shared].join(' / ')}".`);
    console.log(`Worker requests that carried the header, from tabs opened by a page or by hand (regular Chrome sends none): ${early}.`);
  } finally {
    if (child && child.exitCode === null && child.signalCode === null) child.kill('SIGKILL');
    await new Promise(resolve => server.close(resolve));
    await sleep(300);
    fs.rmSync(directory, { recursive: true, force: true });
  }
})().catch(error => { console.error(error); process.exitCode = 1; });
