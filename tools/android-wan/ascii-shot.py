"""把截图裁剪区域转成灰阶字符画，用于在没有图像输入时查看画面布局。
用法: python ascii-shot.py <png> [x y w h] [cols]
"""
import sys
from PIL import Image

path = sys.argv[1]
im = Image.open(path).convert("L")
x, y, w, h = (0, 0, im.width, im.height)
if len(sys.argv) >= 6:
    x, y, w, h = map(int, sys.argv[2:6])
cols = int(sys.argv[6]) if len(sys.argv) >= 7 else 120
crop = im.crop((x, y, x + w, y + h))
rows = max(1, int(cols * (h / w) * 0.5))
small = crop.resize((cols, rows))
px = list(small.getdata())
chars = " .:-=+*#%@"
for r in range(rows):
    line = "".join(chars[min(9, px[r * cols + c] * 10 // 256)] for c in range(cols))
    print(line.rstrip())
