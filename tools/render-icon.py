"""Renders assets/icon/labmanager.png and .ico from the same geometry as labmanager.svg.

Pillow cannot read SVG, so the shapes are repeated here. Keep the two in step.
Run from the repo root:  python tools/render-icon.py
"""
import io
import struct

from PIL import Image, ImageDraw, ImageFilter

S = 1024  # supersample size; the SVG viewBox is 256
K = S / 256
SIZES = [16, 20, 24, 32, 40, 48, 64, 256]


def gradient(size, c1, c2):
    # Diagonal gradient, top-left to bottom-right, like the SVG's objectBoundingBox 0,0 -> 1,1.
    img = Image.new("RGBA", (size, size))
    px = img.load()
    for y in range(size):
        for x in range(size):
            t = (x + y) / (2 * (size - 1))
            px[x, y] = tuple(round(a + (b - a) * t) for a, b in zip(c1, c2)) + (255,)
    return img


def bezier(p0, p1, p2, n=16):
    return [
        (
            (1 - t) ** 2 * p0[0] + 2 * (1 - t) * t * p1[0] + t * t * p2[0],
            (1 - t) ** 2 * p0[1] + 2 * (1 - t) * t * p1[1] + t * t * p2[1],
        )
        for t in (i / n for i in range(1, n + 1))
    ]


def flask_points():
    pts = [(106, 52), (150, 52), (150, 108), (205, 188)]
    pts += bezier((205, 188), (210, 200), (200, 210))
    pts += bezier((200, 210), (196, 214), (188, 214))
    pts += [(68, 214)]
    pts += bezier((68, 214), (60, 214), (56, 210))
    pts += bezier((56, 210), (46, 200), (51, 188))
    pts += [(106, 108)]
    return [(x * K, y * K) for x, y in pts]


def render():
    grad = gradient(S, (0x0F, 0x6C, 0xBD), (0x14, 0xB8, 0xA6))
    out = Image.new("RGBA", (S, S), (0, 0, 0, 0))

    tile = Image.new("L", (S, S), 0)
    ImageDraw.Draw(tile).rounded_rectangle([0, 0, S - 1, S - 1], radius=56 * K, fill=255)
    out.paste(grad, (0, 0), tile)

    white = Image.new("RGBA", (S, S), "white")
    lip = Image.new("L", (S, S), 0)
    ImageDraw.Draw(lip).rounded_rectangle([94 * K, 34 * K, 162 * K, 54 * K], radius=8 * K, fill=255)
    out.paste(white, (0, 0), lip)

    flask = Image.new("L", (S, S), 0)
    ImageDraw.Draw(flask).polygon(flask_points(), fill=255)
    out.paste(white, (0, 0), flask)

    # Liquid: the tile gradient again, limited to the flask (less a wall) and to y >= 150.
    below = Image.new("L", (S, S), 0)
    ImageDraw.Draw(below).rectangle([0, 150 * K, S, S], fill=255)
    # Eroded by 8 units so a white wall remains (the SVG strokes the clipped outline).
    inner = flask.filter(ImageFilter.MinFilter(int(8 * K) * 2 + 1))
    liquid = Image.composite(below, Image.new("L", (S, S), 0), inner)
    out.paste(grad, (0, 0), liquid)

    d = ImageDraw.Draw(out)
    for cx, cy, r in [(112, 182, 9), (146, 170, 6), (160, 194, 5)]:
        d.ellipse([(cx - r) * K, (cy - r) * K, (cx + r) * K, (cy + r) * K], fill="white")
    return out


def main():
    big = render()
    big.resize((512, 512), Image.LANCZOS).save("assets/icon/labmanager.png")

    frames = []
    for s in SIZES:
        buf = io.BytesIO()
        big.resize((s, s), Image.LANCZOS).save(buf, "PNG")
        frames.append((s, buf.getvalue()))

    data = struct.pack("<HHH", 0, 1, len(frames))
    offset = 6 + 16 * len(frames)
    body = b""
    for s, png in frames:
        data += struct.pack("<BBBBHHII", s % 256, s % 256, 0, 0, 1, 32, len(png), offset + len(body))
        body += png
    with open("assets/icon/labmanager.ico", "wb") as f:
        f.write(data + body)


main()
