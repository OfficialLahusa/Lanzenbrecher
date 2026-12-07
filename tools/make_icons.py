"""The project's icon: the client's knight ("mounted-knight" by Skoll, game-icons.net, CC BY 3.0, modified: recolored,
scaled to fit and framed) in white on an orange hex tile with a gold rim, on the game's dark blue. The knight is fitted
inside the orange hex with a margin, so neither its lance nor anything else reaches the rim, and every icon written is
checked for that pixel by pixel.

Writes the favicons of the game's page (Web/icons) and of the landing page (Website/icons). With --art DIR also the
Discord app's icon and artwork into DIR (uploaded in Discord's Developer Portal, not part of the repository).
Run from the repository's top: python tools/make_icons.py [--art DIR] (needs Pillow)."""
import argparse, math, os
from PIL import Image, ImageChops, ImageDraw, ImageFilter, ImageFont

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
KNIGHT = os.path.join(ROOT, "Client", "res", "mounted-knight.png")
FONTS = os.path.join(ROOT, "Client", "res", "Open_Sans", "static")

# The client's theme and the board's palette (Client/UI/Theme.cs, ColorPalette.cs)
NAVY = (8, 25, 76)
ORANGE = (255, 165, 0)
GOLD = (255, 226, 122)
BEIGE = (0xd5, 0xbe, 0x84)
WHITE = (255, 255, 255)
TILES = [(0x44, 0x92, 0x47), (0xd1, 0x70, 0x40), (0x96, 0xb1, 0x41), (0xe9, 0xbb, 0x4e), (0xa5, 0xaa, 0xa7), (0xd6, 0xcf, 0x9d)]

# The tile's radii as parts of the icon's side (center to corner): the gold rim's outer edge, the orange tile inside it,
# and how far inside the orange the knight has to stay
RIM, TILE, MARGIN = 0.47, 0.43, 0.035

# The icons the pages link, by file name: their side in pixels, and whether the dark square fills them to the edges
# (Apple's home screen rounds the corners itself and fills transparent ones black)
PAGE_ICONS = {"icon-32.png": (32, False), "icon-192.png": (192, False), "apple-touch-icon.png": (180, True)}


def hexagon(center, radius):
    """A pointy hex's corners, the first at the top"""
    return [(center[0] + radius * math.cos(math.radians(-90 + 60 * i)), center[1] + radius * math.sin(math.radians(-90 + 60 * i))) for i in range(6)]


def hex_mask(size, radius):
    mask = Image.new("L", (size, size), 0)
    ImageDraw.Draw(mask).polygon(hexagon((size / 2, size / 2), radius), fill=255)
    return mask


def knight_mask(size, scale, offset):
    """The knight's shape on a square of the given side: as wide or high as scale of it, its box centered, then moved by
    offset (parts of the side)"""
    source = Image.open(KNIGHT).convert("RGBA").getchannel("A")
    knight = source.crop(source.getbbox())
    ratio = size * scale / max(knight.size)
    knight = knight.resize((max(1, round(knight.size[0] * ratio)), max(1, round(knight.size[1] * ratio))), Image.LANCZOS)
    layer = Image.new("L", (size, size), 0)
    layer.paste(knight, (round((size - knight.size[0]) / 2 + offset[0] * size), round((size - knight.size[1]) / 2 + offset[1] * size)))
    return layer


def inside(knight, allowed):
    """Whether no visible part of the knight lies outside the allowed shape"""
    solid = knight.point(lambda v: 255 if v > 16 else 0)
    return ImageChops.subtract(solid, allowed).getbbox() is None


def fit_knight(tile, margin, side=256):
    """The largest knight that fits inside a hex of radius tile less margin (parts of the side), and the smallest shift
    that lets it: the lance reaches to the upper right, so the knight sits a little down and to the left"""
    allowed = hex_mask(side, side * (tile - margin))
    shifts = sorted(((dx / 200, dy / 200) for dx in range(-16, 17) for dy in range(-16, 17)), key=lambda o: math.hypot(*o))

    def shift_for(scale):
        return next((o for o in shifts if inside(knight_mask(side, scale, o), allowed)), None)

    low, high = 0.3, 0.9
    assert shift_for(low) is not None, "not even a small knight fits"
    for _ in range(14):
        middle = (low + high) / 2
        if shift_for(middle) is not None:
            low = middle
        else:
            high = middle
    return low, shift_for(low)


def emblem(size, fit, rim=RIM, tile=TILE):
    """The hex tile with its rim and the white knight, on a transparent square"""
    scale, offset = fit
    img = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    draw = ImageDraw.Draw(img)
    draw.polygon(hexagon((size / 2, size / 2), size * rim), fill=GOLD + (255,))
    draw.polygon(hexagon((size / 2, size / 2), size * tile), fill=ORANGE + (255,))
    knight = Image.new("RGBA", (size, size), WHITE + (255,))
    knight.putalpha(knight_mask(size, scale, offset))
    img.alpha_composite(knight)
    return img


