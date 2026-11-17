/* global markdownit, katex */
// 把公式作为独立的 Markdown 标记解析；公式内部的星号和下划线不参与强调。
function createChatMarkdown(markdownit, katex) {
  const md = markdownit({html:false, breaks:true, linkify:false});
  // 聊天里的图片使用本机附件接口；外部图片链接仅显示为文字。
  md.disable('image');
  md.validateLink = url => /^https?:\/\//i.test(url);
  md.renderer.rules.link_open = (tokens, idx, options, env, self) => {
    tokens[idx].attrSet('target','_blank');
    tokens[idx].attrSet('rel','noopener noreferrer');
    return self.renderToken(tokens,idx,options);
  };

  function formula(tex, display, original) {
    try {
      return katex.renderToString(tex, {output:'mathml', displayMode:display, trust:false,
        throwOnError:true, maxExpand:1000, maxSize:20});
    } catch {
      return md.utils.escapeHtml(original);
    }
  }

  md.inline.ruler.before('escape','chat_math',(state,silent)=>{
    const {src,pos,posMax} = state;
    const opener = ['$$','\\(','\\[','$'].find(s=>src.startsWith(s,pos));
    if (!opener) return false;
    const closer = opener==='\\('?'\\)':opener==='\\['?'\\]':opener;
    const start = pos+opener.length;
    if (opener==='$' && /\s/.test(src[start]??' ')) return false;
    for (let end=start; end<posMax; end++) {
      if (src[end]==='\n' && opener==='$') return false;
      if (src.startsWith(closer,end) && end+closer.length<=posMax) {
        if (end===start || (opener==='$' && (/\s/.test(src[end-1]) || /\d/.test(src[end+1]??'')))) continue;
        if (!silent) {
          const token=state.push('chat_math','math',0);
          token.content=src.slice(start,end);
          token.markup=opener;
        }
        state.pos=end+closer.length;
        return true;
      }
      if (src[end]==='\\') end++;
    }
    return false;
  });
  md.renderer.rules.chat_math = (tokens,i) => {
    const {content,markup}=tokens[i];
    const close=markup==='\\('?'\\)':markup==='\\['?'\\]':markup;
    return formula(content,markup==='$$'||markup==='\\[',markup+content+close);
  };
  // 块级环境先于段落解析，以保留多行对齐、矩阵及段间公式。
  md.block.ruler.before('fence','chat_display',(state,start,end,silent)=>{
    const line=n=>state.src.slice(state.bMarks[n]+state.tShift[n],state.eMarks[n]);
    const first=line(start);
    const open=first.startsWith('$$')?'$$':first.startsWith('\\[')?'\\[':null;
    if (!open || state.sCount[start]-state.blkIndent>=4) return false;
    const close=open==='$$'?'$$':'\\]';
    const lines=[];
    for(let n=start;n<end;n++) {
      if(n>start && !state.isEmpty(n) && state.sCount[n]<state.blkIndent)return false;
      const part=n===start?first.slice(open.length):line(n);
      const stop=part.trimEnd().endsWith(close)?part.trimEnd().length-close.length:-1;
      if(stop>=0 && !part.slice(0,stop).includes(close)) {
        if(silent)return true;
        lines.push(part.slice(0,stop));
        const token=state.push('chat_display','math',0);
        token.content=lines.join('\n');token.markup=open;token.map=[start,n+1];
        state.line=n+1;return true;
      }
      if(part.includes(close))return false;
      lines.push(part);
    }
    return false;
  },{alt:['paragraph','reference','blockquote','list']});
  md.renderer.rules.chat_display=(tokens,i)=>{
    const {content,markup}=tokens[i];
    return '<div class="display-math">'+formula(content,true,markup+content+(markup==='$$'?'$$':'\\]'))+'</div>\n';
  };
  return md;
}

if (typeof module==='object' && module.exports) module.exports=createChatMarkdown;
