const test = require('node:test');
const assert = require('node:assert/strict');
const vm = require('node:vm');
const fs = require('node:fs');
const path = require('node:path');
const source = fs.readFileSync(path.join(__dirname,'../../src/DevRefresh/wwwroot/app.js'),'utf8')
  .replace(/\nstart\(\);\s*$/, '\n');
const creationSource = fs.readFileSync(path.join(__dirname,'../../src/DevRefresh/wwwroot/dev-create.js'),'utf8');

function context() {
  const content = {innerHTML:''};
  const listeners = {};
  class Form {}
  const ctx = vm.createContext({Date,Intl,AbortSignal,HTMLFormElement:Form,
    document:{querySelector:()=>content,addEventListener:(name,handler)=>{
      const previous=listeners[name];
      listeners[name]=previous?async event=>{await previous(event);await handler(event);}:handler;
    }},
    renderDashboardJobs:()=>{},setTimeout,clearTimeout});
  vm.runInContext(source,ctx);
  vm.runInContext(creationSource,ctx);
  vm.runInContext(`
    loadUpdatePanel=async()=>{};
    updateAuthenticationFields=()=>{};
    state.session={user:{isAdmin:true,ownerKey:'alice'}};
    state.settings={connection:{configured:false},devRas:{port:1545,pool:'dev'},windowsAuthentication:{enabled:true,autoSignIn:false},
      windowsAdmins:[],testContourOperators:['CORP\\\\alice'],localUsername:'admin',logRetentionDays:14};
  `,ctx);
  return {ctx,content,listeners,Form};
}

test('settings renders the shared test-contour role as an editable AD account list',()=>{
  const {ctx,content}=context();
  vm.runInContext('settingsPage()',ctx);
  assert.match(content.innerHTML,/name="testContourOperators"/);
  assert.match(content.innerHTML,/Обновление тестового контура \(_tk\)/);
  assert.match(content.innerHTML,/CORP\\alice/);
  assert.match(content.innerHTML,/Общий список для всех баз/);
  vm.runInContext(`state.settings.testContourOperators=['CORP\\\\<unsafe>'];settingsPage()`,ctx);
  assert.match(content.innerHTML,/&lt;unsafe&gt;/);
  assert.doesNotMatch(content.innerHTML,/<unsafe>/);
});

test('saving and clearing the role includes its list in the security API request',async()=>{
  const {ctx,listeners,Form}=context();
  const requests=[];
  ctx.capture=(url,options)=>{requests.push({url,body:JSON.parse(options.body)});};
  vm.runInContext(`api=async(url,options)=>capture(url,options);busy=async(form,action)=>action();
    session=async()=>{};navigate=async()=>{};toast=()=>{}`,ctx);
  const form=new Form();
  form.id='security-form';form.method='post';
  form.elements={windowsAdmins:{value:''},newPassword:{value:''},windowsEnabled:{checked:true},
    windowsAutoSignIn:{checked:false},testContourOperators:{value:'CORP\\alice\r\nCORP\\bob'}};
  await listeners.submit({target:form,preventDefault(){}});
  assert.equal(requests[0].url,'/api/admin/security');
  assert.deepEqual(requests[0].body.testContourOperators,['CORP\\alice','CORP\\bob']);
  form.elements.testContourOperators.value='';
  await listeners.submit({target:form,preventDefault(){}});
  assert.deepEqual(requests[1].body.testContourOperators,['']);
});

test('personal filter starts checked for domain admins and test contour operators only',()=>{
  const {ctx,content}=context();
  for(const [kind,isAdmin,canRefreshTestContour,expected] of [
    ['domain',true,false,true],['domain',false,true,true],
    ['domain',false,false,false],['local',true,false,false]
  ]) {
    ctx.user={kind,isAdmin,canRefreshTestContour};
    vm.runInContext('state.session.user=user; renderDatabaseInventory=()=>{}; databasePage()',ctx);
    assert.equal(content.innerHTML.includes('id="database-mine" checked>Мои базы'),expected);
  }
});

