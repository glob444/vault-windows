const test = require('node:test');
const assert = require('node:assert/strict');
const vm = require('node:vm');
const fs = require('node:fs');
const source = fs.readFileSync(require('node:path').join(__dirname, '../../Resources/LoginAssist/background.js'), 'utf8');
function fixture() {
  const id = 'a'.repeat(32), listeners = {}, nativeCalls = [], fills = [], storage = {}, openedPopups = [];
  const url = 'https://steamcommunity.com/login/home/';
  let overlayCommand, overlayNavigate = false, documentID = 'document-a';
  let tab = { id: 1, url }, changeDuringRequest = false, inspected = { ok: true, planID: 'plan', observedAccountName: '', observedSteamID: '' };
  const account = { ok: true, accountID: 'account-a', accountName: 'first', displayName: 'First account', steamid64: '76561198000000001', hasPassword: true, hasGuard: true };
  const chrome = { runtime: { id, getURL: name => `chrome-extension://${id}/${name}`,
    onMessage: { addListener: f => listeners.message = f }, onMessageExternal: { addListener: f => listeners.external = f },
    sendNativeMessage: async (host, request) => {
      nativeCalls.push({host, request});
      if (request.action === 'context') return {...account};
      if (request.action === 'overlayPoll') {
        if (overlayNavigate) documentID = 'replacement-document';
        return {...account, command:overlayCommand};
      }
      if (request.action === 'overlayResult') return {ok:true};
      if (request.action === 'captureReceipts') return {...account, receipts:[{id:'receipt-a',value:'fixture-api-key'}], password:'must-not-escape'};
      if (request.action === 'prepareLogin') return {...account, fillToken:'native-fill-grant', expiresAt:Date.now()+120000};
      if (changeDuringRequest) tab = {id: 1, url: 'https://evil.test/'};
      return {...account, password: 'fake-password', code: '7MQGM', expiresAt: Date.now()+10000};
    } },
    windows:{getLastFocused:async()=>({focused:true})},
    action:{openPopup:async options=>openedPopups.push(options)},
    storage: {session: {get: async()=>storage, set: async value=>{assert.doesNotMatch(JSON.stringify(value),/fake-password|7MQGM/);Object.assign(storage,value);},remove:async key=>delete storage[key]}},
    tabs: {query: async()=>[tab], get: async()=>tab, sendMessage: async(id, message, options)=>{
      assert.equal(options.documentId, 'document-a');
      if (message.type === 'VAULT_FILL_CONTEXT') return {kind:'login'};
      if (message.type === 'VAULT_FILL_INSPECT') return inspected;
      fills.push(message); return {ok:true};
    }}, scripting: {executeScript: async()=>[{frameId:0,documentId:documentID}]}};
  const runtime = vm.createContext({chrome, URL, Date, Number, Promise, Math, Boolean, AbortSignal});
  vm.runInContext(source, runtime);
  const popup = {id, url: chrome.runtime.getURL('popup.html')};
  const send = (message, sender=popup) => new Promise(resolve=>{
    if (listeners.message(message,sender,resolve)===false) resolve({ok:false});
  });
  return {refresh:()=>vm.runInContext('refreshAutofillOverlay()',runtime), overlayClick:()=>overlayCommand={id:'native-click',kind:'guardCode'}, replaceOverlayDocument:()=>overlayNavigate=true, send,popup,nativeCalls,fills,account,openedPopups,setTab:value=>tab=value,changeDuringRequest:()=>changeDuringRequest=true,
    storage, prepare:(message,sender)=>new Promise(resolve=>listeners.external(message,sender,resolve)),
    content:{id,url,tab:{id:1,url},frameId:0,documentId:'document-a'},
    launch:{type:'VAULT_PREPARE_LOGIN',protocolVersion:2,extensionId:id,accountID:account.accountID,accountName:account.accountName,
      launchToken:'L'.repeat(43)+'=',expiresAt:Date.now()+120000,targetUrl:url},
    rejectInspection:()=>inspected={ok:false,error:'Wrong account'},
    request:{type:'VAULT_PASSWORD_FILL',kind:'login',accountID:'account-a',accountName:'first',tabID:1,pageURL:url}};
}
test('only the extension popup can request credentials, never a page or content script',async()=>{
  const f=fixture();
  for(const sender of [{...f.popup,url:'https://steamcommunity.com/login/'},{...f.popup,tab:{id:1}},{...f.popup,id:'b'.repeat(32)}]){
    assert.equal((await f.send(f.request,sender)).ok,false);
  }
  assert.equal(f.nativeCalls.length,0);
});
test('the removed in-page popup command is rejected without retrieving credentials',async()=>{
  const f=fixture();
  assert.equal((await f.send({type:'VAULT_OPEN_POPUP'},f.content)).ok,false);
  assert.equal(f.openedPopups.length,0);
  assert.equal(f.nativeCalls.length,0);assert.equal(f.fills.length,0);
  for (const sender of [{...f.content,url:'https://evil.test/'},{...f.content,frameId:1},{...f.content,tab:{id:2}}]) {
    assert.equal((await f.send({type:'VAULT_OPEN_POPUP'},sender)).ok,false);
  }
  assert.equal(f.openedPopups.length,0);
});
test('save receipts are native-bound and available only to the popup without storing values',async()=>{
  const f=fixture(), message={type:'VAULT_CAPTURE_RECEIPTS',accountID:f.account.accountID,accountName:f.account.accountName};
  for(const sender of [f.content,{...f.popup,url:'https://steamcommunity.com/'},{...f.popup,id:'b'.repeat(32)}]) {
    assert.equal((await f.send(message,sender)).ok,false);
  }
  assert.equal(f.nativeCalls.length,0);
  const response=await f.send(message);
  assert.equal(response.receipts[0].value,'fixture-api-key');assert.equal(response.password,undefined);
  assert.deepEqual(f.nativeCalls.map(x=>x.request.action),['captureReceipts']);
  assert.equal(JSON.stringify(f.storage).includes('fixture-api-key'),false);
  assert.equal((await f.send({...message,accountID:'account-b'})).ok,false);
  assert.equal(f.fills.length,0);
});
test('an authorized launch fills its own account and tab once without a popup or secret in storage',async()=>{
  const f=fixture(), sender={tab:{id:1},frameId:0,url:'http://127.0.0.1:4321/browser/capture'};
  assert.equal((await f.send({type:'VAULT_AUTO_LOGIN'},f.content)).ok,false);
  assert.equal(f.nativeCalls.length,0);
  assert.equal((await f.prepare(f.launch,sender)).ok,true);
  assert.equal((await f.prepare(f.launch,sender)).ok,true);
  assert.equal(f.nativeCalls.length,1);
  assert.equal((await f.send({type:'VAULT_AUTO_LOGIN'},{...f.content,tab:{id:2}})).ok,false);
  const result=await f.send({type:'VAULT_AUTO_LOGIN'},f.content);
  assert.equal(result.ok,true);assert.equal(result.password,undefined);
  assert.equal(f.fills[0].accountName,'first');
  assert.equal(f.nativeCalls.at(-1).request.action,'autoLogin');
  assert.equal(f.nativeCalls.at(-1).request.launchToken,'native-fill-grant');
  assert.equal((await f.send({type:'VAULT_AUTO_LOGIN'},f.content)).ok,false);
  assert.equal(f.fills.length,1);assert.equal(f.storage.vaultAutomaticLogin,undefined);
});
test('launch preparation rejects nonlocal pages and automatic fill rejects another document or expiry',async()=>{
  const f=fixture();
  assert.equal((await f.prepare(f.launch,{tab:{id:1},url:'https://steamcommunity.com/login/'})).ok,false);
  assert.equal(f.nativeCalls.length,0);
  await f.prepare(f.launch,{tab:{id:1},url:'http://127.0.0.1:4321/browser/capture'});
  assert.equal((await f.send({type:'VAULT_AUTO_LOGIN'},{...f.content,documentId:'replacement-document'})).ok,false);
  assert.equal(f.fills.length,0);
  await f.prepare(f.launch,{tab:{id:1},url:'http://127.0.0.1:4321/browser/capture'});
  f.storage.vaultAutomaticLogin.expiresAt=Date.now()-1;
  assert.equal((await f.send({type:'VAULT_AUTO_LOGIN'},f.content)).ok,false);
  assert.equal(f.fills.length,0);
});
test('bound account fills only the pinned document and no password returns to popup',async()=>{
  const f=fixture();
  const context=await f.send({type:'VAULT_PASSWORD_CONTEXT'});
  assert.equal(context.accountID,'account-a'); assert.equal(context.password,undefined);
  const result=await f.send(f.request);
  assert.equal(result.ok,true); assert.equal(result.password,undefined);
  assert.equal(f.fills[0].password,'fake-password'); assert.equal(f.fills[0].code,undefined);
  assert.equal(f.nativeCalls.at(-1).request.accountID,'account-a');
});
test('another selected account, tab, unsafe URL or failed inspection cannot request a password',async()=>{
  for(const change of [{accountID:'account-b'},{accountName:'second'},{tabID:2},{kind:'submit'}]){
    const f=fixture(); assert.equal((await f.send({...f.request,...change})).ok,false);
    assert.deepEqual(f.nativeCalls.map(x=>x.request.action),['context']);
  }
  const f=fixture(); f.rejectInspection(); assert.equal((await f.send(f.request)).ok,false);
  assert.deepEqual(f.nativeCalls.map(x=>x.request.action),['context']);
  const bad=fixture(); bad.setTab({id:1,url:'http://steamcommunity.com/login/'});
  assert.equal((await bad.send({...bad.request,pageURL:'http://steamcommunity.com/login/'})).ok,false);
});
test('navigation while the native helper answers discards the credential',async()=>{
  const f=fixture(); f.changeDuringRequest(); assert.equal((await f.send(f.request)).ok,false);
  assert.equal(f.fills.length,0);
});
test('Guard filling returns only a short-lived code to the bound document',async()=>{
  const f=fixture(); const result=await f.send({...f.request,kind:'guardCode'});
  assert.equal(result.ok,true); assert.equal(result.code,undefined);
  assert.equal(f.fills[0].code,'7MQGM'); assert.equal(f.fills[0].password,undefined);
});

