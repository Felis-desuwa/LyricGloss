#!/usr/bin/env python3
"""
生成 LyricGloss 的应用图标（方向 A「双行」）。

图形本身很简单 —— 一个圆角方块，上白下朱两根圆角条，正是产品本身：
原文一行，译文一行。所以这里不引入任何图像库依赖，直接用标准库
光栅化 + zlib 编码 PNG + 手写 ICO 容器，换台机器不装东西也能跑。

用法:
    python tools/make-icon.py                      # 生成全部资源
    python tools/make-icon.py --out <目录>
"""

import argparse
import struct
import zlib
from pathlib import Path

# 设计稿的坐标系：64×64。所有几何值都按这个单位写，渲染时再缩放。
UNIT = 64

INK = (0x1A, 0x1A, 0x1C, 0xFF)        # 墨
PAPER = (0xFF, 0xFF, 0xFF, 0xFF)      # 原文那一行
VERMILION = (0xC8, 0x40, 0x2C, 0xFF)  # 朱 —— 译文那一行

# 抗锯齿的超采样倍数。4× 对这种纯几何图形已经足够干净。
SUPERSAMPLE = 4

ICON_SIZES = [16, 24, 32, 48, 64, 128, 256]


def bar_geometry(size):
    """
    小尺寸下把两根条加粗，否则 16px 时会糊成一团、分辨不出上下两行。
    这是图标能在任务栏里读得出来的关键。
    """
    if size <= 24:
        return {"height": 8.0, "y1": 20.0, "y2": 34.0, "radius": 4.0}
    return {"height": 6.0, "y1": 21.0, "y2": 34.0, "radius": 3.0}


def rounded_rect_contains(px, py, x, y, w, h, r):
    """点是否落在圆角矩形内。r 会被夹到不超过半宽/半高。"""
    r = min(r, w / 2.0, h / 2.0)
    if px < x or px > x + w or py < y or py > y + h:
        return False

    # 只有四个角需要做圆形判定，其余部分直接算在内。
    cx = None
    if px < x + r:
        cx = x + r
    elif px > x + w - r:
        cx = x + w - r

    cy = None
    if py < y + r:
        cy = y + r
    elif py > y + h - r:
        cy = y + h - r

    if cx is None or cy is None:
        return True

    dx = px - cx
    dy = py - cy
    return dx * dx + dy * dy <= r * r


def blend(dst, src):
    """把 src 以其 alpha 叠加到 dst 上（dst 视为不透明底）。"""
    a = src[3] / 255.0
    return (
        round(src[0] * a + dst[0] * (1 - a)),
        round(src[1] * a + dst[1] * (1 - a)),
        round(src[2] * a + dst[2] * (1 - a)),
        max(dst[3], src[3]),
    )


def render(size, monochrome=False):
    """光栅化一张 size×size 的 RGBA 图，返回逐行的 bytes。"""
    bars = bar_geometry(size)
    scale = size / float(UNIT)
    step = 1.0 / SUPERSAMPLE
    samples = SUPERSAMPLE * SUPERSAMPLE

    # 托盘图标去掉底板，只留双行骨架，跟随系统明暗自行着色。
    plate = None if monochrome else INK
    top_color = INK if monochrome else PAPER
    bottom_color = INK if monochrome else VERMILION

    if monochrome:
        # 没有底板时把两根条铺满画布宽度，小尺寸下更实。
        shapes = [
            (8.0, bars["y1"], 48.0, bars["height"], bars["radius"], top_color),
            (8.0, bars["y2"], 34.0, bars["height"], bars["radius"], bottom_color),
        ]
    else:
        shapes = [
            (14.0, bars["y1"], 36.0, bars["height"], bars["radius"], top_color),
            (14.0, bars["y2"], 27.0, bars["height"], bars["radius"], bottom_color),
        ]

    rows = []
    for py in range(size):
        row = bytearray()
        for px in range(size):
            acc_plate = 0
            acc = {}

            for sy in range(SUPERSAMPLE):
                uy = (py + (sy + 0.5) * step) / scale
                for sx in range(SUPERSAMPLE):
                    ux = (px + (sx + 0.5) * step) / scale

                    if plate is not None and rounded_rect_contains(ux, uy, 0, 0, UNIT, UNIT, 15.0):
                        acc_plate += 1

                    for index, (bx, by, bw, bh, br, _) in enumerate(shapes):
                        if rounded_rect_contains(ux, uy, bx, by, bw, bh, br):
                            acc[index] = acc.get(index, 0) + 1

            pixel = (0, 0, 0, 0)
            if plate is not None and acc_plate:
                cover = acc_plate / samples
                pixel = (plate[0], plate[1], plate[2], round(255 * cover))

            for index, count in acc.items():
                color = shapes[index][5]
                cover = count / samples
                pixel = blend(pixel, (color[0], color[1], color[2], round(255 * cover)))

            row += bytes(pixel)
        rows.append(bytes(row))

    return rows


def encode_png(size, rows):
    """最小可用的 PNG 编码器：8 位 RGBA，每行 filter 0。"""
    raw = b"".join(b"\x00" + row for row in rows)

    def chunk(tag, payload):
        body = tag + payload
        return struct.pack(">I", len(payload)) + body + struct.pack(">I", zlib.crc32(body) & 0xFFFFFFFF)

    header = struct.pack(">IIBBBBB", size, size, 8, 6, 0, 0, 0)
    return (
        b"\x89PNG\r\n\x1a\n"
        + chunk(b"IHDR", header)
        + chunk(b"IDAT", zlib.compress(raw, 9))
        + chunk(b"IEND", b"")
    )


def write_ico(path, entries):
    """ICO 容器。每一项都存 PNG（Vista 起全面支持，比 DIB 干净得多）。"""
    count = len(entries)
    offset = 6 + 16 * count

    directory = bytearray(struct.pack("<HHH", 0, 1, count))
    payload = bytearray()

    for size, data in entries:
        # ICO 里 256 用 0 表示。
        dimension = 0 if size >= 256 else size
        directory += struct.pack(
            "<BBBBHHII", dimension, dimension, 0, 0, 1, 32, len(data), offset
        )
        payload += data
        offset += len(data)

    path.write_bytes(bytes(directory) + bytes(payload))


def main():
    parser = argparse.ArgumentParser(description="生成 LyricGloss 应用图标")
    parser.add_argument("--out", default="src/LyricGloss/Assets", help="输出目录")
    args = parser.parse_args()

    out = Path(args.out)
    out.mkdir(parents=True, exist_ok=True)

    entries = []
    for size in ICON_SIZES:
        png = encode_png(size, render(size))
        entries.append((size, png))
        print(f"  {size:>3}×{size:<3}  {len(png):>6} 字节")

    ico = out / "app.ico"
    write_ico(ico, entries)
    print(f"写入 {ico}  ({ico.stat().st_size} 字节, {len(entries)} 个尺寸)")

    # 托盘用单色版：跟随系统明暗，不带底板。
    tray = out / "tray.ico"
    tray_entries = [(size, encode_png(size, render(size, monochrome=True))) for size in (16, 20, 24, 32)]
    write_ico(tray, tray_entries)
    print(f"写入 {tray}  ({tray.stat().st_size} 字节, {len(tray_entries)} 个尺寸)")

    # 留一份 PNG 给 README 和商店页用。
    preview = out / "icon-256.png"
    preview.write_bytes(encode_png(256, render(256)))
    print(f"写入 {preview}")


if __name__ == "__main__":
    main()