test('personal filter combines with search and preserves original details indices',()=>{
  const {ctx,listeners}=context();
  const mine={id:'database-mine',checked:true},search={id:'database-search',value:''};
  const count={},empty={};
  const controls={'#database-mine':mine,'#database-search':search,'#database-count':count,'#database-no-matches':empty};
  const rows=['bp_tk','bp_dev_bob','bp_dev_alice_upd','ut_dev_alice'].map(database=>({dataset:{database}}));
  ctx.document.querySelector=selector=>controls[selector];
  ctx.document.querySelectorAll=()=>rows;
  ctx.data=rows.map((row,i)=>({name:row.dataset.database,isMine:i>=2}));
  vm.runInContext('state.databases={databases:data};applyDatabaseFilters()',ctx);
  assert.deepEqual(rows.map(row=>row.hidden),[true,true,false,false]);
  assert.equal(count.textContent,'Показано баз: 2 из 4');
  search.value='  BP_ ';
  listeners.input({target:search});
  assert.deepEqual(rows.map(row=>row.hidden),[true,true,false,true]);
  assert.equal(vm.runInContext('openRefreshDialog=row=>row.name;inspectDatabase(2)',ctx),'bp_dev_alice_upd');
  search.value='tk';
  listeners.input({target:search});
  assert.equal(empty.hidden,false);
  mine.checked=false;
  listeners.change({target:mine});
  assert.deepEqual(rows.map(row=>row.hidden),[false,true,true,true]);
  assert.equal(empty.hidden,true);
});

test('refresh keeps the current screen while pending, unchanged or failed and ignores late replies',async()=>{
  const {ctx,content}=context();
  const button={disabled:false,isConnected:true,setAttribute(){},removeAttribute(){}};
  ctx.document.querySelector=selector=>selector==='[data-action="refresh"]'?button:content;
  let reply,requests=0,renders=0,message='';
  ctx.request=()=>{requests++;return new Promise(resolve=>{reply=resolve})};
  ctx.render=()=>{renders++};
  ctx.notify=value=>{message=value};
  vm.runInContext(`state.databases={databases:[{name:"old"}]};api=request;renderDatabaseInventory=render;toast=notify`,ctx);
  const load=()=>vm.runInContext('loadDatabases()',ctx);
  const pending=load();
  await load();
  assert.equal(requests,1);
  assert.equal(button.disabled,true);
  assert.equal(renders,0);
  assert.equal(vm.runInContext('state.databases.databases[0].name',ctx),'old');
  reply({databases:[{name:'old'}]});
  await pending;
  assert.equal(renders,0);
  assert.equal(button.disabled,false);
  const changed=load();
  reply({databases:[{name:'new'}]});
  await changed;
  assert.equal(renders,1);
  vm.runInContext('api=async()=>{throw new Error("offline")}',ctx);
  await load();
  assert.match(message,/offline/);
  vm.runInContext('api=request',ctx);
  const late=load();
  button.isConnected=false;
  reply({databases:[]});
  await late;
  assert.equal(renders,1);
  assert.equal(vm.runInContext('state.databases.databases[0].name',ctx),'new');
  button.isConnected=true;
  const beforeDelete=load();
  vm.runInContext('state.databases={databases:[]}',ctx);
  reply({databases:[{name:'new'}]});
  await beforeDelete;
  assert.equal(vm.runInContext('state.databases.databases.length',ctx),0);
  assert.equal(renders,1);
});

test('database list identifies shared test contour and keeps developer owner labels',()=>{
  const {ctx,content}=context();
  vm.runInContext(`state.databases={configured:true,databases:[
    {name:'uho_ke_tk',sourceKey:'uho_ke',ownerKey:'',state:'ONLINE',isTestContour:true},
    {name:'uho_ke_dev_alice',sourceKey:'uho_ke',ownerKey:'alice',state:'ONLINE',isTestContour:false}]};
    document.querySelector('#content').innerHTML=databaseResults(state.databases,state.databases.databases)`,ctx);
  assert.match(content.innerHTML,/uho_ke_tk/);
  assert.match(content.innerHTML,/<small>Тестовый контур<\/small>/);
  assert.match(content.innerHTML,/<small>alice<\/small>/);
});

