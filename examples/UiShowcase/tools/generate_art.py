#!/usr/bin/env python3
"""Generate the PNG source art for the UiShowcase native .ui example.

The generated PNGs are committed under art-src/ and converted to PoE .dds + .dds.header
pairs by tools/build-assets.sh using the AssetPipeline ui-sprite / ui-border commands.
"""
from pathlib import Path
from PIL import Image, ImageDraw, ImageFilter

ROOT = Path(__file__).resolve().parent.parent
OUT = ROOT / "art-src"
OUT.mkdir(parents=True, exist_ok=True)


def save(img: Image.Image, name: str) -> None:
    img.save(OUT / name)
    print(f"wrote {OUT / name} ({img.width}x{img.height})")


def rgba(r: int, g: int, b: int, a: int = 255) -> tuple[int, int, int, int]:
    return (r, g, b, a)


def panel_border() -> None:
    # 3x3 grid, 48px cells. The 9-slice border pieces are read from the 8 edge/corner cells.
    cell = 48
    size = cell * 3
    img = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    # Soft outer shadow/glow frame.
    glow = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    gd = ImageDraw.Draw(glow)
    gd.rounded_rectangle((11, 11, size - 12, size - 12), radius=18, outline=rgba(0, 0, 0, 165), width=9)
    glow = glow.filter(ImageFilter.GaussianBlur(5))
    img.alpha_composite(glow)
    d = ImageDraw.Draw(img)
    d.rounded_rectangle((11, 11, size - 12, size - 12), radius=18, outline=rgba(118, 82, 44, 255), width=5)
    d.rounded_rectangle((14, 14, size - 15, size - 15), radius=15, outline=rgba(226, 184, 104, 255), width=2)
    d.rounded_rectangle((17, 17, size - 18, size - 18), radius=12, outline=rgba(64, 42, 25, 220), width=1)
    # Small gold corner accents inside the corner cells.
    for (cx, cy) in ((21, 21), (size - 22, 21), (21, size - 22), (size - 22, size - 22)):
        d.ellipse((cx - 2, cy - 2, cx + 2, cy + 2), fill=rgba(255, 222, 146, 255))
    save(img, "panel_border_grid.png")


def panel_tile() -> None:
    # Subtle dark stone tile used behind the panel content.
    w = 64
    img = Image.new("RGBA", (w, w), rgba(18, 17, 20, 245))
    d = ImageDraw.Draw(img)
    for y in range(w):
        for x in range(w):
            n = ((x * 37 + y * 17) ^ (x * 13 + y * 29)) & 15
            if n < 4:
                d.point((x, y), fill=rgba(25, 23, 27, 255))
            elif n == 4:
                d.point((x, y), fill=rgba(12, 11, 14, 255))
    d.line((0, 0, w, 0), fill=rgba(45, 38, 30, 180), width=1)
    d.line((0, 0, 0, w), fill=rgba(45, 38, 30, 180), width=1)
    save(img, "panel_tile.png")


def diamond(name: str, size: int, fill: tuple[int, int, int, int], border: tuple[int, int, int, int]) -> None:
    s = size * 4
    img = Image.new("RGBA", (s, s), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    mid = s // 2
    pts = [(mid, 4), (s - 5, mid), (mid, s - 5), (4, mid)]
    d.polygon(pts, fill=border)
    inner = [(mid, 14), (s - 15, mid), (mid, s - 15), (15, mid)]
    d.polygon(inner, fill=fill)
    img = img.resize((size, size), Image.Resampling.LANCZOS)
    save(img, name)


def divider() -> None:
    w, h = 256, 8
    img = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    for x in range(w):
        # Fade out at both ends, bright gold line in the middle with soft vertical glow.
        t = x / (w - 1)
        a = int(255 * max(0.0, 1.0 - abs(t * 2.0 - 1.0) ** 1.7))
        d.point((x, 3), fill=rgba(238, 201, 128, a))
        d.point((x, 4), fill=rgba(255, 225, 160, a))
        d.point((x, 2), fill=rgba(160, 110, 50, a // 2))
        d.point((x, 5), fill=rgba(50, 35, 20, a // 3))
    save(img, "divider_gradient.png")


def button(name: str, top: tuple[int, int, int, int], bottom: tuple[int, int, int, int], border: tuple[int, int, int, int], glow: bool = False) -> None:
    w, h = 240, 56
    ss = 3
    img = Image.new("RGBA", (w * ss, h * ss), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    if glow:
        g = Image.new("RGBA", img.size, (0, 0, 0, 0))
        gd = ImageDraw.Draw(g)
        gd.rounded_rectangle((4 * ss, 4 * ss, (w - 5) * ss, (h - 5) * ss), radius=10 * ss, outline=rgba(255, 220, 140, 150), width=6 * ss)
        g = g.filter(ImageFilter.GaussianBlur(5 * ss))
        img.alpha_composite(g)
    # Vertical gradient fill.
    for y in range(h * ss):
        t = y / max(1, (h * ss - 1))
        c = tuple(int(top[i] * (1 - t) + bottom[i] * t) for i in range(4))
        if 2 * ss <= y < (h - 2) * ss:
            d.line((2 * ss, y, (w - 2) * ss, y), fill=c)
    d.rounded_rectangle((2 * ss, 2 * ss, (w - 3) * ss, (h - 3) * ss), radius=9 * ss, outline=border, width=2 * ss)
    d.rounded_rectangle((5 * ss, 5 * ss, (w - 6) * ss, (h - 6) * ss), radius=7 * ss, outline=rgba(255, 236, 180, 100), width=1 * ss)
    img = img.resize((w, h), Image.Resampling.LANCZOS)
    save(img, name)


def icon() -> None:
    s = 32
    ss = 4
    img = Image.new("RGBA", (s * ss, s * ss), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    cx = cy = s * ss // 2
    d.ellipse((5 * ss, 5 * ss, (s - 5) * ss, (s - 5) * ss), fill=rgba(30, 26, 22, 230), outline=rgba(226, 184, 104, 255), width=2 * ss)
    pts = [(cx, 8 * ss), (cx + 7 * ss, cy), (cx, (s - 8) * ss), (cx - 7 * ss, cy)]
    d.polygon(pts, fill=rgba(240, 202, 124, 255))
    img = img.resize((s, s), Image.Resampling.LANCZOS)
    save(img, "badge_diamond.png")


def main() -> None:
    panel_border()
    panel_tile()
    diamond("diamond_gold.png", 24, rgba(240, 202, 124, 255), rgba(92, 62, 30, 255))
    divider()
    button("button_normal.png", rgba(66, 49, 32, 245), rgba(34, 27, 21, 245), rgba(160, 116, 63, 255))
    button("button_hover.png", rgba(96, 71, 40, 250), rgba(49, 36, 24, 250), rgba(236, 194, 116, 255), glow=True)
    button("button_pressed.png", rgba(33, 26, 20, 250), rgba(58, 43, 29, 250), rgba(198, 152, 84, 255))
    icon()


if __name__ == "__main__":
    main()
