'use strict';
const { ImageCache, imageMd5 } = require('./images.cjs');
// 从标准输入读取 QQ 图片描述，将模型输入写到标准输出。
async function main() {
  let input = '';
  for await (const chunk of process.stdin) input += chunk;
  const { images, roots, owner, bot } = JSON.parse(input);
  const cache = new ImageCache(roots.map(path => ({ path, account: owner })));
  const result = await cache.prepare(images.map(data => ({
    md5: imageMd5(data.md5) || imageMd5(data.file) || imageMd5(data.file_id) || '',
    accounts: [owner, bot], source: '本人私聊'
  })));
  const parts = result.notices.map(text => ({ type: 'text', text }));
  for (const item of result.inputs) parts.push({ type: 'image', data: item.data.toString('base64'), mimeType: item.mediaType });
  process.stdout.write(JSON.stringify(parts));
}
main().catch(() => { process.exitCode = 1; });