test('settings exposes DT catalogs, IBCMD location, credentials, timeout and a harmless probe',()=>{
  const {ctx,content}=context();
  vm.runInContext(`state.settings.connection.dtRestore={enabled:true,backupDirectory:'D:\\\\dt',
    ibcmdDirectory:'C:\\\\1cv8\\\\bin',workingDirectory:'',infobaseUser:'Administrator',
    infobasePasswordConfigured:true,sqlUsername:'',sqlPasswordConfigured:false,timeoutMinutes:240};settingsPage()`,ctx);
  for(const name of ['dtEnabled','dtBackupDirectory','ibcmdDirectory','ibcmdWorkingDirectory',
    'ibcmdSqlUsername','ibcmdSqlPassword','ibcmdTimeoutMinutes'])
    assert.match(content.innerHTML,new RegExp(`name="${name}"`));
  assert.match(content.innerHTML,/data-action="test-ibcmd"/);
  assert.doesNotMatch(content.innerHTML,/name="ibcmdInfobase/);
  assert.match(content.innerHTML,/name="ibcmdTimeoutMinutes"[^>]*value="240"/);
});

test('database list displays a DT archive when no BAK is available',()=>{
  const {ctx,content}=context();
  vm.runInContext(`state.databases={configured:true,databases:[{name:'uho_ke_tk',sourceKey:'uho_ke',ownerKey:'',
    state:'ONLINE',isTestContour:true,dtBackup:{name:'uho_ke.dt',modifiedAt:'2026-11-18T12:00:00Z',size:123}}]};
    document.querySelector('#content').innerHTML=databaseResults(state.databases,state.databases.databases)`,ctx);
  assert.match(content.innerHTML,/uho_ke\.dt/);assert.match(content.innerHTML,/\.dt \/ IBCMD/);
  assert.doesNotMatch(content.innerHTML,/Файл не найден/);
});

test('post-restore settings assign domain rules to an archive type and BAK or DT format',()=>{
  const {ctx,content}=context();
  vm.runInContext(`state.settings.restorePipelines=[{server:'DEV-SQL',sourceType:'bp',archiveFormat:'dt',
    operations:[{kind:'windows-domain',targetDomain:'CORP'}]}];settingsPage()`,ctx);
  for(const name of ['sourceType','archiveFormat','rewriteDomain','targetDomain'])
    assert.match(content.innerHTML,new RegExp(`name="${name}"`));
  for(const kind of ['bak','dt'])
    assert.match(content.innerHTML,new RegExp(`<option value="${kind}">`));
  assert.match(content.innerHTML,/data-pipeline-edit="0"/);
  assert.match(content.innerHTML,/>bp<small>/);
});

test('pipeline submit sends checkbox state, target domain and archive type',async()=>{
  const {ctx,listeners,Form}=context();const requests=[];
  ctx.capture=(url,options)=>requests.push({url,body:JSON.parse(options.body)});
  vm.runInContext('api=async(url,options)=>capture(url,options);busy=async(form,action)=>action();navigate=async()=>{};toast=()=>{}',ctx);
  const form=new Form();form.id='restore-pipeline-form';form.method='post';
  form.elements={sourceType:{value:' bp '},archiveFormat:{value:'bak'},rewriteDomain:{checked:true},targetDomain:{value:' CORP '}};
  await listeners.submit({target:form,preventDefault(){}});
  assert.deepEqual(requests[0],{url:'/api/admin/restore-pipelines',body:{sourceType:'bp',archiveFormat:'bak',rewriteDomain:true,targetDomain:'CORP'}});
  form.elements.rewriteDomain.checked=false;
  await listeners.submit({target:form,preventDefault(){}});
  assert.equal(requests[1].body.rewriteDomain,false);
});
