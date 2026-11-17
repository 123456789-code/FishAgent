'use strict';
const fs = require('node:fs');
const path = require('node:path');
const name = 'fish-budget';
// 注册人格提示和模型调用额度检查。
function apply(ctx) {
  // The session projection compares the literal section on each step, including after compaction.
  // Use SQLite as the single source so a persona_patch takes effect on the next model step.
  const { DatabaseSync } = require('node:sqlite');
  const memory = new DatabaseSync(path.join(process.env.FISH_STATE_DIR, 'memory-service', 'memory.sqlite'), { readOnly: true });
  memory.exec('PRAGMA busy_timeout=5000');
  const current = memory.prepare("SELECT body FROM latest WHERE id='persona' AND state='active'");
  ctx.effect(() => () => memory.close());
  ctx.systemPrompt.section({
    name: 'fish:persona',
    order: ctx.systemPrompt.getSectionOrder('DEPLOYMENT_PERSONA_PREFIX') + 0.5,
    interpolate: false,
    text: () => current.get()?.body ?? ''
  });
  // DSH 每次组装系统提示时读取宿主签发的本轮身份，用户文本无法覆盖此段。
  const accessFile = path.join(process.env.FISH_STATE_DIR,'turn-access.json');
  function readState(name, fallback) {
    try { return JSON.parse(fs.readFileSync(path.join(process.env.FISH_STATE_DIR,name),'utf8').replace(/^\uFEFF/,'')); }
    catch(error) { if(error.code==='ENOENT')return fallback; throw error; }
  }
  function budget(access) {
    const day=new Date().toLocaleDateString('en-CA',{timeZone:'Asia/Shanghai'});
    const old=readState('usage.json',{});
    const today=old.day===day ? old : {};
    const people=Object.assign(Object.create(null),today.byPrincipal);
    if(!today.byPrincipal)for(const [id,n] of Object.entries(today.people??{}))people['qq:'+id]=n;
    const limits=readState('quota-limits.json',{Level4PerPerson:100,Level5PerPerson:20,Level5Total:200});
    const rules=readState('account-quotas.json',{});
    const shared=today.level5??0,count=today.count??0;
    if(![shared,count].every(n=>Number.isSafeInteger(n)&&n>=0))throw Error('每日用量记录无效');
    if(![limits.Level5Total,limits.Level4PerPerson,limits.Level5PerPerson].every(n=>Number.isInteger(n)&&n>=0&&n<=1000000))throw Error('每日额度配置无效');
    const poolRemaining=Math.max(0,limits.Level5Total-shared);
    function wallet(principal,level){
      if(!access.principal || access.principal==='unknown' || !Number.isInteger(level) || level<0 || level>5)level=5;
      const rule=rules[principal],used=people[principal]??0;
      const personal=rule?.DailyLimit ?? (level===5?limits.Level5PerPerson:level===4?limits.Level4PerPerson:-1);
      const pooled=rule?.Shared ?? (level===5);
      if(!Number.isSafeInteger(used)||used<0)throw Error('每日用量记录无效');
      if(!Number.isInteger(personal)||personal< -1||personal>1000000||typeof pooled!=='boolean')throw Error('每日额度配置无效');
      const remaining=Math.max(0,Math.min(personal===-1?Infinity:personal-used,pooled?poolRemaining:Infinity));
      return {principal,used,pooled,remaining};
    }
    const first=wallet(access.quotaPrincipal||access.principal||'unknown',access.quotaLevel??access.level);
    const second=access.fallbackPrincipal && access.fallbackPrincipal!==first.principal ? wallet(access.fallbackPrincipal,access.fallbackLevel) : null;
    const selected=first.remaining>0 || !second ? first : second;
    const remaining=Math.min(first.remaining+(second?.remaining??0), first.pooled && second?.pooled ? poolRemaining : Infinity);
    const source=access.groupQuota?(selected===first?'群账号':'个人账号'):'当前账号';
    return {day,people,count,shared,...selected,remaining,source,sourceRemaining:selected.remaining};
  }
  ctx.systemPrompt.section({
    name:'fish:sender', order:ctx.systemPrompt.getSectionOrder('DEPLOYMENT_PERSONA_PREFIX')+0.6, interpolate:false,
    text:()=> {
      const sender=fs.existsSync(accessFile)?JSON.parse(fs.readFileSync(accessFile,'utf8')):{trust:'third',level:5,principal:'unknown'};
      if(sender.workId){
        const {remaining,source,sourceRemaining}=budget(sender);
        sender.quota_source=source;
        if(sender.groupQuota && source==='个人账号')sender.quota_status='群额度已耗尽，本次使用发言人的个人额度。';
        else if(sender.groupQuota && sourceRemaining===1 && remaining>1)sender.quota_status='这是最后一次群额度，后续调用将使用发言人的个人额度。';
        if(Number.isFinite(remaining))sender.daily_remaining_calls=remaining;
        if(remaining<=1)sender.budget_notice='可用额度即将耗尽，后续来信可能因额度被宿主拦下。请在最后一次调用保存 checkpoint 并决定如何收尾。';
      }
      return '当前回合的宿主身份字段，以此判定来源和权限：'+JSON.stringify(sender);
    }
  });
  const file = path.join(process.env.FISH_STATE_DIR, 'usage.json');
  // 仅计入当前宿主会话的已提交步骤。
  function meter(workId,kind,text) {
    if(typeof workId !== 'string' || !/^[0-9A-F]{64}$/.test(workId))return;
    const db = new DatabaseSync(path.join(process.env.FISH_STATE_DIR,'messages.sqlite'));
    try {
      db.exec('PRAGMA busy_timeout=5000');
      db.prepare("INSERT INTO work_events(work,kind,text,phase,time) VALUES(?,?,?,'started',?)").run(workId,kind,text,new Date().toISOString());
    } finally { db.close(); }
  }
  ctx.on('session/event',(session,event)=>{
    if(event.type!=='step/start'||!fs.existsSync(accessFile))return;
    const access=JSON.parse(fs.readFileSync(accessFile,'utf8'));
    const sessionFile=path.join(process.env.FISH_STATE_DIR,'session.json');
    if(fs.existsSync(sessionFile) && JSON.parse(fs.readFileSync(sessionFile,'utf8'))===session.header.id)
      meter(access.workId,'step',String(event.data.step));
  });
  ctx.on('llm/stream', (_options, next) => {
    const reset = path.join(process.env.FISH_STATE_DIR, 'memory-reset.pending');
    if (fs.existsSync(reset)) throw Error('Memory context rotation pending.');
    // DSH owns token-based compaction. Capacity pressure must never set a forgetting barrier.
    const access=readState('turn-access.json',{});
    const {day,people,principal,count,shared,used,pooled,remaining}=budget(access);
    if(remaining===0){
      meter(access.workId,'quota_blocked','可用额度已耗尽，宿主拦下本次模型调用。');
      throw Error('今日模型调用额度已用完');
    }
    people[principal]=used+1;
    fs.writeFileSync(file + '.tmp', JSON.stringify({day,count:count+1,level5:shared+Number(pooled),byPrincipal:people}));
    fs.renameSync(file + '.tmp', file);
    meter(access.workId,'model_call','');
    return next();
  });
}
module.exports = { name, inject: ['systemPrompt'], apply };

