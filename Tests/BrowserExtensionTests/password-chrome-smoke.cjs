// Actual Chromium popup + packaged extension + compiled Swift native host.
// Only fake credentials and intercepted Steam documents in disposable profiles.
const assert = require('node:assert/strict');
const fs = require('node:fs'), path = require('node:path'), os = require('node:os');
const net = require('node:net'), http = require('node:http'), crypto = require('node:crypto');
const {spawn, spawnSync} = require('node:child_process');
const root = path.resolve(__dirname, '../..'), chrome = process.env.VAULT_TEST_CHROME;
if (!chrome) throw Error('Set VAULT_TEST_CHROME to Chrome for Testing.');
const sleep = ms => new Promise(resolve=>setTimeout(resolve,ms));
// macOS runs python3. Windows has no real python3 command (only a Store stub), so its test
// runner names the interpreter in VAULT_PYTHON.
const python = process.env.VAULT_PYTHON || 'python3';
// The rest of this block is for Windows only; macOS never calls it.
const windows = process.platform === 'win32';
// What mode 0600 is on Windows: an access list that names the current user and nobody else.
function ownerOnly(file) {
  const system=path.join(process.env.SystemRoot,'System32');
  const sid=spawnSync(path.join(system,'whoami.exe'),['/user','/fo','csv','/nh'],{encoding:'utf8'}).stdout.trim().split(',').pop().replace(/"/g,'');
  const done=spawnSync(path.join(system,'icacls.exe'),[file,'/inheritance:r','/grant:r',`*${sid}:F`],{encoding:'utf8'});
  assert.equal(done.status,0,done.stdout+done.stderr);
}
// Chrome on Windows finds a native messaging host through the current user's registry, not in the profile
// folder, and has no switch to look elsewhere. The host name is registered for the time of the test, marked
// the way the Windows port marks its own registration (so the app repairs it if this test is killed), and
// what was there before is put back. Returns the function that does so.
function registerHost(manifestFile,directory) {
  const reg=(...args)=>spawnSync(path.join(process.env.SystemRoot,'System32','reg.exe'),args,{encoding:'utf8'});
  const undo=[];
  ['HKCU\\Software\\Google\\Chrome','HKCU\\Software\\Chromium'].forEach((base,index)=>{
    const hosts=base+'\\NativeMessagingHosts',key=hosts+'\\local.vault.browser';
    const created=[hosts,base].filter(name=>reg('query',name).status!==0);
    if(reg('query',key).status===0){
      const backup=path.join(directory,`registration-${index}.reg`);
      assert.equal(reg('export',key,backup,'/y').status,0);
      undo.push(()=>{reg('delete',key,'/f');reg('import',backup);});
    }else undo.push(()=>{
      reg('delete',key,'/f');
      // Only the keys this test created, deepest first, and only while nothing is in them (reg prints nothing for an empty key).
      for(const name of created){const left=reg('query',name);if(left.status===0&&left.stdout.trim()==='')reg('delete',name,'/f');}
    });
    assert.equal(reg('add',key,'/ve','/t','REG_SZ','/d',manifestFile,'/f').status,0);
    assert.equal(reg('add',key,'/v','VaultOwned','/t','REG_DWORD','/d','1','/f').status,0);
  });
  return ()=>undo.forEach(step=>step());
}
async function until(check) { for(let i=0;i<100;i++){const value=await check();if(value)return value;await sleep(100);}throw Error('Timed out: '+check.toString().slice(0,180)); }
async function connect(url) {
  const ws=new WebSocket(url);await new Promise((resolve,reject)=>{ws.onopen=resolve;ws.onerror=reject;});
  let id=0;const pending=new Map();
  const client={ws,event:()=>{},send(method,params={}){return new Promise((resolve,reject)=>{
    const requestID=++id,timer=setTimeout(()=>{pending.delete(requestID);reject(Error('CDP timeout: '+method));},10000);
    pending.set(requestID,result=>{clearTimeout(timer);result.error?reject(Error(result.error.message)):resolve(result.result);});
    ws.send(JSON.stringify({id:requestID,method,params}));
  });}};
  ws.onmessage=event=>{const value=JSON.parse(event.data);if(value.id){pending.get(value.id)?.(value);pending.delete(value.id);}else client.event(value);};
  return client;
}
const evaluate=async(client,expression)=>(await client.send('Runtime.evaluate',{expression,returnByValue:true,awaitPromise:true})).result?.value;
const click=async(client,selector)=>{
  const rect=await evaluate(client,`(()=>{const r=document.querySelector(${JSON.stringify(selector)}).getBoundingClientRect();return {x:r.x+r.width/2,y:r.y+r.height/2}})()`);
  await client.send('Input.dispatchMouseEvent',{type:'mousePressed',...rect,button:'left',clickCount:1});
  await client.send('Input.dispatchMouseEvent',{type:'mouseReleased',...rect,button:'left',clickCount:1});
};
(async()=>{
  const directory=fs.mkdtempSync(path.join(os.tmpdir(),'vault-password-chrome-'));
  // Windows has no folder for a socket: the channel is a named pipe, named as BrowserNativeServer of the Windows port names it.
  const socketDirectory=windows?null:fs.mkdtempSync('/tmp/vault-native-');if(socketDirectory)fs.chmodSync(socketDirectory,0o700);
  const profile=path.join(directory,'profile'), extension=path.join(directory,'extension'), brand=path.join(directory,'brand');
  const manifest=JSON.parse(fs.readFileSync(path.join(root,'Resources/LoginAssist/manifest.json')));
  const id=crypto.createHash('sha256').update(Buffer.from(manifest.key,'base64')).digest().subarray(0,16).toString('hex').replace(/[0-9a-f]/g,c=>String.fromCharCode(97+parseInt(c,16)));
  const hostDirectory=path.join(profile,'NativeMessagingHosts');fs.mkdirSync(hostDirectory,{recursive:true,mode:0o700});
  // On Windows one host serves every profile and is not copied into them: VAULT_TEST_BRIDGE names the built VaultBrowserBridge.exe.
  const helper=windows?process.env.VAULT_TEST_BRIDGE:path.join(hostDirectory,'VaultBrowserBridge');
  if(windows){if(!helper||!fs.existsSync(helper))throw Error('Set VAULT_TEST_BRIDGE to the built VaultBrowserBridge.exe.');}
  else{fs.copyFileSync(path.join(root,'.build/debug/VaultBrowserBridge'),helper);fs.chmodSync(helper,0o700);}
  const socketPath=windows?'\\\\.\\pipe\\vault-native-'+crypto.randomBytes(16).toString('hex'):path.join(socketDirectory,'bridge.sock');
  // Windows has no /tmp; the pictures go to the temporary folder there.
  const pictures=windows?os.tmpdir():'/tmp';
  const token=crypto.randomBytes(32).toString('base64');
  // The access list is set on the empty file, before the token is written into it.
  if(windows){fs.writeFileSync(path.join(hostDirectory,'binding.json'),'');ownerOnly(path.join(hostDirectory,'binding.json'));}
  fs.writeFileSync(path.join(hostDirectory,'binding.json'),JSON.stringify({socketPath,token,extensionOrigin:`chrome-extension://${id}`}),{mode:0o600});
  // On Windows the manifest lies outside the profile and the registry names it (registerHost, below).
  const manifestFile=path.join(windows?directory:hostDirectory,'local.vault.browser.json');let unregister;
  fs.writeFileSync(manifestFile,JSON.stringify({name:'local.vault.browser',description:'Disposable fixture',path:helper,type:'stdio',allowed_origins:[`chrome-extension://${id}/`]}));
  const calls=[],errors=[];let locked=false, receiptFixture=[], overlayCommand, overlayPage, overlayResult;
  let launchToken, fillToken;
  const swift=fs.readFileSync(path.join(root,'Sources/VaultApp/AccountBrowserService.swift'),'utf8');
  const bootstrap=swift.split('private static let bootstrapHTML = #"""')[1].split('"""#')[0];
  const bootstrapServer=http.createServer((req,res)=>{res.writeHead(200,{'Content-Type':'text/html'});res.end(bootstrap);});
  const account={ok:true,accountID:'00000000-0000-0000-0000-000000000001',accountName:'vault_fixture',displayName:'Fixture account',steamid64:'76561198000000001',hasPassword:true,hasGuard:true};
  const server=net.createServer(socket=>{
    let data=Buffer.alloc(0);socket.on('error',()=>{});socket.on('data',chunk=>{
      data=Buffer.concat([data,chunk]);if(data.length<4||data.length<4+data.readUInt32LE(0))return;
      try{
        const message=JSON.parse(data.subarray(4));assert.equal(message.token,token);const request=message.request;calls.push(request.action);
        let response=locked?{ok:false,error:'Vault is locked. Reopen this account’s browser after unlocking.'}:{...account};
        if(!locked&&request.action!=='context'){
          assert.equal(request.accountID,account.accountID);assert.equal(request.accountName,account.accountName);
          if(request.action==='overlayPoll'){
            overlayPage=request.overlayPage;
            if(overlayCommand){response.command=overlayCommand;overlayCommand=undefined;}
          }else if(request.action==='overlayResult'){
            overlayResult=request;
          }else if(request.action==='captureReceipts'){
            response.receipts=receiptFixture;
          }else if(request.action==='prepareLogin'){
            assert.equal(request.launchToken,launchToken);launchToken=null;
            fillToken=crypto.randomBytes(32).toString('base64');response.fillToken=fillToken;response.expiresAt=Date.now()+120000;
          }else{
            assert.match(request.pageURL,/^https:\/\/(steamcommunity.com|store.steampowered.com)\/login\//);
            if(request.action==='login'||request.action==='autoLogin'){
              if(request.action==='autoLogin'){assert.equal(request.launchToken,fillToken);fillToken=null;}
              response.password='fixture-password-123';
            }else{assert.equal(request.observedAccountName,account.accountName);response.code='7MQGM';response.expiresAt=Date.now()+25000;}
          }
        }
        const body=Buffer.from(JSON.stringify(response)),header=Buffer.alloc(4);header.writeUInt32LE(body.length);socket.end(Buffer.concat([header,body]));
      }catch(error){errors.push(error);socket.destroy();}
    });
  });
  let child,page,worker,popup,browser;
  try{
    if(windows)unregister=registerHost(manifestFile,directory);
    await new Promise(resolve=>server.listen(socketPath,resolve));
    await new Promise(resolve=>bootstrapServer.listen(0,'127.0.0.1',resolve));
    const packaged=spawnSync(python,[path.join(root,'scripts/package-login-assist.py'),path.join(root,'Resources/LoginAssist'),extension],{encoding:'utf8'});assert.equal(packaged.status,0,packaged.stderr);
    // The brand extension is loaded too, as in the app, to show the two work together.
    const branded=spawnSync(python,[path.join(root,'scripts/package-login-assist.py'),path.join(root,'Resources/BrowserBrand'),brand,'brand.js'],{encoding:'utf8'});assert.equal(branded.status,0,branded.stderr);
    // Chrome on Windows never finishes loading a toolbar popup while another program's window covers the browser, unless it is told not to look.
    child=spawn(chrome,[`--user-data-dir=${profile}`,'--profile-directory=Default','--no-first-run','--no-default-browser-check','--disable-background-networking','--disable-sync','--remote-debugging-port=0',...(windows?['--disable-features=CalculateNativeWinOcclusion']:[]),`--disable-extensions-except=${extension},${brand}`,`--load-extension=${extension},${brand}`,'--silent-debugger-extension-api','about:blank'],{stdio:'ignore'});
    const debug=path.join(profile,'DevToolsActivePort');await until(()=>fs.existsSync(debug));
    const [port,browserPath]=fs.readFileSync(debug,'utf8').trim().split('\n');
    const targets=async()=>(await (await fetch(`http://127.0.0.1:${port}/json/list`)).json());
    browser=await connect(`ws://127.0.0.1:${port}${browserPath}`);
    page=await connect((await until(async()=>(await targets()).find(t=>t.type==='page'&&t.url==='about:blank'))).webSocketDebuggerUrl);
    let html='';
    page.event=event=>{if(event.method==='Fetch.requestPaused'){
      const redirect=new URL(event.params.request.url).pathname==='/account/redeemwalletcode';
      page.send('Fetch.fulfillRequest',{requestId:event.params.requestId,responseCode:redirect?302:200,
        responseHeaders:redirect?[{name:'Location',value:'https://store.steampowered.com/login/'}]:[{name:'Content-Type',value:'text/html'}],body:Buffer.from(redirect?'':html).toString('base64')}).catch(error=>errors.push(error));
    }};
    await page.send('Fetch.enable',{patterns:[{urlPattern:'https://steamcommunity.com/*'},{urlPattern:'https://store.steampowered.com/*'}]});
    await page.send('Page.enable');
    const navigate=async markup=>{html=markup;await page.send('Page.navigate',{url:'https://store.steampowered.com/login/'});await until(()=>evaluate(page,`document.body?.dataset.fixture==='ready'`));};
    const autoNavigate=async markup=>{
      html=markup;launchToken=crypto.randomBytes(32).toString('base64');
      const payload={protocolVersion:2,purpose:'login',brand:true,extensionId:id,accountID:account.accountID,accountName:account.accountName,
        launchToken,targetUrl:'https://store.steampowered.com/account/redeemwalletcode',expiresAt:Date.now()+120000};
      await page.send('Page.navigate',{url:`http://127.0.0.1:${bootstrapServer.address().port}/browser/capture#${encodeURIComponent(JSON.stringify(payload))}`});
      await until(()=>evaluate(page,`document.body?.dataset.fixture==='ready'`));
    };
    worker=await connect((await until(async()=>(await targets()).find(t=>t.type==='service_worker'&&t.url.startsWith(`chrome-extension://${id}/`)))).webSocketDebuggerUrl);
    async function openPopup(){
      assert.equal(await evaluate(page,`!!document.querySelector('[id^="vault-"]')`),false);
      // A desktop app taking focus can dismiss Chrome's popup before CDP sees it.
      let target;
      for(let attempt=0;attempt<3&&!target;attempt++) {
        await evaluate(worker,`(async()=>{const [tab]=await chrome.tabs.query({url:'https://store.steampowered.com/login/'});await chrome.tabs.update(tab.id,{active:true});await chrome.windows.update(tab.windowId,{focused:true});await chrome.action.openPopup()})()`);
        for(let i=0;i<20&&!target;i++) { target=(await targets()).find(t=>t.url===`chrome-extension://${id}/popup.html`);if(!target)await sleep(100); }
      }
      assert.ok(target,'Chrome popup did not stay open');
      popup=await connect(target.webSocketDebuggerUrl);
      await until(()=>evaluate(popup,`document.getElementById('account').textContent!=='Connecting to Vault…'`));
    }
    const popupStatus=()=>evaluate(popup,`document.getElementById('status').textContent`);
    async function closePopup(){if(popup){await popup.send('Runtime.evaluate',{expression:'window.close()'}).catch(()=>{});popup.ws.close();popup=null;
      // On Windows the popup's window goes a moment after its page asked for it; the next popup must not be taken for this one.
      if(windows)await until(async()=>!(await targets()).some(t=>t.url===`chrome-extension://${id}/popup.html`));}}
    await navigate('<body data-fixture="ready"><input type="search" placeholder="Search the store"><form onsubmit="event.preventDefault();window.submitted=true"><label>Account<input name="username" autocomplete="username"></label><label>Password<input type="password"></label><button type="submit">Sign in</button></form></body>');
    await sleep(400);assert.equal(await evaluate(page,"document.querySelector('input[type=password]').value"),'');assert.equal(calls.includes('login'),false);
    await openPopup();assert.equal(await evaluate(popup,"document.getElementById('login').textContent"),'vault_fixture');
    const screenshot=await popup.send('Page.captureScreenshot');fs.writeFileSync(path.join(pictures,'vault-password-popup.png'),Buffer.from(screenshot.data,'base64'));
    await click(popup,'#fill-login');
    await until(async()=>/Login filled|Could not|Couldn’t|Unlock|changed|connect/.test(await popupStatus()));
    assert.equal(await popupStatus(),'Login filled. Click Sign in on Steam when ready.');
    assert.equal(await evaluate(page,"document.querySelector('[name=username]').value"),'vault_fixture');
    assert.equal(await evaluate(page,"document.querySelector('input[type=password]').value"),'fixture-password-123');
    assert.equal(await evaluate(page,'window.submitted===true'),false);
    await closePopup();
    // Steam's React layout can omit a form and leave the store search nearby.
    await navigate('<body data-fixture="ready"><input type="text" placeholder="Search the store"><div><div><label>Account<input type="text" id="react-login"></label></div><div><label>Password<input type="password"></label></div><button>Sign in</button></div></body>');
    await openPopup();await click(popup,'#fill-login');await until(async()=>/Login filled|Couldn’t|Could not/.test(await popupStatus()));
    assert.equal(await popupStatus(),'Login filled. Click Sign in on Steam when ready.');
    assert.equal(await evaluate(page,"document.querySelector('#react-login').value"),'vault_fixture');
    assert.equal(await evaluate(page,"document.querySelector('[placeholder]').value"),'');await closePopup();
    // No code is fetched and no Steam link is clicked by opening the toolbar popup.
    await navigate(`<body data-fixture="ready"><h2>Account: <strong>vault_fixture</strong></h2><div id="approval">Confirm in mobile app</div><a href="#" id="code" onclick="event.preventDefault();document.getElementById('approval').innerHTML='<div>${'<span><input maxlength=1></span>'.repeat(5)}</div>';this.remove()">Enter a code instead</a></body>`);
    await openPopup();assert.match(await popupStatus(),/Choose.*Enter a code instead/);
    assert.equal(await evaluate(popup,"document.getElementById('fill-guard').disabled"),true);
    assert.equal(await evaluate(page,"document.querySelectorAll('input').length"),0);
    assert.equal(calls.includes('guardCode'),false);await closePopup();
    await click(page,'#code');await openPopup();
    assert.equal(await evaluate(popup,"document.querySelector('#actions > :first-child').id"),'fill-guard');
    assert.equal(await evaluate(popup,"document.getElementById('fill-guard').textContent"),'Autofill code');
    assert.equal(calls.includes('guardCode'),false);
    const guardScreenshot=await popup.send('Page.captureScreenshot');fs.writeFileSync(path.join(pictures,'vault-guard-autofill-popup.png'),Buffer.from(guardScreenshot.data,'base64'));
    await click(popup,'#fill-guard');
    await until(async()=>/Current Guard code filled|Could not|Couldn’t|must show|Choose|changed|Unlock/.test(await popupStatus()));
    assert.equal(await popupStatus(),'Current Guard code filled.');
    assert.equal(await evaluate(page,"[...document.querySelectorAll('input')].map(x=>x.value).join('')"),'7MQGM');
    await closePopup();
    // The corner card automatically receives Guard metadata. A simulated native
    // click travels through the compiled bridge and fills without a Chrome popup.
    await navigate(`<body data-fixture="ready"><h2>Account: vault_fixture</h2><div>${'<input maxlength=1>'.repeat(5)}</div></body>`);
    // On Windows every native call starts two programs (cmd.exe, then the bridge), so the refresh the worker began by
    // itself when the page loaded is still running here, and a second call returns at once without asking Vault.
    // There the call waits for that one to end and starts its own in the same turn of the worker.
    await evaluate(worker, windows ? '(async()=>{for(let i=0;i<400&&overlayRefreshing;i++)await new Promise(done=>setTimeout(done,25));await refreshAutofillOverlay();})()' : 'refreshAutofillOverlay()');
    assert.equal(overlayPage.screen,'guard');assert.ok(overlayPage.documentID);
    assert.equal(await evaluate(page,"[...document.querySelectorAll('input')].map(x=>x.value).join('')"),'');
    overlayCommand={id:crypto.randomUUID(),kind:'guardCode'};
    await evaluate(worker,'refreshAutofillOverlay()');
    await until(()=>overlayResult?.success===true);
    assert.equal(await evaluate(page,"[...document.querySelectorAll('input')].map(x=>x.value).join('')"),'7MQGM');
    // Steam localizes the label when the browser language follows the proxy.
    for (const label of ['Konto:', 'Compte :', 'Аккаунт:']) {
      await navigate(`<meta charset="utf-8"><body data-fixture="ready"><h2>${label} <strong>vault_fixture</strong></h2><div>${'<input maxlength=1>'.repeat(5)}</div></body>`);
      await openPopup();await click(popup,'#fill-guard');
      await until(async()=>/Current Guard code filled|Could not|Couldn’t|must show|Choose|changed|Unlock/.test(await popupStatus()));
      assert.equal(await popupStatus(),'Current Guard code filled.',label);
      assert.equal(await evaluate(page,"[...document.querySelectorAll('input')].map(x=>x.value).join('')"),'7MQGM',label);await closePopup();
    }
    await navigate(`<body data-fixture="ready"><h2>Konto: different_account</h2><div>${'<input maxlength=1>'.repeat(5)}</div></body>`);
    await openPopup();assert.match(await popupStatus(),/another account/);await closePopup();
    const count=calls.filter(x=>x==='guardCode').length;
    await navigate(`<body data-fixture="ready"><h2>Account: different_account</h2><div>${'<input maxlength=1>'.repeat(5)}</div></body>`);
    await openPopup();assert.match(await popupStatus(),/another account/);
    assert.equal(await evaluate(popup,"document.getElementById('fill-guard').disabled"),true);
    assert.equal(calls.filter(x=>x==='guardCode').length,count);await closePopup();
    // Real app bootstrap, native grant exchange, redirect, and delayed React form.
    const form='<form onsubmit="event.preventDefault();window.submitted=true"><input name="username"><input type="password"><button type="submit">Sign in</button></form>';
    await autoNavigate(`<body data-fixture="ready"><div id="root"></div><script>setTimeout(()=>document.getElementById('root').innerHTML=${JSON.stringify(form)},1200)</script></body>`);
    await until(()=>evaluate(page,`document.querySelector('input[type=password]')?.value==='fixture-password-123'`));
    assert.equal(await evaluate(page,"document.querySelector('[name=username]').value"),'vault_fixture');
    assert.equal(await evaluate(page,'window.submitted===true'),false);
    const automaticCount=calls.filter(x=>x==='autoLogin').length;assert.equal(automaticCount,1);
    await navigate(`<body data-fixture="ready">${form}</body>`);await sleep(800);
    assert.equal(await evaluate(page,"document.querySelector('input[type=password]').value"),'');
    assert.equal(calls.filter(x=>x==='autoLogin').length,automaticCount);
    await autoNavigate(`<body data-fixture="ready">${form.replace('name="username"','name="username" value="other_account"')}</body>`);await sleep(800);
    assert.equal(await evaluate(page,"document.querySelector('[name=username]').value"),'other_account');
    assert.equal(await evaluate(page,"document.querySelector('input[type=password]').value"),'');
    assert.equal(calls.filter(x=>x==='autoLogin').length,automaticCount);
    await autoNavigate(`<body data-fixture="ready">${form.replace('type="password"','type="password" value="already-typed"')}</body>`);await sleep(800);
    assert.equal(await evaluate(page,"document.querySelector('input[type=password]').value"),'already-typed');
    assert.equal(calls.filter(x=>x==='autoLogin').length,automaticCount);
    // Full values come from the native app into popup UI only, including a
    // mismatch comparison and markup that must remain literal text.
    const now=Date.now();
    receiptFixture=[
      {id:'trade',detail:'tradeURL',label:'Trade URL',outcome:'saved',value:'https://steamcommunity.com/tradeoffer/new/?partner=39734273&token=fixture1',recordedAt:now},
      {id:'api',detail:'apiKey',label:'API key',outcome:'kept',value:'0123456789ABCDEF0123456789ABCDEF',observedValue:'FEDCBA9876543210FEDCBA9876543210',message:'Kept your saved API key.',recordedAt:now},
      {id:'game',detail:'gameKey',label:'Game key',outcome:'saved',value:'AAAAA-BBBBB-CCCCC',fieldLabel:'Game key activated 2026-09-06',recordedAt:now},
      {id:'wallet',detail:'walletCode',label:'Wallet code',outcome:'saved',value:'DDDDD-EEEEE-FFFFF',fieldLabel:'Wallet code redeemed 2026-09-06',recordedAt:now},
      {id:'profile',detail:'profileURL',label:'Profile URL',outcome:'alreadySaved',value:'https://steamcommunity.com/profiles/76561198000000001',recordedAt:now},
      {id:'literal',detail:'apiKey',label:'API key',outcome:'kept',value:'<img src=x onerror=window.receiptXSS=true>',observedValue:'fixture',recordedAt:now}
    ];
    await openPopup();await until(()=>evaluate(popup,"document.querySelectorAll('.receipt').length===6"));
    assert.equal(await evaluate(popup,"document.getElementById('account').textContent"),'Fixture account');
    assert.equal(await evaluate(popup,"document.querySelector('.receipt .value').textContent"),receiptFixture[0].value);
    assert.equal(await evaluate(popup,"document.querySelectorAll('.receipt.warning .value').length"),4);
    assert.equal(await evaluate(popup,"document.querySelector('.receipt img')===null && !window.receiptXSS"),true);
    assert.equal(await evaluate(popup,"document.documentElement.scrollWidth <= 398"),true);
    assert.equal(await evaluate(page,"document.querySelector('[id^=vault-]')===null"),true);
    const receiptShot=await popup.send('Page.captureScreenshot');fs.writeFileSync(path.join(pictures,'vault-save-receipts.png'),Buffer.from(receiptShot.data,'base64'));
    const workerStorage=await evaluate(worker,"chrome.storage.session.get(null)");
    assert.equal(JSON.stringify(workerStorage).includes(receiptFixture[0].value),false);
    locked=true;
    await until(()=>evaluate(popup,"document.querySelectorAll('.receipt').length===0"));
    assert.equal(await evaluate(popup,"document.getElementById('fill-login').disabled && document.getElementById('fill-guard').disabled"),true);
    await closePopup();await openPopup();assert.match(await popupStatus(),/locked/);
    assert.equal(await evaluate(popup,"document.getElementById('fill-login').disabled && document.getElementById('fill-guard').disabled"),true);
    assert.deepEqual(errors,[]);
    console.log('PASS: native save receipts for all five detail types, full-value mismatch comparison, safe text rendering, no browser secret storage, cleared on lock, native corner-card Guard fill; manual Guard and automatic login regressions. No real Steam requests.');
  }catch(error){if(popup)console.error('Popup status:',await evaluate(popup,"document.body.innerText").catch(()=>''));throw error;}
  finally{
    for(const client of [popup,worker,page])client?.ws.close();
    if(browser){await browser.send('Browser.close').catch(()=>{});browser.ws.close();}
    if(child&&child.exitCode===null){child.kill('SIGTERM');await until(()=>child.exitCode!==null||child.signalCode!==null).catch(()=>{});}
    unregister?.();
    // On Windows a file cannot be deleted while a browser process that is still ending has it open.
    await new Promise(resolve=>server.close(resolve));fs.rmSync(directory,{recursive:true,force:true,...(windows?{maxRetries:40,retryDelay:250}:{})});if(socketDirectory)fs.rmSync(socketDirectory,{recursive:true,force:true});
    await new Promise(resolve=>bootstrapServer.close(resolve));
  }
})().catch(error=>{console.error(error);process.exitCode=1;});
