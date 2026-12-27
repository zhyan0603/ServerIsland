#!/usr/bin/env python3
"""从日间原稿同步静态 Logo，并生成独立的菜单栏模板。

    python3 scripts/gen_branding.py
"""
import os
import shutil

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))

HEAD = [
    "......BBBB......",
    "....BBBBBBBB....",
    "...BHHBBBBBBB...",
    "..BHHBBBBBBBBB..",
    "..BHBBBBBBBBBB..",
    ".BBBBBBBBBBBBBB.",
    ".BBBBBBBBBBBBBB.",
    ".BBBBBBBBBBBBBB.",
    ".BBBBBBBBBBBBBB.",
    "..SBBBBBBBBBBS..",
]
LEGS = [
    ".SBB.BB..BB.BBS.",
    ".BB..BB..BB..BB.",
    "BB..BB....BB..BB",
    "B...B......B...B",
]


def sprite():
    g = [list(r) for r in HEAD + LEGS]
    # 眼睛（带高光）、腮红、小嘴
    for c in (4, 10):
        g[6][c], g[6][c + 1], g[7][c], g[7][c + 1] = "W", "E", "E", "E"
    g[8][3] = g[8][12] = "C"
    g[8][7] = g[8][8] = "M"
    return g


def rects(grid, x0, y0, px, colors, skip=(), bleed=0.6):
    out = []
    for r, row in enumerate(grid):
        for c, ch in enumerate(row):
            if ch == "." or ch in skip or ch not in colors:
                continue
            out.append(f'<rect x="{x0 + c * px:.1f}" y="{y0 + r * px:.1f}" width="{px + bleed:.1f}" '
                       f'height="{px + bleed:.1f}" fill="{colors[ch]}"/>')
    return "\n    ".join(out)


def menubar():
    g = sprite()
    black = {k: "#000" for k in "BSHCM"}
    return f'''<svg xmlns="http://www.w3.org/2000/svg" width="36" height="36" viewBox="0 0 36 36">
  <!-- 菜单栏模板图标（只用 alpha）：Tako 剪影，眼睛镂空。由 scripts/gen_branding.py 生成。 -->
  {rects(g, 2, 3, 2, black, bleed=0)}
</svg>
'''


if __name__ == "__main__":
    for target in ("Branding/logo.svg", "site/assets/logo.svg"):
        shutil.copyfile(os.path.join(ROOT, "Branding/logo-day.svg"), os.path.join(ROOT, target))
    with open(os.path.join(ROOT, "Branding/menubar.svg"), "w") as f:
        f.write(menubar())
    print("wrote Branding/logo.svg, site/assets/logo.svg, Branding/menubar.svg")
