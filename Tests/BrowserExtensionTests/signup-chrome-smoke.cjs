// Actual Chromium signup capture + packaged extension + compiled Swift native host.
// Only fake credentials and intercepted Steam documents in disposable profiles.
const assert = require('node:assert/strict');
const fs = require('node:fs'), path = require('node:path'), os = require('node:os');
const net = require('node:net'), http = require('node:http'), crypto = require('node:crypto');
const {spawn, spawnSync} = require('node:child_process');
const root = path.resolve(__dirname, '../..'), chrome = process.env.VAULT_TEST_CHROME;
if (!chrome) throw Error('Set VAULT_TEST_CHROME to Chrome for Testing.');
const sleep = ms => new Promise(resolve=>setTimeout(resolve,ms));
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
  const directory=fs.mkdtempSync(path.join(os.tmpdir(),'vault-signup-chrome-'));
  const socketDirectory=fs.mkdtempSync('/tmp/vault-native-');fs.chmodSync(socketDirectory,0o700);
  const profile=path.join(directory,'profile'),extension=path.join(directory,'extension'),brand=path.join(directory,'brand');
  const manifest=JSON.parse(fs.readFileSync(path.join(root,'Resources/LoginAssist/manifest.json')));
  const id=crypto.createHash('sha256').update(Buffer.from(manifest.key,'base64')).digest().subarray(0,16).toString('hex').replace(/[0-9a-f]/g,c=>String.fromCharCode(97+parseInt(c,16)));
  const hostDirectory=path.join(profile,'NativeMessagingHosts');fs.mkdirSync(hostDirectory,{recursive:true,mode:0o700});
  const helper=path.join(hostDirectory,'VaultBrowserBridge');fs.copyFileSync(path.join(root,'.build/debug/VaultBrowserBridge'),helper);fs.chmodSync(helper,0o700);
  const socketPath=path.join(socketDirectory,'bridge.sock'),token=crypto.randomBytes(32).toString('base64');
  fs.writeFileSync(path.join(hostDirectory,'binding.json'),JSON.stringify({socketPath,token,extensionOrigin:`chrome-extension://${id}`}),{mode:0o600});
  fs.writeFileSync(path.join(hostDirectory,'local.vault.browser.json'),JSON.stringify({name:'local.vault.browser',description:'Disposable fixture',path:helper,type:'stdio',allowed_origins:[`chrome-extension://${id}/`]}));
  const swift=fs.readFileSync(path.join(root,'Sources/VaultApp/AccountBrowserService.swift'),'utf8');
  const bootstrap=swift.split('private static let bootstrapHTML = #"""')[1].split('"""#')[0];
  const bootstrapServer=http.createServer((req,res)=>{res.writeHead(200,{'Content-Type':'text/html'});res.end(bootstrap);});
  const accountID='00000000-0000-0000-0000-000000000001', launchToken=crypto.randomBytes(32).toString('base64');
  const draft={},errors=[],actions=[];let armed=false,complete=false;
  const server=net.createServer(socket=>{
    let data=Buffer.alloc(0);socket.on('error',()=>{});socket.on('data',chunk=>{
      data=Buffer.concat([data,chunk]);if(data.length<4||data.length<4+data.readUInt32LE(0))return;
      try{
        const message=JSON.parse(data.subarray(4));assert.equal(message.token,token);
        const request=message.request;actions.push(request.action);
        // capture.js asks for the open account's context on every Steam page; this fixture browser has none.
        if(request.action==='context'){const body=Buffer.from(JSON.stringify({ok:false})),header=Buffer.alloc(4);header.writeUInt32LE(body.length);socket.end(Buffer.concat([header,body]));return;}
        assert.equal(request.accountID,accountID);
        const response={ok:true,signup:true,accountID,expiresAt:Date.now()+3600000};
        if(request.action==='prepareSignup'){assert.equal(request.launchToken,launchToken);armed=true;}
        else{
          assert.equal(armed,true);
          if(request.action==='signupCapture'){
            assert.match(request.pageURL,/^https:\/\/store.steampowered.com\/join\//);
            Object.assign(draft,request.registration);
          }else if(request.action==='signupComplete'){
            assert.equal(draft.submitted,true);assert.equal(request.observedAccountName,draft.login);
            assert.equal(request.observedSteamID,'76561198000000001');complete=true;response.complete=true;
          }else assert.equal(request.action,'signupContext');
        }
        const body=Buffer.from(JSON.stringify(response)),header=Buffer.alloc(4);header.writeUInt32LE(body.length);socket.end(Buffer.concat([header,body]));
      }catch(error){errors.push(error);socket.destroy();}
    });
  });
  let child,page,browser,worker;
  try{
    await new Promise(resolve=>server.listen(socketPath,resolve));
    await new Promise(resolve=>bootstrapServer.listen(0,'127.0.0.1',resolve));
    const packaged=spawnSync('python3',[path.join(root,'scripts/package-login-assist.py'),path.join(root,'Resources/LoginAssist'),extension],{encoding:'utf8'});
    assert.equal(packaged.status,0,packaged.stderr);
    // The brand extension is loaded too, as in the app, to show the two work together.
    const branded=spawnSync('python3',[path.join(root,'scripts/package-login-assist.py'),path.join(root,'Resources/BrowserBrand'),brand,'brand.js'],{encoding:'utf8'});
    assert.equal(branded.status,0,branded.stderr);
    child=spawn(chrome,[`--user-data-dir=${profile}`,'--headless=new','--no-first-run','--no-default-browser-check','--disable-background-networking','--disable-sync',
      '--no-proxy-server','--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE 127.0.0.1','--remote-debugging-port=0',`--disable-extensions-except=${extension},${brand}`,`--load-extension=${extension},${brand}`,'--silent-debugger-extension-api','about:blank'],{stdio:'ignore'});
    const debug=path.join(profile,'DevToolsActivePort');await until(()=>fs.existsSync(debug));
    const [port,browserPath]=fs.readFileSync(debug,'utf8').trim().split('\n');
    const targets=async()=>(await(await fetch(`http://127.0.0.1:${port}/json/list`)).json());
    browser=await connect(`ws://127.0.0.1:${port}${browserPath}`);
    page=await connect((await until(async()=>(await targets()).find(t=>t.type==='page'&&t.url==='about:blank'))).webSocketDebuggerUrl);
    const emailHTML=`<body data-fixture="email"><form><input id="email"><input id="reenter_email"><select id="country"><option value="TR">Türkiye</option></select><button id="verify" type="button" onclick="location.href='https://store.steampowered.com/join/completesignup?creationid=fixture'">Simulate email verification</button></form>`;
    const passwordHTML=`<body data-fixture="password"><form id="create_account" onsubmit="event.preventDefault();setTimeout(()=>location.href='https://store.steampowered.com/?created_account=1&snr=1_join_completesignup__64',100)"><input id="accountname"><input type="password" id="password"><input type="password" id="reenter_password"><button type="submit" id="createAccountButton">Create</button></form>`;
    const successHTML=`<body data-fixture="complete"><script>var g_steamID = '76561198000000001';</script><button id="account_pulldown">random-persona7x</button><div id="account_dropdown" style="display:none"><a href="https://store.steampowered.com/account/">Account details: <span class="account_name">fixture_signup</span></a></div>`;
    page.event=event=>{if(event.method==='Fetch.requestPaused'){
      const route=new URL(event.params.request.url).pathname;
      const html=route.includes('completesignup')?passwordHTML:route==='/join/'?emailHTML:successHTML;
      page.send('Fetch.fulfillRequest',{requestId:event.params.requestId,responseCode:200,responseHeaders:[{name:'Content-Type',value:'text/html'}],body:Buffer.from(html).toString('base64')}).catch(error=>errors.push(error));
    }};
    await page.send('Fetch.enable',{patterns:[{urlPattern:'https://store.steampowered.com/*'}]});
    await page.send('Page.enable');
    const payload={protocolVersion:2,purpose:'signup',brand:true,extensionId:id,accountID,launchToken,targetUrl:'https://store.steampowered.com/join/',expiresAt:Date.now()+120000};
    await page.send('Page.navigate',{url:`http://127.0.0.1:${bootstrapServer.address().port}/browser/capture#${encodeURIComponent(JSON.stringify(payload))}`});
    await until(()=>evaluate(page,"document.body?.dataset.fixture==='email'"));
    assert.equal(await evaluate(page,"navigator.userAgentData.brands.map(b=>b.brand).includes('Google Chrome')"),true,'the sign-up page sees the Google Chrome brand');
    const type=async(selector,text)=>{await click(page,selector);await page.send('Input.insertText',{text});};
    await type('#email','fixture@example.test');
    await until(()=>draft.email==='fixture@example.test');
    assert.equal(draft.country,'TR');
    await click(page,'#verify');
    await until(()=>evaluate(page,"document.body?.dataset.fixture==='password'"));
    await type('#accountname','fixture_signup');
    await type('#password','fixture password 123');
    await type('#reenter_password','fixture password 123');
    await until(()=>draft.password==='fixture password 123');
    assert.equal(draft.email,'fixture@example.test');
    assert.equal(draft.submitted,false);
    await click(page,'#createAccountButton');
    await until(()=>complete);
    assert.equal(draft.login,'fixture_signup');
    worker=await connect((await until(async()=>(await targets()).find(t=>t.type==='service_worker'&&t.url.startsWith(`chrome-extension://${id}/`)))).webSocketDebuggerUrl);
    const storage=await evaluate(worker,'chrome.storage.session.get(null)');
    assert.equal(JSON.stringify(storage).includes('fixture password'),false);
    assert.equal(JSON.stringify(storage).includes('fixture@example.test'),false);
    assert.equal(await evaluate(page,"document.querySelector('[id^=vault-]')===null"),true);
    assert.deepEqual(errors,[]);
    console.log('PASS: packaged extension + signed native bridge; trusted signup input and submission; email verification redirect; matching identity completion; no HTTP secrets or browser storage. Only intercepted fixture pages.');
  }finally{
    worker?.ws.close();page?.ws.close();
    if(browser){await browser.send('Browser.close').catch(()=>{});browser.ws.close();}
    if(child&&child.exitCode===null){child.kill('SIGTERM');await until(()=>child.exitCode!==null||child.signalCode!==null).catch(()=>{});}
    await new Promise(resolve=>server.close(resolve));await new Promise(resolve=>bootstrapServer.close(resolve));
    fs.rmSync(directory,{recursive:true,force:true});fs.rmSync(socketDirectory,{recursive:true,force:true});
  }
})().catch(error=>{console.error(error);process.exitCode=1;});