test('native corner card appears using metadata only, without a credential request',async()=>{
  const f=fixture();await f.refresh();
  assert.deepEqual(f.nativeCalls.map(x=>x.request.action),['context','overlayPoll']);
  assert.equal(f.nativeCalls[1].request.overlayPage.screen,'login');
  assert.equal(f.nativeCalls[1].request.overlayPage.documentID,'document-a');
  assert.equal(f.fills.length,0);
});
test('native corner click reuses guarded fill and reports only success',async()=>{
  const f=fixture();f.overlayClick();await f.refresh();
  assert.equal(f.fills.length,1);assert.equal(f.fills[0].kind,'guardCode');
  const result=f.nativeCalls.at(-1).request;
  assert.equal(result.action,'overlayResult');assert.equal(result.success,true);
  assert.equal(result.password,undefined);assert.equal(result.code,undefined);
});
test('native click cannot fill a replacement document even at the same URL',async()=>{
  const f=fixture();f.overlayClick();f.replaceOverlayDocument();await f.refresh();
  assert.equal(f.fills.length,0);
  assert.equal(f.nativeCalls.some(x=>x.request.action==='guardCode'),false);
  assert.equal(f.nativeCalls.at(-1).request.success,false);
});
test('corner card does not inspect or send third-party page URLs',async()=>{
  const f=fixture();f.setTab({id:1,url:'https://next.backpack.tf/'});await f.refresh();
  const page=f.nativeCalls.at(-1).request.overlayPage;
  assert.equal(page.pageURL,undefined);assert.equal(page.documentID,undefined);
  assert.equal(f.fills.length,0);
});
