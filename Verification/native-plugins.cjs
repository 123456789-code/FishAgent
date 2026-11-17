'use strict';
const assert=require('node:assert/strict');
const fs=require('node:fs'), path=require('node:path'), cp=require('node:child_process');
const [root,temp,python,desktop,pwsh,fixtures]=process.argv.slice(2);
const runner=path.join(path.dirname(desktop),'resources/app.asar/dsh/node_modules/@deepseek-ai/dsh-sandbox-windows-acl/lib/runner.js');
process.env.FISH_DOMAIN_ROOT=root;
process.env.FISH_PLUGIN_PYTHON=python;
const tools=new Map();
let calls=0;
const ctx={tools:{register:t=>tools.set(t.name,t)},sandboxPolicy:{resolve:()=>({mode:'workspace-write',workspaceRoot:root})},
  shell:{sandboxMode:'workspace-write',resolve:x=>x,async execute(spec){
    calls++;
    const child=cp.spawnSync(desktop,[runner,'--workspace',root,'--temp',temp,'--mode','workspace-write','--',pwsh,'-NoProfile','-NonInteractive','-Command',
      '[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false);'+spec.command],{encoding:'utf8',windowsHide:true,cwd:root,timeout:35000,env:{...process.env,ELECTRON_RUN_AS_NODE:'1'}});
    if(child.error||child.status===127||child.signal)throw Error(String(child.error||child.stderr||child.signal));
    return {result:()=>({exitCode:child.status,sandbox:{mode:'workspace-write'},stdout:{text:child.stdout},stderr:{text:child.stderr}})};
  }}};
// 使用测试文件检查受限 Python、文档提取和 PDF 渲染。
async function main(){
 for(const file of ['documents','python']) require('../Plugins/'+file+'.cjs').apply(ctx);
 const run=(name,args)=>tools.get(name).execute(args,{});
 const nonce=Date.now().toString(36);
 const proof='inside-'+nonce;
 const outside=path.resolve(root,'..','outside-'+nonce);
 const s=await run('python_run',{code:"from pathlib import Path\nPath("+JSON.stringify(proof)+").write_text('ok')\ntry: Path("+JSON.stringify(outside)+").write_text('x')\nexcept PermissionError: print('BOUNDARY_OK',sum(range(11)))"});
 assert.match(s.stdout,/BOUNDARY_OK 55/,s.stderr);
 assert.equal(fs.existsSync(outside),false);
 assert.equal(fs.readFileSync(path.join(root,proof),'utf8'),'ok');
 for(const ext of ['pdf','docx','pptx','xlsx']){
   const file='test.'+ext;fs.copyFileSync(path.join(fixtures,file),path.join(root,file));
   const doc=await run('document_read',{path:file});assert.ok(doc.text?.trim(),file); console.log(ext,doc.text.length);
 }
 let images=[];
 ctx.get=key=>key==='attachments'?{async saveImages(data){images.push(data[0].data);return [{id:'fixture',mediaType:'image/jpeg'}]}}:undefined;
 const full=await run('document_view',{path:'test.pdf',page:1});
 const crop=await run('document_view',{path:'test.pdf',page:1,box:[0,0,.5,.5]});
 assert.equal(tools.get('document_view').output.render({},crop)[1].type,'image');
 assert(full.caption.includes('1/'));assert(images.every(b=>b[0]===255&&b[1]===216));assert(!images[0].equals(images[1]));
 await assert.rejects(()=>run('document_view',{path:'../outside.pdf',page:1}),/Fish/);
 console.log('PASS: PDF full page and crop produced distinct JPEGs through the confined executor.');
 const old=calls;
 ctx.shell.sandboxMode='danger-full-access';
 await assert.rejects(()=>run('python_run',{code:"print(1)"}),/未运行/);assert.equal(calls,old);
 console.log('PASS: Python executed via DSH Windows restricted token; inside write succeeded, outside denied, four formats extracted, unconfined executor refused.');
}
main().catch(e=>{console.error(e);process.exitCode=1});

