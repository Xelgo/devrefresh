const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");
const path = require("node:path");
function fixture() {
  const ctx = vm.createContext({
    document: {addEventListener(){}}, esc: x => String(x).replaceAll("<","&lt;"),
    formatDate: String, heading: () => "", clearTimeout(){}, setTimeout(){}
  });
  for (const file of ["dashboard.js","workflow.js","domain-change.js"]) {
    vm.runInContext(fs.readFileSync(path.join(__dirname,"../../src/DevRefresh/wwwroot",file),"utf8"),ctx);
  }
  return ctx;
}

test("domain tab shows selectable databases, results and log only when complete", () => {
  const ctx = fixture();
  assert.match(ctx.reductionHeader(),/data-reduction-tab="domain-change">Замена домена/);
  assert.match(ctx.domainForm({databases:["bp_dev_a"],cluster:"host"}),/value="bp_dev_a"/);
  assert.doesNotMatch(ctx.domainForm({databases:[],cluster:"host"}),/type="submit"/);
  const job = {id:"abc",stage:"test",target:"bp_dev_a",targetDomain:"CORP",status:"Running"};
  assert.doesNotMatch(ctx.domainHistory([job]),/Скачать журнал/);
  job.status="Failed";
  job.error="<img onerror=test>";
  const html=ctx.domainHistory([job]);
  assert.match(html,/domain-changes\/abc\/log/);
  assert.doesNotMatch(html,/<img/);
  assert.match(ctx.domainHistory([{...job,status:"Succeeded",error:null,result:{changed:5}}]),/пользователей ОС — 5/);
});

test("domain form requires confirmation and submits the selected existing database only", async () => {
  const ctx=fixture(), sent=[];
  const form={getAttribute:()=>null,elements:{database:{value:"BP_dev_A"},targetDomain:{value:" CORP "}}};
  const pause={}, restore={}, status={}, run={};
  const controls={isConnected:true,querySelector:id=>({"form":form,"#users-pause":pause,"#users-restore":restore,"#users-status":status}[id] || run)}, history={isConnected:true};
  const content={querySelector:id=>({"#domain-controls":controls,"#domain-history":history}[id] || {})};
  ctx.document.querySelector=()=>content;
  const jobs=[];
  ctx.api=async (url,options)=>{
    if (options) {sent.push([url,JSON.parse(options.body)]);return sent[0][1];}
    return url.endsWith("/databases")?{cluster:"host",databases:["bp_dev_a"]}:jobs;
  };
  ctx.busy=(_form,work)=>work();
  ctx.result=()=>{};
  ctx.toast=()=>{};
  ctx.window={confirm:()=>false};
  await ctx.loadDomainChanges();
  const submit=()=>form.onsubmit({preventDefault(){}});
  submit();
  pause.onclick();
  assert.equal(sent.length,0);
  assert.equal(restore.disabled,true);
  ctx.window.confirm=()=>true;
  submit();
  assert.deepEqual(sent,[["/api/admin/reduction/domain-changes",{database:"bp_dev_a",targetDomain:"CORP",confirmed:true}]]);
  await new Promise(setImmediate);
  jobs.push({kind:"user-check",id:"abc",target:"bp_dev_a",status:"Running",stage:"Пользователи временно убраны",result:{count:62,returnAt:"2026-12-29T12:20:00Z"}});
  pause.onclick();
  await new Promise(setImmediate);
  assert.deepEqual(sent[1],["/api/admin/reduction/domain-changes/users/pause",{database:"bp_dev_a",confirmed:true}]);
  assert.equal(restore.disabled,false);
  assert.equal(pause.disabled,true);
  assert.equal(run.disabled,true);
  assert.match(status.textContent,/62/);
  restore.onclick();
  assert.deepEqual(sent[2],["/api/admin/reduction/domain-changes/users/abc/restore",{database:"bp_dev_a",confirmed:true}]);
  await new Promise(setImmediate);
  form.elements.database.value="other";
  form.elements.database.oninput();
  assert.equal(restore.disabled,true);
});
