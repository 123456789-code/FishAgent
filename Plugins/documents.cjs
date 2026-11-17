'use strict';
const path = require('node:path');
const {run,register} = require('./confined.cjs');
exports.name = 'fish-documents';
exports.inject = ['tools','shell','sandboxPolicy','sandbox'];
// 注册文档文字提取和 PDF 页面查看工具。
exports.apply = ctx => {
register(ctx,'document_read','分页读取 Fish 目录中的 PDF、DOCX、XLSX、PPTX 正文。先用 QQ 媒体工具保存附件。PDF 的 page 从 1 开始；offset 从 0 开始。文字缺失、乱码或图表可调用 document_view 看原页或放大。', {path:{type:'string'},page:{type:'integer',minimum:1},offset:{type:'integer',minimum:0}},['path'],async (args,exec)=>{
  const page=args.page??1, offset=args.offset??0, root=process.env.FISH_DOMAIN_ROOT;
  if(typeof args.path!=='string'||!Number.isSafeInteger(page)||page<1||!Number.isSafeInteger(offset)||offset<0) throw Error('无效路径、页码或偏移。');
  const full=path.resolve(root,args.path), relative=path.relative(root,full);
  if(!relative || path.isAbsolute(relative) || relative.split(path.sep)[0]===".." || relative.includes(":")) throw Error("只读 Fish 内的普通文件。");
  const reply=await run(ctx,exec,[path.join(__dirname,'document-reader.py'),root,full,String(page),String(offset)]);
  if(reply.exitCode!==0) throw Error((reply.stdout||reply.stderr||'文档解析失败').slice(-1000));
  return JSON.parse(reply.stdout);
});
ctx.tools.register({
  name:'document_view', description:'查看 Fish 内 PDF 指定页的原图。表格、乱码或文字缺失时使用；box 可放大区域，依次是左、上、右、下，范围 0～1。',
  parameters:{type:'object',properties:{path:{type:'string'},page:{type:'integer',minimum:1},box:{type:'array',items:{type:'number'},minItems:4,maxItems:4}},required:['path','page'],additionalProperties:false},
  timeoutMs:40000,
  output:{schema:{type:'object'},render:(_args,value)=>[{type:'text',text:value.caption},{type:'image',attachment:value.attachment}]},
  // 渲染请求的 PDF 页面或选区并返回图片附件。
  async execute(args,exec){
    const root=process.env.FISH_DOMAIN_ROOT;
    const full=path.resolve(root,args.path), relative=path.relative(root,full);
    if(!relative || path.isAbsolute(relative) || relative.split(path.sep)[0]==='..' || relative.includes(':') || path.extname(full).toLowerCase()!=='.pdf') throw Error('只读 Fish 内 PDF');
    const encoded=Buffer.from(JSON.stringify({...args,path:full})).toString('base64');
    const response=await run(ctx,exec,[path.join(__dirname,'pdf-view.py'),root,encoded],4*1024*1024);
    if(response.exitCode!==0) throw Error((response.stderr || response.stdout || '页面渲染失败').slice(-400));
    if(response.truncated) throw Error('图像过大，请缩小区域');
    const result=JSON.parse(response.stdout);
    const image=result.content[1];
    const attachments=ctx.get('attachments');
    if(!attachments) throw Error('DSH 附件服务不可用');
    const [attachment]=await attachments.saveImages([{data:Buffer.from(image.data,'base64'),mediaType:'image/jpeg'}]);
    return {caption:result.content[0].text,attachment};
  }
});
};


