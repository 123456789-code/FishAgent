'use strict';
const assert = require('node:assert/strict');
const md = require('../Web/markdown.js')(
  require('../Web/vendor/markdown-it/markdown-it.min.js'),
  require('../Web/vendor/katex/katex.min.js')
);

// 用截图中的公式和相邻 Markdown 检查最终交给浏览器的结构。
const sample=String.raw`1. **第一题** $L_2$ 的方程，$L_1:y=z=0$、$L_3:x=z,\ y=z-1$
2. **第五题** 性质 $P$
3. **第六题** $1/f^2$ 或 $1/f^3$，$G(t)=4t^2+\frac1t-3$

**取 $f(\xi)=\frac{\min f+\max f}{2}$**。因为 $\int|f'|\ge\max f-\min f$，再看 $A^*A$。`;
const result=md.render(sample);
assert.equal((result.match(/<math /g)||[]).length,10);
for(const tag of ['ol','strong','msub','msup','mfrac'])assert(result.includes('<'+tag+'>'),tag);
assert(result.includes('∫'));
assert(md.render(String.raw`\(x^2\) 与 \[y_2\]`).includes('display="block"'));
const block=md.render('前文\n$$\n\\begin{aligned}a&=b\\\\c&=d\\end{aligned}\n$$\n后文');
assert(block.includes('<mtable') && block.includes('class="display-math"'));
assert(!md.render('`$x$`\n\n~~~tex\n$a_b$\n~~~').includes('<math'));
assert(!md.render(String.raw`\$10 到 $20 或 $30`).includes('<math'));
assert(!md.render('<img src=x onerror=alert(1)>').includes('<img'));
assert(!md.render(String.raw`$\href{javascript:alert(1)}{x}$`).includes('href="javascript:'));
assert(md.render('|a|b|\n|---|---|\n|1|2|').includes('<table>'));
console.log('PASS: screenshot formulas, emphasis, lists, display math, code, currency, tables and HTML escaping.');
