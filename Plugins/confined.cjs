'use strict';
const path = require('node:path');
// 将单个参数转义为 PowerShell 单引号字符串。
const quote = value => "'" + String(value).replaceAll("'", "''") + "'";

// Use the installed DSH confined executor for BOTH tools. Never spawn an unrestricted Python.
async function run(ctx, exec, argv, output_limit = 65536) {
  const root = process.env.FISH_DOMAIN_ROOT;
  const policy = ctx.sandboxPolicy.resolve(exec.agent ? {session: exec.agent.session} : {});
  if (ctx.shell.sandboxMode !== 'workspace-write' || policy.mode !== 'workspace-write' ||
      !root || path.relative(root, policy.workspaceRoot) !== '' || policy.additionalWritableRoots?.length)
    throw Error('Fish 的限定写入环境不可用；未运行 Python。');
  const command = '& ' + [process.env.FISH_PLUGIN_PYTHON, '-I', '-B', '-X', 'utf8', ...argv].map(quote).join(' ') + '; exit $LASTEXITCODE';
  const spec = ctx.shell.resolve({command, workdir:root, sandboxPolicy:policy, signal:exec.signal, timeoutMs:30000, stdoutMaxBytes:output_limit});
  const result = await (await ctx.shell.execute(spec)).result();
  if (result.aborted || result.timedOut || result.sandbox?.mode !== 'workspace-write' || result.sandbox?.denied)
    throw Error('执行已中止或被文件权限拒绝。');
  return {exitCode:result.exitCode, stdout:result.stdout.text, stderr:result.stderr.text.slice(-4000),
    truncated:!!(result.stdout.truncated || result.stderr.truncated)};
}
// 注册返回 JSON 文本的工具，并声明参数和执行时限。
function register(ctx, name, description, properties, required, execute) {
  ctx.tools.register({name, description, parameters:{type:'object',properties,required,additionalProperties:false}, timeoutMs:40000,
    output:{schema:{type:'object',additionalProperties:true}, render:(_args,v)=>[{type:'text',text:JSON.stringify(v)}]}, execute});
}
module.exports = {run, register};

