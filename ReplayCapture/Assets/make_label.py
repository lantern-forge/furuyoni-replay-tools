"""
把一张“白底/浅底 + 黑色毛笔字”的图片转成主菜单按钮用的文字素材（黑字白边、透明背景）。

用法（在本文件夹里运行）：
    python make_label.py 你的图片.png
可选参数：
    --outline 0.07   白边粗细（相对字高的比例，默认 0.07）
    --threshold 140  多暗算“墨”（0-255，默认 140；纸纹/灰底被当成字时调小）
输出：覆盖同目录的 home_label.png，然后重新编译 mod 即可。
"""
import argparse
import os
from PIL import Image, ImageFilter, ImageOps

ap = argparse.ArgumentParser()
ap.add_argument("src")
ap.add_argument("--outline", type=float, default=0.07)
ap.add_argument("--threshold", type=int, default=140)
ap.add_argument("--height", type=int, default=200, help="输出图片里字的高度（像素）")
a = ap.parse_args()

im = Image.open(a.src).convert("RGBA")
# 若原图本身带透明背景，就用它的透明度；否则按亮度把深色当作墨迹
alpha = im.getchannel("A")
if alpha.getextrema()[0] < 250:
    ink = alpha
else:
    gray = ImageOps.grayscale(im)
    # 柔和阈值：比 threshold 暗的为墨，过渡 40 级灰度，保留笔锋的毛边
    lo = a.threshold - 40
    ink = gray.point(lambda v: 255 if v <= lo else 0 if v >= a.threshold else int(255 * (a.threshold - v) / 40))

box = ink.getbbox()
if not box:
    raise SystemExit("没找到字：试试调大 --threshold")
ink = ink.crop(box)
scale = a.height / ink.height
ink = ink.resize((max(1, round(ink.width * scale)), a.height), Image.LANCZOS)

pad = max(2, round(a.height * a.outline))
ink = ImageOps.expand(ink, border=pad + 2, fill=0)
# 白边：把墨迹向外扩 pad 像素（多次 3x3 最大值滤波 ≈ 圆角描边）
edge = ink.point(lambda v: 255 if v > 40 else 0)
for _ in range(pad):
    edge = edge.filter(ImageFilter.MaxFilter(3))
edge = edge.filter(ImageFilter.GaussianBlur(0.8))

out = Image.new("RGBA", ink.size, (255, 255, 255, 0))
out.putalpha(edge)
black = Image.new("RGBA", ink.size, (20, 15, 15, 255))
black.putalpha(ink)
out = Image.alpha_composite(out, black)
out = out.crop(out.getchannel("A").getbbox())

dst = os.path.join(os.path.dirname(os.path.abspath(__file__)), "home_label.png")
out.save(dst)
print(f"已写入 {dst}  尺寸 {out.size}")
