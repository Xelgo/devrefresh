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
  const form={elements:{database:{value:"BP_dev_A"},targetDomain:{value:" CORP "}}};
  const controls={isConnected:true,querySelector:()=>form}, history={isConnected:true};
  const content={querySelector:id=>({"#domain-controls":controls,"#domain-history":history}[id] || {})};
  ctx.document.querySelector=()=>content;
  ctx.api=async (url,options)=>{
    if (options) {sent.push([url,JSON.parse(options.body)]);return sent[0][1];}
    return url.endsWith("/databases")?{cluster:"host",databases:["bp_dev_a"]}:[];
  };
  ctx.busy=(_form,work)=>work();
  ctx.result=()=>{};
  ctx.window={confirm:()=>false};
  await ctx.loadDomainChanges();
  const submit=()=>form.onsubmit({preventDefault(){}});
  submit();
  assert.equal(sent.length,0);
  ctx.window.confirm=()=>true;
  submit();
  assert.deepEqual(sent,[["/api/admin/reduction/domain-changes",{database:"bp_dev_a",targetDomain:"CORP",confirmed:true}]]);
});
