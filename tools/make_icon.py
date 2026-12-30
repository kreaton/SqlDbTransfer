"""Draws the app icon: two databases with an arrow each way. Needs Pillow. Run it from anywhere."""
from pathlib import Path
from PIL import Image, ImageDraw

ROOT = Path(__file__).resolve().parent.parent
S = 1024
BACK, ARROW = (32, 44, 72), (255, 255, 255)
LEFT_DB, RIGHT_DB = ((38, 150, 160), (150, 228, 226)), ((226, 128, 44), (255, 210, 140))


def database(d, x, y, w, colors):
    """A cylinder in three layers, seen slightly from above."""
    side, top = colors
    h, layer, gap = 48, 96, 22
    for i in (2, 1, 0):
        t = y + i * (layer + gap)
        d.ellipse((x, t + layer - h, x + w, t + layer + h), fill=side)
        d.rectangle((x, t, x + w, t + layer), fill=side)
        d.ellipse((x, t - h, x + w, t + h), fill=top if i == 0 else BACK)
        if i:
            d.ellipse((x, t - h + 16, x + w, t + h + 16), fill=side)


def arrow(d, x1, x2, y):
    way = 1 if x2 > x1 else -1
    d.rectangle((min(x1, x2 - way * 90), y - 26, max(x1, x2 - way * 90), y + 26), fill=ARROW)
    d.polygon([(x2, y), (x2 - way * 110, y - 80), (x2 - way * 110, y + 80)], fill=ARROW)


def draw():
    img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    d.rounded_rectangle((32, 32, S - 32, S - 32), radius=200, fill=BACK)
    database(d, 120, 190, 330, LEFT_DB)
    database(d, 574, 500, 330, RIGHT_DB)
    arrow(d, 540, 860, 270)
    arrow(d, 484, 164, 790)
    return img


if __name__ == "__main__":
    master = draw()
    master.resize((512, 512), Image.LANCZOS).save(ROOT / "tools" / "app-512.png")
    sizes = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256]
    frames = [master.resize((n, n), Image.LANCZOS) for n in sizes]
    frames[-1].save(ROOT / "src" / "SqlDbTransfer.Wpf" / "app.ico", sizes=[(n, n) for n in sizes], append_images=frames[:-1])
    print("Wrote app.ico and tools/app-512.png")
