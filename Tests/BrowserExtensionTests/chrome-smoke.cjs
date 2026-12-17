// Opt-in integration check: VAULT_TEST_CHROME=/path/to/chrome node chrome-smoke.cjs
// Uses a temporary profile, fake credentials, and intercepted Steam documents.
// No real Steam request or account is used, and debug access is test-only.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const http = require('node:http');
const crypto = require('node:crypto');
const { spawn, spawnSync } = require('node:child_process');
const root = path.resolve(__dirname, '../..');
const chrome = process.env.VAULT_TEST_CHROME;
// macOS runs python3. Windows has no real python3 command (only a Store stub), so its test
// runner names the interpreter in VAULT_PYTHON.
const python = process.env.VAULT_PYTHON || 'python3';
// macOS brings a newly launched Chrome to the front. Windows keeps a browser that a background
// process starts behind the foreground window, and Chrome then reports its pages hidden, which
// pauses capture. Chrome's testing switch treats such an occluded window as visible.
const visibleWindow = process.platform === 'win32' ? ['--disable-backgrounding-occluded-windows'] : [];
// Windows has no process groups to signal; end a still-running browser and its child processes instead.
const endBrowser = child => process.platform === 'win32'
  ? child.exitCode === null && child.signalCode === null &&
    spawnSync(path.join(process.env.SystemRoot, 'System32', 'taskkill.exe'), ['/pid', String(child.pid), '/T', '/F'], { stdio: 'ignore' })
  : process.kill(-child.pid, 'SIGTERM');
