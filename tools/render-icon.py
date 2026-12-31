"""Renders assets/icon/labmanager.png and .ico from the same geometry as labmanager.svg, and the pictures of the installer.

Pillow cannot read SVG, so the shapes are repeated here. Keep the two in step.
Run from the repo root:  python tools/render-icon.py
"""
import io
import struct

from PIL import Image, ImageDraw, ImageFilter

S = 1024  # supersample size; the SVG viewBox is 256
K = S / 256
SIZES = [16, 20, 24, 32, 40, 48, 64, 256]


BLUE, TEAL = (0x0F, 0x6C, 0xBD), (0x14, 0xB8, 0xA6)


def gradient(width, height):
    # Diagonal gradient, top-left to bottom-right, like the SVG's objectBoundingBox 0,0 -> 1,1.
    img = Image.new("RGBA", (width, height))
    px = img.load()
    for y in range(height):
        for x in range(width):
            t = (x / (width - 1) + y / (height - 1)) / 2
            px[x, y] = tuple(round(a + (b - a) * t) for a, b in zip(BLUE, TEAL)) + (255,)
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


def flask():
    # What is white: the flask without its liquid, which shows what is behind it.
    glass = Image.new("L", (S, S), 0)
    ImageDraw.Draw(glass).polygon(flask_points(), fill=255)

    # Eroded by 8 units so a white wall remains (the SVG strokes the clipped outline). The liquid begins at y = 150.
    inner = glass.filter(ImageFilter.MinFilter(int(8 * K) * 2 + 1))
    ImageDraw.Draw(inner).rectangle([0, 0, S, 150 * K - 1], fill=0)
    glass.paste(0, (0, 0), inner)

    d = ImageDraw.Draw(glass)
    d.rounded_rectangle([94 * K, 34 * K, 162 * K, 54 * K], radius=8 * K, fill=255)
    for cx, cy, r in [(112, 182, 9), (146, 170, 6), (160, 194, 5)]:
        d.ellipse([(cx - r) * K, (cy - r) * K, (cx + r) * K, (cy + r) * K], fill=255)
    return glass


def render():
    tile = Image.new("L", (S, S), 0)
    ImageDraw.Draw(tile).rounded_rectangle([0, 0, S - 1, S - 1], radius=56 * K, fill=255)

    out = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    out.paste(gradient(S, S), (0, 0), tile)
    out.paste("white", (0, 0), flask())
    return out


def installer_dialog(scale):
    """The first and the last page: a coloured part at the left, and white below the text of the installer."""
    fine = 4 * scale
    width, height = 164 * fine, 312 * fine
    panel = gradient(width, height)

    # A network with three machines, as on the map of the app.
    faint = Image.new("L", (width, height), 0)
    d = ImageDraw.Draw(faint)
    line = 2 * fine
    for x in (38, 82, 126):
        d.line([(82 * fine, 206 * fine), (82 * fine, 226 * fine), (x * fine, 226 * fine), (x * fine, 246 * fine)], fill=110, width=line, joint="curve")
    boxes = [(46, 182, 118, 206)] + [(x - 16, 246, x + 16, 270) for x in (38, 82, 126)]
    for left, top, right, bottom in boxes:
        d.rounded_rectangle([left * fine, top * fine, right * fine, bottom * fine], radius=5 * fine, fill=60, outline=150, width=line)
    panel.paste("white", (0, 0), faint)

    size = 104 * fine
    panel.paste("white", ((width - size) // 2, 38 * fine), flask().resize((size, size), Image.LANCZOS))

    out = Image.new("RGB", (493 * scale, 312 * scale), "white")
    out.paste(panel.convert("RGB").resize((164 * scale, 312 * scale), Image.LANCZOS), (0, 0))
    return out


def installer_banner(icon, scale):
    """The top of the pages in between. The text of the installer is at the left."""
    out = Image.new("RGB", (493 * scale, 58 * scale), "white")
    small = icon.resize((40 * scale, 40 * scale), Image.LANCZOS)
    out.paste(small, (442 * scale, 9 * scale), small)
    return out


def main():
    big = render()
    big.resize((512, 512), Image.LANCZOS).save("assets/icon/labmanager.png")

    # Twice as large as the installer shows them without scaling.
    installer_dialog(2).save("installer/dialog.jpg", quality=92, subsampling=0)
    installer_banner(big, 2).save("installer/banner.jpg", quality=92, subsampling=0)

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
