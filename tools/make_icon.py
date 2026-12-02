"""Draws the WinNUT-ng app icon: a hex nut (the "NUT" in Network UPS Tools) with a lightning bolt through its bore.

Writes src/WinNutNg.App/Assets/WinNutNg.ico (every size Windows asks for) and docs/icon.png (256 px preview).
Each size is drawn on its own at 8x and scaled down, and the small sizes drop the inner ring and get a bigger bolt so the
shape still reads at 16 px. Needs Pillow:  python tools/make_icon.py
"""

import math
import pathlib

from PIL import Image, ImageChops, ImageDraw

ROOT = pathlib.Path(__file__).resolve().parent.parent
ICO = ROOT / "src" / "WinNutNg.App" / "Assets" / "WinNutNg.ico"
PREVIEW = ROOT / "docs" / "icon.png"
SIZES = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256]
SUPERSAMPLE = 8

EDGE_TOP, EDGE_BOTTOM = (0x3A, 0x9B, 0xEA), (0x0B, 0x4A, 0x8C)
FACE_TOP, FACE_BOTTOM = (0x5C, 0xB2, 0xF2), (0x15, 0x63, 0xB0)
BORE_TOP, BORE_BOTTOM = (0x06, 0x1A, 0x33), (0x10, 0x2E, 0x52)
BOLT_TOP, BOLT_BOTTOM = (0xFF, 0xE0, 0x66), (0xFF, 0xA8, 0x00)
BOLT_EDGE = (0x7A, 0x45, 0x00)


def rounded_polygon(center, radius, sides, corner, rotation, steps=12):
    """A regular polygon whose corners are rounded with the given radius."""
    cx, cy = center
    points = []
    inset = corner / math.cos(math.pi / sides)
    for i in range(sides):
        angle = rotation + 2 * math.pi * i / sides
        # Centre of the arc that rounds this corner sits on the line to the vertex.
        ax = cx + (radius - inset) * math.cos(angle)
        ay = cy + (radius - inset) * math.sin(angle)
        half = math.pi / sides
        for s in range(steps + 1):
            a = angle - half + 2 * half * s / steps
            points.append((ax + corner * math.cos(a), ay + corner * math.sin(a)))
    return points


def gradient(size, top, bottom):
    """A vertical gradient image."""
    img = Image.new("RGBA", (1, size))
    for y in range(size):
        t = y / max(1, size - 1)
        img.putpixel((0, y), tuple(round(top[i] + (bottom[i] - top[i]) * t) for i in range(3)) + (255,))
    return img.resize((size, size))


def fill(canvas, mask, top, bottom):
    canvas.alpha_composite(Image.composite(gradient(canvas.width, top, bottom), Image.new("RGBA", canvas.size), mask))


def shape_mask(size, draw_fn):
    mask = Image.new("L", (size, size), 0)
    draw_fn(ImageDraw.Draw(mask))
    return mask


def bolt_points(cx, cy, scale):
    unit = [(0.30, -1.0), (-0.60, 0.16), (-0.02, 0.16), (-0.28, 1.0), (0.60, -0.18), (0.02, -0.18)]
    return [(cx + x * scale, cy + y * scale) for x, y in unit]


def draw(px):
    n = px * SUPERSAMPLE
    small = px <= 24
    u = n / 256  # one unit of the 256-unit design grid
    c = (n / 2, n / 2)
    canvas = Image.new("RGBA", (n, n), (0, 0, 0, 0))

    # Pointy-top hexagon, as tall as the tile allows.
    hex_r = 126 * u if small else 122 * u
    hexagon = rounded_polygon(c, hex_r, 6, (14 if small else 20) * u, -math.pi / 2)
    hex_mask = shape_mask(n, lambda d: d.polygon(hexagon, fill=255))
    fill(canvas, hex_mask, EDGE_TOP, EDGE_BOTTOM)

    inradius = hex_r * math.cos(math.pi / 6)
    if not small:
        # The chamfered round face of the nut, a little lighter than its flats.
        face_r = inradius * 0.86
        face = shape_mask(n, lambda d: d.ellipse([c[0] - face_r, c[1] - face_r, c[0] + face_r, c[1] + face_r], fill=255))
        fill(canvas, face, FACE_TOP, FACE_BOTTOM)

    bore_r = inradius * (0.70 if small else 0.56)
    bore = shape_mask(n, lambda d: d.ellipse([c[0] - bore_r, c[1] - bore_r, c[0] + bore_r, c[1] + bore_r], fill=255))
    fill(canvas, bore, BORE_TOP, BORE_BOTTOM)

    # The bolt runs a little past the bore, so it reads as passing through the nut.
    bolt = bolt_points(c[0], c[1], bore_r * (1.2 if small else 1.18))
    if not small:
        outline = shape_mask(n, lambda d: d.polygon(bolt, fill=255, outline=255, width=round(5 * u)))
        canvas.alpha_composite(Image.composite(Image.new("RGBA", (n, n), BOLT_EDGE + (255,)), Image.new("RGBA", (n, n)), outline))
    bolt_mask = shape_mask(n, lambda d: d.polygon(bolt, fill=255))
    fill(canvas, bolt_mask, BOLT_TOP, BOLT_BOTTOM)

    # Keep everything inside the hexagon's silhouette.
    canvas.putalpha(ImageChops.multiply(canvas.getchannel("A"), hex_mask.point(lambda v: 255 if v else 0)))
    return canvas.resize((px, px), Image.LANCZOS)


def main():
    images = [draw(px) for px in SIZES]
    ICO.parent.mkdir(parents=True, exist_ok=True)
    largest = images[-1]
    largest.save(ICO, format="ICO", sizes=[(px, px) for px in SIZES], append_images=images[:-1])
    PREVIEW.parent.mkdir(parents=True, exist_ok=True)
    largest.save(PREVIEW)
    print(f"wrote {ICO.relative_to(ROOT)} ({', '.join(map(str, SIZES))}) and {PREVIEW.relative_to(ROOT)}")


if __name__ == "__main__":
    main()
