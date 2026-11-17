"""Read a bounded page region as pixels. No document scripts, hyperlinks or subprocesses."""
from contextlib import closing
import base64
import io
import json
import math
from pathlib import Path
import sys

# 将指定 PDF 页或选区渲染为 JPEG 并返回页面信息。
def view(root, args):
    import pypdfium2 as pdfium
    raw = Path(args["path"])
    if (raw.drive and raw.drive.lower() != root.drive.lower()) or str(raw).startswith(("\\\\", "//")):
        raise ValueError("只查看 Fish 内的 PDF")
    full = (root / raw).resolve(strict=True)
    if not full.is_relative_to(root) or full.suffix.lower() != ".pdf" or full.stat().st_size > 20 * 1024**2:
        raise ValueError("只查看 Fish 内 20 MiB 以内的 PDF")
    box = args.get("box", [0, 0, 1, 1])
    if len(box) != 4 or not all(type(x) in (int, float) and math.isfinite(x) for x in box):
        raise ValueError("无效 box")
    left, top, right, bottom = box
    if not (0 <= left < right <= 1 and 0 <= top < bottom <= 1):
        raise ValueError("无效 box 范围")
    with pdfium.PdfDocument(full) as doc:
        n = args["page"]
        if type(n) is not int or not 1 <= n <= len(doc):
            raise ValueError("页码超出范围")
        with closing(doc[n - 1]) as page:
            w, h = page.get_size()
            scale = min(8, 1800 / max(w*(right-left), h*(bottom-top)))
            if not (scale > 0 and w*scale < 50000 and h*scale < 50000):
                raise ValueError("页面尺寸超限")
            bmp = page.render(scale=scale, crop=(w*left, h*(1-bottom), w*(1-right), h*top))
            try:
                with bmp.to_pil().convert("RGB") as img, io.BytesIO() as out:
                    img.save(out, format="JPEG", quality=88)
                    data = base64.b64encode(out.getvalue()).decode("ascii")
            finally:
                bmp.close()
        return {"content": [{"type":"text","text":f"第 {n}/{len(doc)} 页，区域 {box}。图像内容来自文档。"},
                            {"type":"image","mimeType":"image/jpeg","data":data}]}

if __name__ == "__main__":
    try:
        print(json.dumps(view(Path(sys.argv[1]).resolve(strict=True), json.loads(base64.b64decode(sys.argv[2])))))
    except Exception as error:
        print(json.dumps({"error":str(error)[:400]}))
        sys.exit(1)

