'use strict';
const fs=require('node:fs/promises'),path=require('node:path');
const MD5=/^[a-f0-9]{32}$/i;
// 从缓存文件名或标识中提取 MD5。
function imageMd5(value){const match=String(value||'').match(/(?:^|[^a-f0-9])([a-f0-9]{32})(?:[^a-f0-9]|$)/i);return match?match[1].toLowerCase():null;}
// 根据文件头识别图片格式。
function mediaType(b){if(b.length>=8&&b.subarray(0,8).equals(Buffer.from([137,80,78,71,13,10,26,10])))return'image/png';if(b[0]===255&&b[1]===216&&b[2]===255)return'image/jpeg';if(/^GIF8[79]a/.test(b.subarray(0,6).toString('ascii')))return'image/gif';if(b.subarray(0,4).toString()==='RIFF'&&b.subarray(8,12).toString()==='WEBP')return'image/webp';throw Error('缓存不是支持的PNG/JPEG/WebP/GIF图片');}
// 判断候选路径是否位于缓存根目录内。
function inside(root,p){const r=path.relative(root,p);return r===''||r!=='..'&&!r.startsWith('..'+path.sep)&&!path.isAbsolute(r);}
// 按账号和图片摘要索引 QQ 缓存。
class ImageCache{
 // 保存缓存根目录并初始化索引。
 constructor(roots,{now=()=>Date.now()}={}){this.roots=roots.map(r=>({...r,path:path.resolve(r.path)}));this.now=now;this.index=new Map();this.scannedAt=0;}
 // 扫描各账号的原图和缩略图目录，刷新索引。
 async refresh(){
  const next=new Map();
  for(const root of this.roots){
   try{const real=await fs.realpath(root.path);if(path.relative(root.path,real)!=='')throw Error('QQ图片缓存根目录是联接，拒绝读取');}
   catch(e){if(e.code==='ENOENT')continue;throw e;}
   for(const month of await fs.readdir(root.path,{withFileTypes:true})){
    if(!month.isDirectory()||!/^\d{4}-\d{2}$/.test(month.name))continue;
    for(const quality of ['Ori','Thumb']){
     const dir=path.join(root.path,month.name,quality);let files;
     try{if(!inside(root.path,await fs.realpath(dir)))throw Error('图片缓存子目录越界');files=await fs.readdir(dir,{withFileTypes:true});}catch(e){if(e.code==='ENOENT')continue;throw e;}
     for(const f of files){if(!f.isFile())continue;const m=/^([a-f0-9]{32})(?:_(\d+))?\.(?:png|jpe?g|webp|gif)$/i.exec(f.name);if(!m)continue;const md5=m[1].toLowerCase(),entry={root:root.path,account:root.account,path:path.join(dir,f.name),quality,month:month.name,resolution:Number(m[2]||0)};if(!next.has(md5))next.set(md5,[]);next.get(md5).push(entry);}
    }
   }
  }
  for(const entries of next.values())entries.sort((a,b)=>(a.quality==='Ori'?0:1)-(b.quality==='Ori'?0:1)||b.resolution-a.resolution||b.month.localeCompare(a.month));
  this.index=next;this.scannedAt=this.now();
 }
 // 按账号范围查找并读取匹配的图片。
 async read(md5,accounts){
  if(!MD5.test(md5))throw Error('无效图片标识');md5=md5.toLowerCase();if(!this.scannedAt||this.now()-this.scannedAt>10000)await this.refresh();
  const candidates=(this.index.get(md5)||[]).filter(x=>accounts.includes(x.account));let lastError;
  for(const item of candidates){try{
   const real=await fs.realpath(item.path);if(!inside(item.root,real))throw Error('图片链接越过缓存目录');
   const stat=await fs.lstat(item.path);if(!stat.isFile()||stat.nlink>1||stat.size>8*1024*1024)throw Error('图片超过8MB或不是普通独立文件');
   const data=await fs.readFile(item.path);if(data.length>8*1024*1024)throw Error('图片超过8MB');
   return{data,mediaType:mediaType(data),name:md5+path.extname(item.path).toLowerCase(),thumbnail:item.quality!=='Ori'};
  }catch(e){lastError=e;}}
  throw Error(lastError?.message||'QQ本机尚未缓存此图；打开原消息图片后可再回顾');
 }
 // 在数量和大小限制内准备模型输入及缺图提示。
 async prepare(descriptors){
  const inputs=[],notices=[],seen=new Set();let bytes=0;
  for(const d of descriptors){
   if(!MD5.test(d.md5||'')){notices.push(d.source+'：缺少可定位图片标识，尚未取图。');continue;}
   if(seen.has(d.md5))continue;seen.add(d.md5);
   if(inputs.length>=4){notices.push(d.source+'：本轮图片数量上限4张，尚未看此图。');continue;}
   try{const image=await this.read(d.md5,d.accounts);if(bytes+image.data.length>20*1024*1024)throw Error('本轮图片总大小超过20MB');bytes+=image.data.length;inputs.push({...image,source:d.source});if(image.thumbnail)notices.push(d.source+'：使用QQ缩略缓存，细小文字可能不清楚。');}
   catch(e){notices.push(d.source+'：'+e.message);}
  }
  return{inputs,notices};
 }
}
// 从指定群和账号的消息中提取图片描述。
function groupImages(rows,config){const descriptors=[];for(const row of rows){if(row.account!==config.ownerId||!config.groups.includes(row.groupId))continue;for(const e of row.elements||[])if(e.type==='image')descriptors.push({md5:e.md5||imageMd5(e.name),accounts:[config.ownerId],source:`群${row.groupId} 消息${row.messageId||row.sequence} 图片${e.md5||e.name}`});}return descriptors;}
// 以最近的图片为先，将超出预算的旧图替换为文字提示。
function boundRequestImages(messages,max=4){let count=0;for(let i=messages.length-1;i>=0;i--){const content=messages[i].content;for(let j=content.length-1;j>=0;j--)if(content[j].type==='image'&&++count>max)content[j]={type:'text',text:'[此前图片已移出本轮视觉输入以控制开销，文字分析仍保留；需要细节时重新查询或发送图片。]'};}}
module.exports={ImageCache,imageMd5,groupImages,boundRequestImages,mediaType};