if (!chrome) throw Error('Set VAULT_TEST_CHROME to a Chrome for Testing executable.');
const extensionSource = path.join(root, 'Resources/LoginAssist');
const manifest = JSON.parse(fs.readFileSync(path.join(extensionSource, 'manifest.json')));
const extensionID = crypto.createHash('sha256').update(Buffer.from(manifest.key, 'base64')).digest().subarray(0, 16).toString('hex').replace(/[0-9a-f]/g, c => String.fromCharCode(97 + parseInt(c, 16)));
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
async function until(check) {
  for (let i = 0; i < 100; i++) { const result = await check(); if (result) return result; await sleep(200); }
  throw Error(`Chrome smoke check timed out: ${check.toString().slice(0,180)}`);
}
async function connect(url) {
  const ws = new WebSocket(url);
  await new Promise((resolve, reject) => { ws.onopen = resolve; ws.onerror = reject; });
  let id = 0;
  const pending = new Map();
  const client = { ws, event: () => {}, send(method, params = {}) {
    return new Promise((resolve, reject) => {
      const requestID = ++id;
      const timer = setTimeout(() => { pending.delete(requestID); reject(Error(`CDP timeout: ${method}`)); }, 10000);
      pending.set(requestID, value => { clearTimeout(timer); value.error ? reject(Error(value.error.message)) : resolve(value.result); });
      ws.send(JSON.stringify({ id: requestID, method, params }));
    });
  } };
  ws.onmessage = event => {
    const value = JSON.parse(event.data);
    if (value.id) { pending.get(value.id)?.(value); pending.delete(value.id); }
    else client.event(value);
  };
  return client;
}
(async () => {
  const directory = fs.mkdtempSync(path.join(os.tmpdir(), 'vault-assist-smoke-'));
  let extension = path.join(directory, 'extension');
  const profile = path.join(directory, 'profile');
  let child, client;
  const captures = [], errors = [], statuses = [], failedSaves = [];
  let failRedemptionSaveOnce = false;
  const target = 'https://steamcommunity.com/login/home/';
  const swift = fs.readFileSync(path.join(root, 'Sources/VaultApp/AccountBrowserService.swift'), 'utf8');
  const html = swift.split('private static let bootstrapHTML = #"""')[1].split('"""#')[0];
  const server = http.createServer(async (request, response) => {
    if (/^\/new-tab-fixture-\d+$/.test(request.url) || request.url === '/favicon.ico') {
      response.writeHead(200, { 'Content-Type': 'text/html' }); response.end('<!doctype html><title>New tab fixture</title>New tab'); return;
    }
    if (request.url === '/browser/capture') {
      response.writeHead(200, { 'Content-Type': 'text/html', 'Content-Security-Policy': "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; frame-ancestors 'none'; base-uri 'none'" });
      // Keep the bootstrap tab in place until interception is attached. Its
      // real extension handshake runs unchanged; only successful navigation is held.
      response.end(html.replace('if(!passwords)go()});', "document.getElementById('status').textContent='HANDOFF_OK'});").replace('if(chrome.runtime.lastError||!response?.ok||(!passwords&&!response.captureReady)||response.protocolVersion!==2)', "globalThis.smokeLastError=chrome.runtime.lastError?.message || (response?.ok ? 'ok' : 'rejected');if(chrome.runtime.lastError||!response?.ok||(!passwords&&!response.captureReady)||response.protocolVersion!==2)")); return;
    }
    const headers = { 'Content-Type': 'application/json', 'Access-Control-Allow-Origin': `chrome-extension://${extensionID}`, 'Access-Control-Allow-Methods': 'POST', 'Access-Control-Allow-Headers': 'content-type', 'Access-Control-Allow-Private-Network': 'true' };
    if (request.method === 'OPTIONS') { response.writeHead(204, headers); response.end(); return; }
    try {
      const chunks = []; for await (const chunk of request) chunks.push(chunk);
      const body = JSON.parse(Buffer.concat(chunks));
      assert.equal(request.headers.origin, `chrome-extension://${extensionID}`);
      assert.equal(body.accountName, 'vault_test'); assert.equal(body.steamid64, '76561198000000001');
      assert.equal(body.accountID, '00000000-0000-0000-0000-000000000001');
      if (request.url === '/api/browser/capture/status') {
        assert.equal(body.token, 'C'.repeat(43)); assert.equal(body.value, undefined);
        assert.ok(['ready', 'signedOut', 'wrongAccount', 'unconfirmed'].includes(body.status));
        statuses.push({ detail: body.detail, status: body.status });
        response.writeHead(200, headers); response.end(JSON.stringify({ ok: true })); return;
      }
      if (request.url === '/api/browser/capture') {
        assert.equal(body.token, 'C'.repeat(43));
        assert.equal(body.observedSteamid64, '76561198000000001');
        assert.ok(['tradeURL', 'apiKey', 'profileURL', 'walletCode', 'gameKey'].includes(body.detail));
        if (['walletCode', 'gameKey'].includes(body.detail)) {
          assert.equal(body.pageUrl, 'https://store.steampowered.com/account/' + (body.detail === 'gameKey' ? 'registerkey' : 'redeemwalletcode'));
          assert.equal(body.redemptionConfirmed, true);
          if (failRedemptionSaveOnce) {
            failRedemptionSaveOnce = false; failedSaves.push(body.detail);
            response.writeHead(503, headers); response.end(JSON.stringify({ error: 'Fixture storage unavailable. Retry save.' })); return;
          }
        } else { assert.ok(body.pageUrl.startsWith('https://steamcommunity.com/')); }
        captures.push({ detail: body.detail, value: body.value });
        response.writeHead(200, headers); response.end(JSON.stringify({ ok: true, outcome: 'saved', message: body.detail === 'walletCode' ? 'Wallet code saved to Vault for future reference. It is marked as redeemed.' : 'Detail saved to Vault.' })); return;
      }
      throw Error('Unexpected endpoint: ' + request.url);
    } catch (error) { errors.push(error); response.writeHead(403, headers); response.end('{}'); }
  });
  try {
    await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
    const port = server.address().port;
    const launcher = fs.readFileSync(path.join(root, 'Sources/VaultCore/AccountBrowser.swift'), 'utf8');
    // The list builds one switch as "--disable-features=" + disabledFeatures.joined(separator: ","), whose
    // "," literal would otherwise become a stray argument that Chrome opens as the first, active tab.
    const swiftConstant = name => launcher.match(new RegExp(`static let ${name} = "([^"]+)"`))[1];
    const features = [...launcher.split('public static let disabledFeatures = [')[1].split(']')[0].matchAll(/"([^"]+)"|([A-Za-z_]\w*)/g)].map(match => match[1] ?? swiftConstant(match[2]));
    const overhead = [...launcher.split('public static let lowOverheadArguments = [')[1].split(']')[0].matchAll(/"([^"]+)"/g)].map(match => match[1])
      .filter(argument => argument.startsWith('--')).map(argument => argument === '--disable-features=' ? argument + features.join(',') : argument);
    const evaluate = async expression => (await client.send('Runtime.evaluate', { expression, returnByValue: true })).result?.value;
    async function start() {
      const payload = { protocolVersion: 2, extensionId: extensionID, accountID: '00000000-0000-0000-0000-000000000001', accountName: 'vault_test', steamid64: '76561198000000001', targetUrl: target, endpoint: `http://127.0.0.1:${port}/api/browser/capture`, token: 'C'.repeat(43), expiresAt: Date.now() + 3600000,
        selected: ['tradeURL', 'apiKey', 'profileURL', 'walletCode', 'gameKey'] };
      const url = `http://127.0.0.1:${port}/browser/capture#${encodeURIComponent(JSON.stringify(payload))}`;
      const debugFile = path.join(profile, 'DevToolsActivePort');
      fs.rmSync(debugFile, { force: true });
      child = spawn(chrome, [...overhead, '--profile-directory=Default', `--user-data-dir=${profile}`, '--no-first-run', '--no-default-browser-check', '--remote-debugging-port=0', `--disable-extensions-except=${extension}`, `--load-extension=${extension}`, ...visibleWindow, url], { detached: true, stdio: 'ignore' });
      await until(() => fs.existsSync(debugFile));
      const debugPort = fs.readFileSync(debugFile, 'utf8').split('\n')[0];
      const targetsURL = `http://127.0.0.1:${debugPort}/json/list`;
      const page = await until(async () => (await (await fetch(targetsURL)).json()).find(t => t.type === 'page' && t.url.startsWith(`http://127.0.0.1:${port}/browser/capture`)));
      client = await connect(page.webSocketDebuggerUrl);
      return until(async () => {
        const status = await evaluate("document.getElementById('status')?.textContent");
        return status && status !== 'Connecting your account’s autofill and autosave.' ? status : null;
      });
    }
    async function stop() {
      await client.send('Browser.close').catch(() => {}); client.ws.close(); client = null;
      await until(() => child.exitCode !== null || child.signalCode !== null);
      child = null;
    }
    // Seed an existing profile with the old worker, reproducing the user's
    // upgrade rather than testing only a fresh profile that has no cached code.
    fs.cpSync(extensionSource, extension, { recursive: true });
    // An unpacked extension must reload whenever the fingerprint changes, even
    // when its numeric version decreases (unlike a Web Store update).
    fs.writeFileSync(path.join(extension, 'manifest.json'), JSON.stringify({ ...manifest, version: '65535.65535.65535.65535' }));
    const legacy = fs.readFileSync(path.join(extension, 'background.js'), 'utf8').replace('launchFragmentMatches(from.hash, message)', '!from.hash');
    fs.writeFileSync(path.join(extension, 'background.js'), legacy);
    assert.match(await start(), /extension is not ready/);
    await stop();
    const packaged = spawnSync(python, [path.join(root, 'scripts/package-login-assist.py'), extensionSource, extension], { encoding: 'utf8' });
    assert.equal(packaged.status, 0, packaged.stderr);
    const packagedManifest = JSON.parse(fs.readFileSync(path.join(extension, 'manifest.json')));
    assert.notEqual(packagedManifest.background.service_worker, 'background.js');
    const upgradedStatus = await start();
    if (upgradedStatus !== 'HANDOFF_OK') {
      const debugPort = fs.readFileSync(path.join(profile, 'DevToolsActivePort'), 'utf8').split('\n')[0];
      const targets = await (await fetch(`http://127.0.0.1:${debugPort}/json/list`)).json();
      console.log('Handoff diagnostic:',await evaluate('JSON.stringify({runtime:!!globalThis.chrome?.runtime?.sendMessage,lastError:globalThis.smokeLastError})'));
      console.log('Extension worker count:', targets.filter(t => t.type === 'service_worker').length);
      for (const target of targets.filter(t => t.type === 'service_worker' && t.url.startsWith(`chrome-extension://${extensionID}/`))) {
        const worker = await connect(target.webSocketDebuggerUrl);
        const diagnostic = await worker.send('Runtime.evaluate', { expression: 'JSON.stringify({background:chrome.runtime.getManifest().background,hasFix:typeof launchFragmentMatches === "function",validation:validPreparation.toString().includes("launchFragmentMatches(from.hash, message)")})', returnByValue: true });
        console.log('Worker diagnostic:', diagnostic.result?.value); worker.ws.close();
      }
    }
    if (upgradedStatus !== 'HANDOFF_OK') {
      await client.send('Page.navigate', { url: 'chrome://extensions-internals/' });
      await sleep(1000);
      const installed = JSON.parse(await evaluate('document.body.innerText'));
      console.log('Installed extension:', JSON.stringify(installed.filter(e=>e.id === extensionID)));
      await client.send('Page.navigate', { url: 'chrome://extensions/' });
      await sleep(1000);
      const info = await client.send('Runtime.evaluate', { expression: `new Promise(resolve=>chrome.developerPrivate.getExtensionsInfo({includeDisabled:true,includeTerminated:true}, x=>resolve(x.filter(e=>e.id==='${extensionID}'))))`, awaitPromise:true, returnByValue:true });
      console.log('Extension errors:', JSON.stringify(info.result?.value?.map(e=>({manifestErrors:e.manifestErrors,runtimeErrors:e.runtimeErrors,background:e.views}))));
    }
    assert.equal(upgradedStatus, 'HANDOFF_OK');
    let steamFixture = `<!doctype html><html><body><form onsubmit="event.preventDefault();window.submits=(window.submits||0)+1;this.innerHTML='<input maxlength=1><input maxlength=1><input maxlength=1><input maxlength=1><input maxlength=1>'"><input type="text" name="username" autocomplete="username"><input type="password" autocomplete="current-password"><button type="submit">Sign in</button></form></body></html>`;
    client.event = event => {
      if (event.method === 'Fetch.requestPaused') client.send('Fetch.fulfillRequest', { requestId: event.params.requestId, responseCode: 200, responseHeaders: [{ name: 'Content-Type', value: 'text/html' }], body: Buffer.from(steamFixture).toString('base64') }).catch(error => errors.push(error));
    };
    await client.send('Fetch.enable', { patterns: [{ urlPattern: 'https://steamcommunity.com/*' }, { urlPattern: 'https://store.steampowered.com/*' }] });
    await client.send('Page.navigate', { url: target });
    await until(() => evaluate(`location.href === '${target}' && document.querySelector('input[type=password]')`));
    await sleep(1700);
    assert.equal(await evaluate(`document.querySelector('input[name=username]').value`), '');
    assert.equal(await evaluate(`document.querySelector('input[type=password]').value`), '');
    assert.equal(await evaluate('window.submits || 0'), 0);
    assert.equal(statuses.length, 0); assert.equal(captures.length, 0);
    const assertReadOnly = async () => {
      assert.equal(await evaluate(`Boolean(document.querySelector('[id^="vault-"]'))`), false, 'Vault must not add controls or notices to Steam pages');
    };
    await assertReadOnly();
    const header = `<script>var g_steamID = '76561198000000001';</script><div id="global_actions"><a class="user_avatar" href="https://steamcommunity.com/id/vault_fixture">Account</a></div>`;
    const tradeURL = 'https://steamcommunity.com/tradeoffer/new/?partner=39734273&token=Ab_c-123';
    steamFixture = `<!doctype html><html><body>${header}<input id="trade_offer_access_url" readonly value="${tradeURL.replace('&', '&amp;')}"></body></html>`;
    await client.send('Page.navigate', { url: 'https://steamcommunity.com/profiles/76561198000000001/tradeoffers/privacy' });
    await until(() => captures.length === 1);
    assert.deepEqual(captures[0], { detail: 'tradeURL', value: tradeURL });
    await assertReadOnly();
    await sleep(1700); assert.equal(captures.length, 1, 'Unchanged page sends no repeat saves');
    await client.send('Page.bringToFront');
    await evaluate(`document.querySelector('#trade_offer_access_url').value = '${tradeURL.replace('Ab_c-123', 'NewToken')}'`);
    await until(() => captures.length === 2);
    assert.equal(captures[1].value, tradeURL.replace('Ab_c-123', 'NewToken'));
    const apiKey = '0123456789ABCDEF0123456789ABCDEF';
    steamFixture = `<!doctype html><html><body>${header}<div id="bodyContents_ex"><h2>Your Steam Web API Key</h2><p>Key: ${apiKey}</p><p>Domain Name: vault-test.example</p></div></body></html>`;
    await client.send('Page.navigate', { url: 'https://steamcommunity.com/dev/apikey' });
    await until(() => captures.length === 3);
    assert.deepEqual(captures[2], { detail: 'apiKey', value: apiKey });
    await assertReadOnly();
    await assertReadOnly();
    steamFixture = `<!doctype html><html><body>${header}<h1>My profile</h1></body></html>`;
    await client.send('Page.navigate', { url: 'https://steamcommunity.com/id/vault_fixture' });
    await until(() => captures.length === 4);
    assert.deepEqual(captures[3], { detail: 'profileURL', value: 'https://steamcommunity.com/profiles/76561198000000001' });
    await client.send('Page.navigate', { url: 'https://steamcommunity.com/profiles/76561198000000002' });
    await sleep(1700); assert.equal(captures.length, 4, 'Another user’s profile is not captured');
    steamFixture = `<!doctype html><html><body>${header.replaceAll('76561198000000001', '76561198000000002')}<div id="bodyContents"><p>Key: ${apiKey}</p></div></body></html>`;
    await client.send('Page.navigate', { url: 'https://steamcommunity.com/dev/apikey' });
    await until(() => statuses.some(item => item.status === 'wrongAccount'));
    assert.equal(captures.length, 4);
    // Markup and success transition follow Steam's public redeemwalletcode.js.
    // No purchase, wallet request, or real wallet code is used.
    steamFixture = `<!doctype html><html><body>${header}
      <div id="wallet_current_balance">$0.00</div><div id="error_display" style="display:none"></div>
      <form id="wallet_code_form" onsubmit="event.preventDefault()"><input id="wallet_code"><a id="validate_btn" href="#" onclick="event.preventDefault();redeem()"><span>Continue</span></a><span id="validate_btn_in_progress" style="display:none">Working</span></form>
      <form id="address_form" style="display:none" onsubmit="event.preventDefault()"><button id="address_btn" type="button" onclick="redeem()">Confirm address</button><span id="address_btn_in_progress" style="display:none">Working</span></form>
      <div id="redirectStorePageModal" style="display:none"><h1>Success!</h1></div>
      <script>window.mode='success';function redeem(){document.querySelector('#validate_btn_in_progress').style.display='';setTimeout(()=>{
      document.querySelector('#validate_btn_in_progress').style.display='none';
      if(window.mode==='failure'){document.querySelector('#error_display').textContent='This code has already been redeemed.';document.querySelector('#error_display').style.display='';return;}
      document.querySelector('#error_display').style.display='none';
      if(window.mode==='address'){document.querySelector('#wallet_code_form').style.display='none';document.querySelector('#address_form').style.display='';return;}
      document.querySelector('#wallet_current_balance').textContent='$10.00';document.querySelector('#wallet_code').value='';document.querySelector('#wallet_code_form').style.display='';document.querySelector('#address_form').style.display='none';document.querySelector('#redirectStorePageModal').style.display='';},50);}</script>
      </body></html>`;
    await client.send('Page.navigate', { url: 'https://store.steampowered.com/account/redeemwalletcode' });
    await until(() => statuses.some(item => item.detail === 'walletCode' && item.status === 'ready')); await sleep(50);
    await evaluate(`document.querySelector('#wallet_code').value='AAAAA-BBBBB-CCCCC'`);
    await sleep(1700); assert.equal(captures.length, 4, 'Typing does not save a code');
    await evaluate(`document.querySelector('#validate_btn').click()`);
    await sleep(1700); assert.equal(captures.length, 4, 'An untrusted submission cannot capture a code');
    const click = async selector => {
      const point = await evaluate(`(()=>{const r=document.querySelector(${JSON.stringify(selector)}).getBoundingClientRect();return {x:r.x+r.width/2,y:r.y+r.height/2}})()`);
      await client.send('Input.dispatchMouseEvent', { type: 'mousePressed', ...point, button: 'left', clickCount: 1 });
      await client.send('Input.dispatchMouseEvent', { type: 'mouseReleased', ...point, button: 'left', clickCount: 1 });
    };
    await evaluate(`document.querySelector('#redirectStorePageModal').style.display='none';document.querySelector('#wallet_code').value='AAAAA-BBBBB-CCCCC';window.mode='failure'`);
    await click('#validate_btn');
    await until(() => statuses.some(item => item.detail === 'walletCode' && item.status === 'unconfirmed'));
    assert.equal(captures.length, 4, 'Failed and already-redeemed codes are not saved');
    await evaluate(`window.mode='address'`);
    await click('#validate_btn');
    await until(() => evaluate(`document.querySelector('#address_form').style.display === ''`));
    assert.equal(captures.length, 4, 'Wallet address setup is not a redemption');
    await evaluate(`window.mode='success'`);
    await click('#address_btn');
    await until(() => captures.length === 5);
    assert.deepEqual(captures[4], { detail: 'walletCode', value: 'AAAAA-BBBBB-CCCCC' });
    await assertReadOnly();
    await sleep(1700); assert.equal(captures.length, 5, 'Confirmed code is saved once');
    failRedemptionSaveOnce = true;
    await evaluate(`document.querySelector('#redirectStorePageModal').style.display='none';document.querySelector('#wallet_code').value='DDDDD-EEEEE-FFFFF'`);
    await click('#validate_btn');
    await until(() => failedSaves.length === 1);
    assert.equal(captures.length, 5, 'A failed save never displays success');
    await until(() => captures.length === 6);
    assert.deepEqual(captures[5], { detail: 'walletCode', value: 'DDDDD-EEEEE-FFFFF' });
    await assertReadOnly();
    // Activation markup follows Steam's public registerkey.js. All keys and
    // success/failure responses here are synthetic, with Steam requests blocked.
    steamFixture = `<!doctype html><html><body>${header}
      <div id="error_display" style="display:none"></div>
      <form id="registerkey_form" onsubmit="event.preventDefault()">
        <input id="product_key"><input type="checkbox" id="accept_ssa">
        <button id="register_btn" type="button" onclick="activate()">Continue</button>
        <span id="register_btn_in_progress" style="display:none">Working</span>
      </form><div id="receipt_form" style="display:none"><div id="registerkey_productlist"></div></div>
      <script>window.mode='success';function activate(){
        if(!document.querySelector('#accept_ssa').checked)return;
        document.querySelector('#register_btn_in_progress').style.display='';
        setTimeout(()=>{
          if(window.mode==='failure'){document.querySelector('#register_btn_in_progress').style.display='none';document.querySelector('#error_display').textContent='Already activated by another account.';document.querySelector('#error_display').style.display='';return;}
          document.querySelector('#error_display').style.display='none';
          document.querySelector('#registerkey_productlist').innerHTML='<div class="registerkey_lineitem">Fixture game</div>';
          document.querySelector('#registerkey_form').style.display='none';document.querySelector('#receipt_form').style.display='';
        },50);
      }
      function reset(){document.querySelector('#registerkey_form').style.display='';document.querySelector('#receipt_form').style.display='none';document.querySelector('#register_btn_in_progress').style.display='none';document.querySelector('#error_display').style.display='none';document.querySelector('#registerkey_productlist').replaceChildren();}
      </script></body></html>`;
    await client.send('Page.navigate', { url: 'https://store.steampowered.com/account/registerkey' });
    await until(() => statuses.some(item => item.detail === 'gameKey' && item.status === 'ready')); await sleep(50);
    await evaluate(`document.querySelector('#product_key').value='GGGGG-HHHHH-IIIII'`);
    await sleep(1700); assert.equal(captures.length, 6, 'Typing a game key does not save it');
    await click('#register_btn');
    await sleep(1700); assert.equal(captures.length, 6, 'An unchecked agreement is not an activation');
    await evaluate(`document.querySelector('#accept_ssa').checked=true;document.querySelector('#register_btn').click()`);
    await sleep(1700); assert.equal(captures.length, 6, 'Untrusted game-key submissions do not capture');
    await evaluate(`reset();window.mode='failure'`);
    await click('#register_btn');
    await until(() => statuses.some(item => item.detail === 'gameKey' && item.status === 'unconfirmed'));
    assert.equal(captures.length, 6, 'Already-used keys are not saved as activated');
    await evaluate(`reset();window.mode='success'`);
    await click('#register_btn');
    await until(() => captures.length === 7);
    assert.deepEqual(captures[6], { detail: 'gameKey', value: 'GGGGG-HHHHH-IIIII' });
    await assertReadOnly();
    await sleep(1700); assert.equal(captures.length, 7, 'Activation saves once');
    failRedemptionSaveOnce = true;
    await evaluate(`reset();document.querySelector('#product_key').value='JJJJJ-KKKKK-LLLLL'`);
    await click('#register_btn');
    await until(() => failedSaves.length === 2);
    assert.equal(captures.length, 7, 'Failed game-key persistence is not reported as saved');
    await until(() => captures.length === 8);
    assert.deepEqual(captures[7], { detail: 'gameKey', value: 'JJJJJ-KKKKK-LLLLL' });
    await assertReadOnly();
    // Launching further URLs with the same isolated profile must add tabs to
    // this window. Local fixture URLs keep this check entirely off Steam.
    const currentTarget = (await client.send('Target.getTargetInfo')).targetInfo.targetId;
    const firstWindow = (await client.send('Browser.getWindowForTarget', { targetId: currentTarget })).windowId;
    for (let i = 1; i <= 2; i++) {
      const url = `http://127.0.0.1:${port}/new-tab-fixture-${i}`;
      const launch = spawnSync(chrome, [...overhead, '--profile-directory=Default', `--user-data-dir=${profile}`, '--no-first-run', '--no-default-browser-check', url], { stdio: 'ignore', timeout: 10000 });
      assert.equal(launch.status, 0);
      const tab = await until(async () => (await client.send('Target.getTargets')).targetInfos.find(target => target.type === 'page' && target.url === url));
      assert.equal((await client.send('Browser.getWindowForTarget', { targetId: tab.targetId })).windowId, firstWindow, 'The same account should reuse its existing window');
    }
    const passwordPayload = { protocolVersion: 2, purpose: 'passwords', extensionId: extensionID,
      nonce: '00000000-0000-0000-0000-000000000123', targetUrl: 'chrome://password-manager/passwords', expiresAt: Date.now() + 60000 };
    await client.send('Page.navigate', { url: `http://127.0.0.1:${port}/browser/capture#${encodeURIComponent(JSON.stringify(passwordPayload))}` });
    await until(() => evaluate(`location.href === 'chrome://password-manager/passwords'`));
    assert.deepEqual(errors, []);
    console.log('PASS: read-only capture, Steam detail capture, account mismatch protection, confirmed wallet redemptions and game activations, save retry, native-only notices, untouched login forms, Chrome password-manager shortcut, and multiple new tabs in the same account window.');
  } catch (error) {
    if (client) {
      const diagnostic = await client.send('Runtime.evaluate', { expression: `JSON.stringify({url:location.href,text:document.body.innerText,hasVaultUI:Boolean(document.querySelector('[id^=vault-]'))})`, returnByValue: true }).catch(() => null);
      console.error('Synthetic page diagnostic:', diagnostic?.result?.value);
    }
    throw error;
  } finally {
    if (client) { await client.send('Browser.close').catch(() => {}); client.ws.close(); }
    if (child) { try { endBrowser(child); } catch {} }
    server.closeAllConnections(); await new Promise(resolve => server.close(resolve));
    await sleep(400);
    fs.rmSync(directory, { recursive: true, force: true });
  }
})().catch(error => { console.error(error.message); process.exitCode = 1; });
