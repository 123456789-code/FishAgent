'use strict';
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

// 让生产插件使用内存文件及模拟 DSH 钩子，检验临界调用而不消耗真实额度。
const files = new Map();
const fakeFs = {
  existsSync: name => files.has(name),
  readFileSync(name) {
    if (!files.has(name)) throw Object.assign(new Error('missing'), {code:'ENOENT'});
    return files.get(name);
  },
  writeFileSync: (name,value) => files.set(name,value),
  renameSync(from,to) { files.set(to,files.get(from)); files.delete(from); }
};
const metrics=[];
class PersonaDb { exec() {} prepare() { return {get:()=>null,run:(...args)=>metrics.push(args)}; } close() {} }
const plugin = {exports:{}};
vm.runInNewContext(fs.readFileSync(path.join(__dirname,'../Budget.cjs'),'utf8'),{
  module:plugin, process:{env:{FISH_STATE_DIR:'scratch'}},
  require:name=>({'node:fs':fakeFs,'node:path':path,'node:sqlite':{DatabaseSync:PersonaDb}})[name]
});
const hooks={},sections={};
plugin.exports.apply({effect(){},systemPrompt:{getSectionOrder:()=>0,section:s=>{sections[s.name]=s;}},on:(name,fn)=>{hooks[name]=fn;}});
const hook=hooks['llm/stream'];
function use(level,principal,times) {
  files.set(path.join('scratch','turn-access.json'),JSON.stringify({level,principal}));
  for(let i=0;i<times;i++)hook({},()=>{});
}
for(let i=0;i<10;i++) {
  use(5,'qq:'+i,20);
  assert.throws(()=>use(5,'qq:'+i,1));
}
assert.throws(()=>use(5,'new',1));
use(4,'web:four',100);assert.throws(()=>use(4,'web:four',1));
for(let level=0;level<=3;level++)use(level,'web:'+level,201);
files.clear();
assert.throws(()=>use(9,'invalid',21));
files.clear();
for(let i=0;i<20;i++)hook({},()=>{});
assert.throws(()=>hook({},()=>{}));
files.clear();
files.set(path.join('scratch','quota-limits.json'),JSON.stringify({Level4PerPerson:2,Level5PerPerson:1,Level5Total:2}));
use(4,'qq:1',2);assert.throws(()=>use(4,'qq:1',1));
use(5,'qq:2',1);assert.throws(()=>use(5,'qq:2',1));use(5,'qq:3',1);assert.throws(()=>use(5,'qq:4',1));
files.set(path.join('scratch','quota-limits.json'),JSON.stringify({Level4PerPerson:3,Level5PerPerson:1,Level5Total:2}));
use(4,'qq:1',1);assert.throws(()=>use(4,'qq:1',1));
files.clear();
const quotaFile=path.join('scratch','account-quotas.json');
const accessFile=path.join('scratch','turn-access.json');
function callAs(principal,account,level){
  files.set(accessFile,JSON.stringify({principal,quotaPrincipal:'web:'+account,level,workId:'fixture'}));
  hook({},()=>{});
}
files.set(quotaFile,JSON.stringify({'web:admin':{DailyLimit:2,Shared:true},'web:guest':{DailyLimit:-1,Shared:false}}));
files.set(path.join('scratch','quota-limits.json'),JSON.stringify({Level4PerPerson:2,Level5PerPerson:1,Level5Total:2}));
callAs('qq:123','admin',1);
callAs('web:admin','admin',1);
assert.throws(()=>callAs('qq:123','admin',1));
assert.match(sections['fish:sender'].text(),/"daily_remaining_calls":0/);
assert.throws(()=>use(5,'web:pooled',1));
for(let i=0;i<4;i++)callAs('qq:456','guest',5);
files.set(quotaFile,JSON.stringify({'web:guest':{DailyLimit:4,Shared:false}}));
assert.throws(()=>callAs('web:guest','guest',5));
files.set(quotaFile,JSON.stringify({'web:guest':{DailyLimit:5,Shared:false}}));
callAs('web:guest','guest',5);
assert.throws(()=>callAs('web:guest','guest',5));
files.clear();
const fixture={workId:'C'.repeat(64),principal:'qq:23',level:5,groupQuota:true,quotaPrincipal:'web:room',quotaLevel:4,fallbackPrincipal:'web:member',fallbackLevel:1};
files.set(accessFile,JSON.stringify(fixture));
files.set(quotaFile,JSON.stringify({'web:room':{DailyLimit:1,Shared:true},'web:member':{DailyLimit:2,Shared:false}}));
assert.match(sections['fish:sender'].text(),/"daily_remaining_calls":3/);
hook({},()=>{});
assert.match(sections['fish:sender'].text(),/群额度已耗尽/);
hook({},()=>{});hook({},()=>{});
assert.throws(()=>hook({},()=>{}));
const charges=JSON.parse(files.get(path.join('scratch','usage.json')));
assert.deepEqual(charges.byPrincipal,{'web:room':1,'web:member':2});
assert.equal(charges.level5,1);
assert.ok(metrics.some(m=>m[1]==='quota_blocked'));
files.set(quotaFile,JSON.stringify({'web:room':{DailyLimit:100,Shared:true},'web:member':{DailyLimit:100,Shared:true}}));
files.set(path.join('scratch','quota-limits.json'),JSON.stringify({Level4PerPerson:100,Level5PerPerson:20,Level5Total:2}));
assert.match(sections['fish:sender'].text(),/"daily_remaining_calls":1/);
hook({},()=>{});assert.throws(()=>hook({},()=>{}));
files.set(accessFile,JSON.stringify({...fixture,fallbackPrincipal:'web:room'}));
assert.throws(()=>hook({},()=>{}));
files.clear();metrics.length=0;
const workId='A'.repeat(64);
files.set(path.join('scratch','turn-access.json'),JSON.stringify({workId,principal:'web:fixture',level:5}));
files.set(path.join('scratch','session.json'),JSON.stringify('owned'));
for(let step=1;step<=43;step++){
  hooks['session/event']({header:{id:'other'}},{type:'step/start',data:{step}});
  hooks['session/event']({header:{id:'owned'}},{type:'step/start',data:{step}});
}
assert.equal(metrics.filter(m=>m[1]==='step').length,43);
for(let i=0;i<19;i++)hook({},()=>{});
const identity=sections['fish:sender'].text();
assert.ok(identity.includes('"daily_remaining_calls":1') && identity.includes('checkpoint'));
assert.equal(metrics.filter(m=>m[0]===workId && m[1]==='model_call').length,19);
console.log('PASS: session-scoped step and call counters, last-call checkpoint warning.');
console.log('PASS: per-person 20/100, level 5 pool 200, unlimited levels 0–3, missing identity.');
