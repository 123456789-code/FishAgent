"""Fixed, isolated, read-only document extractor. Never executes document code."""
import json, pathlib, sys, zipfile, xml.etree.ElementTree as ET

LIMIT = 200000

# 校验大小及实体声明后解析 XML。
def xml(data):
    if len(data)>10_000_000 or b'\0' in data or b'<!DOCTYPE' in data.upper() or b'<!ENTITY' in data.upper():
        raise ValueError('XML too large or contains entity declarations')
    return ET.fromstring(data)

# 从 Office 文档压缩包中提取正文和解析提示。
def zip_text(file):
    suffix=file.suffix.lower()
    with zipfile.ZipFile(file) as z:
        infos=z.infolist()
        if len(infos)>20000 or sum(i.file_size for i in infos)>80_000_000 or any(i.file_size>10_000_000 for i in infos):
            raise ValueError('Document ZIP exceeds extraction limits')
        names=set(z.namelist())
        if suffix=='.docx':
            tree=xml(z.read('word/document.xml'))
            lines=[]
            for p in tree.iter():
                if p.tag.endswith('}p'): lines.append(''.join(n.text or '' for n in p.iter() if n.tag.endswith('}t')))
            return '\n'.join(lines), ['仅提取正文文字，图片和版式未解析。']
        if suffix=='.pptx':
            slides=sorted((n for n in names if n.startswith('ppt/slides/slide') and n.endswith('.xml')),key=lambda n:int(n.rsplit('slide',1)[1].split('.')[0]))
            return '\n'.join('[幻灯片 %d]\n%s'%(i+1,'\n'.join(n.text or '' for n in xml(z.read(s)).iter() if n.tag.endswith('}t'))) for i,s in enumerate(slides)), ['仅提取幻灯片文字，图片与布局未解析。']
        shared=[]
        if 'xl/sharedStrings.xml' in names:
            for si in xml(z.read('xl/sharedStrings.xml')):
                shared.append(''.join(n.text or '' for n in si.iter() if n.tag.endswith('}t')))
        sheets=sorted(n for n in names if n.startswith('xl/worksheets/sheet') and n.endswith('.xml'))
        lines=[];used=0
        for sheet in sheets:
            lines.append('['+sheet+']')
            for row in xml(z.read(sheet)).iter():
                if not row.tag.endswith('}row'): continue
                cells=[]
                for c in row:
                    values=[n.text or '' for n in c.iter() if n.tag.endswith('}v') or n.tag.endswith('}t')]
                    val=''.join(values)
                    if c.attrib.get('t')=='s' and val.isdigit(): val=shared[int(val)] if int(val)<len(shared) else '[无效共享字符串]'
                    cells.append(c.attrib.get('r','')+': '+val)
                line='\t'.join(cells);lines.append(line);used+=len(line)
                if used>LIMIT: return '\n'.join(lines), ['表格文本达到提取上限；仅用已缓存数值，不执行公式、宏或外部链接。']
        return '\n'.join(lines), ['仅用已缓存数值，不执行公式、宏或外部链接，未读取单元格图片。']

# 校验领地内的输入文件，并按页码或偏移返回文字。
def main():
    root=pathlib.Path(sys.argv[1]).resolve(strict=True)
    file=pathlib.Path(sys.argv[2]).resolve(strict=True)
    if file.suffix.lower() not in {'.pdf','.docx','.pptx','.xlsx'}: raise ValueError('Unsupported format')
    if not file.is_file(): raise ValueError('Regular file required')
    if file==root or not file.is_relative_to(root): raise ValueError('Only Fish files may be read')
    if file.stat().st_size>20*1024*1024: raise ValueError('File exceeds 20MB')
    start=int(sys.argv[3]); offset=int(sys.argv[4]); max_chars=12000
    if start<1 or offset<0: raise ValueError('Invalid page or text offset')
    result={'format':file.suffix.lower(),'notices':[]}
    if file.suffix.lower()=='.pdf':
        from pypdf import PdfReader
        reader=PdfReader(str(file))
        if reader.is_encrypted and not reader.decrypt(''): raise ValueError('PDF is encrypted; export an unlocked copy')
        total=len(reader.pages)
        if start>total: raise ValueError('Page exceeds PDF length')
        lines=[]
        for i in range(start-1,min(start+3,total)):
            lines.append('[第%d页]\n%s'%(i+1,reader.pages[i].extract_text() or ''))
        text='\n'.join(lines)
        result.update(pageCount=total,pageStart=start,pageEnd=min(start+3,total),scanned=sum(len(s.strip()) for s in lines)<100)
        result['notices'].append('仅提取所选最多4页的文字；扫描页或图表需要视觉预览。')
    else: text,result['notices']=zip_text(file)
    result.update(text=text[offset:offset+max_chars],characters=len(text),nextOffset=offset+max_chars if offset+max_chars<len(text) else None,truncated=len(text)>offset+max_chars)
    print(json.dumps(result,ensure_ascii=False))

if __name__=='__main__':
    try: main()
    except Exception as e:
        print(json.dumps({'error':str(e)[:400]},ensure_ascii=False));sys.exit(1)