def icon(size, fit, full=False):
    """The icon: the emblem on the dark blue, a rounded square, or the whole square for full"""
    img = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    ImageDraw.Draw(img).rounded_rectangle([0, 0, size - 1, size - 1], radius=0 if full else size // 6, fill=NAVY + (255,))
    img.alpha_composite(emblem(size, fit))
    return img


def check(img, tile=TILE, margin=MARGIN):
    """No pixel of the knight's white lies outside its allowed hex (the margin inside the orange, the gold rim and the
    dark blue around it). The knight is the only color with every channel high: the gold's blue is 122, the orange's 0,
    so a pixel whose darkest channel is over 160 is the knight or mostly the knight. Checked on the large icon, where the
    shapes are sharp, before it is scaled down"""
    side = img.size[0]
    r, g, b = img.convert("RGB").split()
    knight = ImageChops.darker(ImageChops.darker(r, g), b).point(lambda v: 255 if v > 160 else 0)
    # Half a pixel and the antialiasing of the hex's edge allowed
    allowed = hex_mask(side, side * (tile - margin) + 1.5)
    box = ImageChops.subtract(knight, allowed).getbbox()
    assert box is None, f"the knight reaches outside its hex at {box}"


def shadow(layer, blur, alpha):
    s = Image.new("RGBA", layer.size, (0, 0, 0, 0))
    s.putalpha(layer.getchannel("A").point(lambda v: v * alpha // 255))
    return s.filter(ImageFilter.GaussianBlur(blur))


def board_pattern(width, height, side):
    """A field of board tiles in the palette's colors, with the beige borders between them"""
    img = Image.new("RGBA", (width, height), NAVY + (255,))
    draw = ImageDraw.Draw(img)
    dx, dy = side * math.sqrt(3), side * 1.5
    for r in range(-1, int(height / dy) + 3):
        for q in range(-1, int(width / dx) + 3):
            cx, cy = q * dx + (dx / 2 if r % 2 else 0), r * dy
            color = TILES[(q * 7 + r * 3 + (q * r) % 5) % len(TILES)]
            draw.polygon(hexagon((cx, cy), side), fill=BEIGE + (255,))
            draw.polygon(hexagon((cx, cy), side - 6), fill=color + (255,))
    return img


def artwork(fit, width, height, title=True):
    """Discord's artwork: the board under a dark veil, the emblem with a soft light behind it, and the name"""
    img = board_pattern(width, height, side=min(width, height) // 6)
    img.alpha_composite(Image.new("RGBA", (width, height), NAVY + (165,)))
    size = int(min(width, height) * 0.5)
    cx, cy = width / 2, height * (0.4 if title else 0.5)
    glow = Image.new("RGBA", (width, height), (0, 0, 0, 0))
    ImageDraw.Draw(glow).ellipse([cx - size * 0.75, cy - size * 0.75, cx + size * 0.75, cy + size * 0.75], fill=(127, 162, 255, 70))
    img.alpha_composite(glow.filter(ImageFilter.GaussianBlur(size // 4)))
    mark = emblem(size, fit, rim=0.49, tile=0.455)
    check(mark, tile=0.455, margin=MARGIN)
    pos = (int(cx - size / 2), int(cy - size / 2))
    img.alpha_composite(shadow(mark, size // 30, 140), (pos[0], pos[1] + size // 40))
    img.alpha_composite(mark, pos)
    if title:
        draw = ImageDraw.Draw(img)
        font = ImageFont.truetype(os.path.join(FONTS, "OpenSans-ExtraBold.ttf"), int(height * 0.105))
        text = "Lanzenbrecher"
        box = draw.textbbox((0, 0), text, font=font)
        tx, ty = (width - (box[2] - box[0])) / 2 - box[0], cy + size * 0.56
        draw.text((tx + 4, ty + 5), text, font=font, fill=(0, 0, 0, 150))
        draw.text((tx, ty), text, font=font, fill=WHITE + (255,))
        small = ImageFont.truetype(os.path.join(FONTS, "OpenSans-SemiBold.ttf"), int(height * 0.038))
        sub = "Settle, trade and build against bots and friends"
        sb = draw.textbbox((0, 0), sub, font=small)
        draw.text(((width - (sb[2] - sb[0])) / 2 - sb[0], ty + (box[3] - box[1]) + height * 0.06), sub, font=small, fill=(201, 214, 245, 255))
    return img.convert("RGB")


def main():
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--art", help="also write the Discord app's icon and artwork into this folder")
    args = parser.parse_args()

    # Fitted on a small square, where rounding moves the knight by up to a pixel (two at 1024), so with a little room more
    # than the check asks for
    fit = fit_knight(TILE, MARGIN + 0.008)
    print(f"knight at {fit[0]:.3f} of the side, moved by {fit[1][0]:+.3f}, {fit[1][1]:+.3f}")
    # Drawn and checked large, then scaled down for each size
    master = icon(1024, fit)
    check(master)
    full = icon(1024, fit, full=True)
    check(full)
    for folder in ("Web", "Website"):
        out = os.path.join(ROOT, folder, "icons")
        os.makedirs(out, exist_ok=True)
        for name, (side, whole) in PAGE_ICONS.items():
            img = (full if whole else master).resize((side, side), Image.LANCZOS)
            # The home screen's icon opaque to its corners, the others with the rounded square's clear corners
            assert (img.getpixel((0, 0))[3] == 255) == whole, f"{name}: the corners are {'clear' if whole else 'filled'}"
            img.save(os.path.join(out, name), optimize=True)
    if args.art:
        os.makedirs(args.art, exist_ok=True)
        master.save(os.path.join(args.art, "icon-1024.png"))
        # Discord shows an app's icon as a circle or a rounded square: the whole square, the hex well inside either
        full.save(os.path.join(args.art, "discord-app-icon-1024.png"))
        artwork(fit, 1920, 1080).save(os.path.join(args.art, "discord-cover-16x9.png"))
        artwork(fit, 1300, 1100).save(os.path.join(args.art, "discord-cover-13x11.png"))
        artwork(fit, 1920, 1080, title=False).save(os.path.join(args.art, "discord-background-16x9.png"))
    print("written:", ", ".join(f"{folder}/icons/{name}" for folder in ("Web", "Website") for name in PAGE_ICONS), "and the art" if args.art else "")


if __name__ == "__main__":
    main()
