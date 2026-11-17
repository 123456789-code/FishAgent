'use strict';
const {run,register} = require('./confined.cjs');
exports.name = 'fish-python';
exports.inject = ['tools','shell','sandboxPolicy','sandbox'];
// 注册在领地沙箱中执行 Python 的工具。
exports.apply = ctx => register(ctx,'python_run','在 Fish 的 DSH 文件写入沙箱执行 Python 3。当前目录是 Fish；单次 30 秒，较长程序请先写入领地脚本再用 runpy 执行。', {code:{type:'string',maxLength:5000}},['code'],async ({code}, exec)=>{
  if(typeof code !== 'string' || !code.length || Buffer.byteLength(code)>5000) throw Error('每次最多 5000 UTF-8 字节。');
  const encoded=Buffer.from(code).toString('base64');
  return run(ctx,exec,['-c',"import base64;exec(compile(base64.b64decode('"+encoded+"'),'<fish>','exec'))"]);
});
