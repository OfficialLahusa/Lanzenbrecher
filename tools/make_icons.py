"""The project's icon: the client's knight ("mounted-knight" by Skoll, game-icons.net, CC BY 3.0, modified: recolored,
scaled to fit and framed) in white on an orange hex tile with a gold rim, on the game's dark blue. The knight is fitted
inside the orange hex with a margin, so neither its lance nor anything else reaches the rim, and every icon written is
checked for that pixel by pixel.

Writes the favicons of the game's page (Web/icons) and of the landing page (Website/icons), and the landing page's art
(Website/img): a field of islands drawn as the game draws a board (tiles, number tokens, ports) behind its header, the
emblem above its name and the picture a shared link shows. With --art DIR also the Discord app's icon and artwork into
DIR (uploaded in Discord's Developer Portal, not part of the repository).
Run from the repository's top: python tools/make_icons.py [--art DIR] (needs Pillow)."""
import argparse, math, os, random
from collections import Counter, namedtuple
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
WATER = (0x2d, 0x64, 0x9d)
# The land in a board's proportions: four each of lumber, wool and grain, three each of brick and ore, one desert
LAND = [TILES[0]] * 4 + [TILES[1]] * 3 + [TILES[2]] * 4 + [TILES[3]] * 4 + [TILES[4]] * 3 + [TILES[5]]
# The beige border around a land tile as the board draws it (BoardLayout: side 120, border 20): a band of a sixth of the
# side, centered on the tile's edge, so it reaches as far into the water as into the tile
BORDER = 20 / 120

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


def is_land(x, y):
    """Whether the tile at (x, y), in tile widths, is land: islands of a few tiles to a dozen, with channels and open water
    between them, from a few waves crossing each other (no randomness, so every run draws the same field)"""
    wave = math.sin(0.9 * x + 0.6) + math.sin(0.8 * y - 0.7 * x + 2.1) + 0.8 * math.sin(0.55 * (x + 1.7 * y) + 4.0)
    return wave > -0.35


def in_proportion(items, count, rng):
    """count draws of the items in their proportions, where every run of draws from the first holds each item less than one
    off its share: each draw takes the item furthest behind its share (ties broken by the random source)"""
    weights, taken, drawn = Counter(items), Counter(), []
    for n in range(1, count + 1):
        item = max(weights, key=lambda item: (n * weights[item] / len(items) - taken[item], rng.random()))
        taken[item] += 1
        drawn.append(item)
    return drawn


def tile_tier(center, width, height, side):
    """How much of a tile a picture of width by height shows: 0 its center, 1 only a part (its box, half a tile width to each
    side of its center and a side's length up and down, reaches into the picture), 2 nothing"""
    x, y = center
    if 0 <= x <= width and 0 <= y <= height:
        return 0
    half = side * math.sqrt(3) / 2
    return 1 if -half < x < width + half and -side < y < height + side else 2


def by_tier(tiers, rng):
    """The places of each tier (by tile_tier), each tier's in a shuffled order"""
    groups = [[place for place, tier in tiers.items() if tier == t] for t in range(3)]
    for group in groups:
        rng.shuffle(group)
    return groups


def hex_neighbors(place):
    """The six places around a tile, in rows where every odd row is moved half a tile to the right (as board_tiles lays
    them out)"""
    q, r = place
    shift = r % 2
    return [(q - 1, r), (q + 1, r), (q - 1 + shift, r - 1), (q + shift, r - 1), (q - 1 + shift, r + 1), (q + shift, r + 1)]


def board_tiles(width, height, side):
    """A field of board tiles covering width by height, in rows: each tile's center, its color, whether it is land, and its
    place"""
    dx, dy = side * math.sqrt(3), side * 1.5
    field = []
    for r in range(-1, int(height / dy) + 3):
        for q in range(-1, int(width / dx) + 3):
            center = (q * dx + (dx / 2 if r % 2 else 0), r * dy)
            field.append((center, is_land(center[0] / dx, center[1] / dx), (q, r)))
    # The land's kinds in a board's proportions, first on the tiles whose centers the picture shows, then on those it shows
    # a part of, then on the rest, so the picture shows them as a board has them (each kind less than a tile off), the same
    # with the tiles it cuts and on the whole field. In a shuffled order within each of the three, so they lie at random
    rng = random.Random(1)
    groups = by_tier({place: tile_tier(center, width, height, side) for center, land, place in field if land}, rng)
    order = [place for group in groups for place in group]
    kinds = dict(zip(order, in_proportion(LAND, len(order), rng)))
    for center, land, place in field:
        yield center, kinds[place] if land else WATER, land, place


def board_numbers(tiles, width, height, side):
    """The number token on each land tile but the desert, by place: in a board's proportions in the picture of width by
    height as board_tiles places the kinds, and no two red tokens (6 and 8) side by side, as on the game's board"""
    rng = random.Random(2)
    groups = by_tier({place: tile_tier(center, width, height, side) for center, color, land, place in tiles
                      if land and KIND_OF[color] != "Desert"}, rng)
    drawn, numbers, start = in_proportion(NUMBERS, sum(map(len, groups)), rng), {}, 0
    for group in groups:
        end = start + len(group)
        reds = [i for i in range(start, end) if drawn[i] in RED]
        chosen = red_places(group, len(reds), numbers, rng)
        # A red one with no room left here (in the thin ring of tiles the picture cuts, beside the red ones inside) trades
        # places with the next groups' first other number
        later = (i for i in range(end, len(drawn)) if drawn[i] not in RED)
        for i in reds[len(chosen):]:
            j = next(later, None)
            if j is None:
                raise ValueError(f"no room for {len(reds) - len(chosen)} more red numbers among {len(group)} tiles and no "
                                 "other number after them to trade places with")
            drawn[i], drawn[j] = drawn[j], drawn[i]
        mine = drawn[start:end]
        numbers.update(zip(chosen, [number for number in mine if number in RED]))
        # The others on the rest of the group's tiles, in a shuffled order
        others = [number for number in mine if number not in RED]
        rng.shuffle(others)
        numbers.update(zip([place for place in group if place not in chosen], others))
        start = end
    return numbers


def red_places(group, count, numbers, rng):
    """Up to count of the group's places for red numbers, none beside another or beside a red one in numbers: the most that
    a few shuffled orders find"""
    best = []
    for _ in range(50):
        spots, chosen = group[:], []
        rng.shuffle(spots)
        for place in spots:
            if len(chosen) < count and not any(numbers.get(p) in RED or p in chosen for p in hex_neighbors(place)):
                chosen.append(place)
        if len(chosen) > len(best):
            best = chosen
        if len(best) == count:
            break
    return best


def place_hash(q, r, salt=0):
    """A well mixed number for a tile's place (and a salt for each use), the same on every run"""
    h = ((q * 92837111) ^ (r * 689287499) ^ (salt * 2654435761)) & 0xFFFFFFFF
    return ((h ^ (h >> 13)) * 1274126177) & 0xFFFFFFFF


def board_pattern(width, height, side):
    """The field of tiles drawn as the board draws them: every tile filled, then the beige band around each land tile. On
    water, so the hairline gaps between two filled polygons don't show"""
    img = Image.new("RGBA", (width, height), WATER + (255,))
    draw = ImageDraw.Draw(img)
    tiles = list(board_tiles(width, height, side))
    for center, color, *_ in tiles:
        draw.polygon(hexagon(center, side), fill=color + (255,))
    border = side * BORDER
    for center, color, land, _ in tiles:
        if land:
            # The band from half the border outside the tile's edge to half inside it, its inside filled again
            draw.polygon(hexagon(center, side + border / 2), fill=BEIGE + (255,))
            draw.polygon(hexagon(center, side - border / 2), fill=color + (255,))
    return img


# The game's board pieces (Web/src/board.js, theme.js): the tiles' kinds by color, the atlas's sprites, the ports' brown, the
# number tokens' face and rim, and the numbers in a board's proportions
KIND_OF = dict(zip(TILES, ["Lumber", "Brick", "Wool", "Grain", "Ore", "Desert"]))
PALETTE = {kind: color for color, kind in KIND_OF.items()}
SPRITE = {"Lumber": 0, "Brick": 1, "Wool": 2, "Grain": 3, "Ore": 4, "QuestionMark": 6, "Desert": 11, "Port": 12}
PORT_BROWN = (0x65, 0x35, 0x0f)
TOKEN_FACE, TOKEN_RIM = (230, 230, 120), (200, 196, 100)
NUMBERS = [2, 3, 3, 4, 4, 5, 5, 6, 6, 8, 8, 9, 9, 10, 10, 11, 11, 12]
RED = (6, 8)
_atlas = []


def icon_color(kind):
    """The darker icon color of a tile's kind (ColorPalette.GetTileIconColor)"""
    color = PALETTE[kind]
    if kind in ("Grain", "Brick"):
        fac = 255 / max(color) * (0.8 if kind == "Grain" else 0.7)
        return tuple(c * int(c * fac) // 255 for c in color)
    if kind == "Wool":
        return (230, 230, 230)
    return tuple(c * 128 // 255 for c in color)


def sprite(name, size, tint):
    """A sprite of the client's atlas (512 pixel cells, eight to a row) at a size, its white tinted as the game tints it"""
    if not _atlas:
        _atlas.append(Image.open(os.path.join(ROOT, "Client", "res", "atlas.png")).convert("RGBA"))
    i = SPRITE[name]
    cell = _atlas[0].crop(((i % 8) * 512, (i // 8) * 512, (i % 8 + 1) * 512, (i // 8 + 1) * 512)).resize((size, size), Image.LANCZOS)
    r, g, b, a = cell.split()
    return Image.merge("RGBA", tuple(band.point(lambda v, t=t: v * t // 255) for band, t in zip((r, g, b), tint)) + (a,))


Port = namedtuple("Port", "center place angle kind")


def port_kind(h):
    """A port's trade by its hash: a third of them 3:1, the rest 2:1 for one resource"""
    return "Generic" if (h >> 8) % 3 == 0 else ["Lumber", "Brick", "Wool", "Grain", "Ore"][(h >> 12) % 5]


def port_tiles(tiles, side, width, height):
    """The ports of a field of tiles covering width by height: about every third water tile on the coast, never two side
    by side, each facing one of its land neighbors (the angle from the water tile's center to the land's), a third of them
    3:1. Then every island with three tiles or more in the picture and no port there gets one on a water tile beside it,
    well inside the picture and still beside no other port"""
    dx = side * math.sqrt(3)
    # Never beside another port, as on the game's board: a neighbor's center lies one tile width away, the next ring's
    # sqrt(3) widths
    free = lambda center: all(math.dist(center, port.center) >= 1.5 * dx for port in ports)
    ports = []
    for (cx, cy), _, land, (q, r) in tiles:
        if land:
            continue
        coast = [a for a in range(-60, 300, 60) if is_land((cx + dx * math.cos(math.radians(a))) / dx, (cy + dx * math.sin(math.radians(a))) / dx)]
        h = place_hash(q, r, 1)
        if not coast or h % 3 or not free((cx, cy)):
            continue
        ports.append(Port((cx, cy), (q, r), coast[(h >> 4) % len(coast)], port_kind(h)))

    # The islands: land joined through neighboring land tiles, each tile's island by its place
    center_of = {place: center for center, _, _, place in tiles}
    land = {place for _, _, is_land, place in tiles if is_land}
    island_of = {}
    for start in sorted(land):
        if start in island_of:
            continue
        todo = [start]
        while todo:
            place = todo.pop()
            if place not in island_of:
                island_of[place] = start
                todo.extend(p for p in hex_neighbors(place) if p in land and p not in island_of)
    # A port in the picture with its ship, trade and ratio half a tile inside its edges, a tile's center anywhere in it
    margin = side / 2
    inside = lambda c, m: m <= c[0] <= width - m and m <= c[1] <= height - m
    # The angle from a water tile to a neighbor, as one of the six directions the ports use
    angle = lambda a, b: (round(math.degrees(math.atan2(b[1] - a[1], b[0] - a[0])) / 60) * 60 + 60) % 360 - 60
    faced = lambda port: next((p for p in hex_neighbors(port.place) if p in land and angle(port.center, center_of[p]) == port.angle), None)

    served = set()
    for port in ports:
        p = faced(port)
        if p is not None and inside(port.center, margin):
            served.add(island_of[p])
    for island in sorted(set(island_of.values())):
        shown = [p for p in land if island_of[p] == island and inside(center_of[p], 0)]
        if len(shown) < 3 or island in served:
            continue
        # The water tiles beside the island, in the picture and beside no port, in an order by their places' hashes
        water = {w for p in land if island_of[p] == island for w in hex_neighbors(p) if w in center_of and w not in land}
        spots = sorted((w for w in water if inside(center_of[w], margin) and free(center_of[w])), key=lambda w: place_hash(*w, 3))
        if not spots:
            continue
        spot = spots[0]
        h = place_hash(*spot, 1)
        # Facing one of the island's tiles beside it
        toward = sorted(angle(center_of[spot], center_of[p]) for p in hex_neighbors(spot) if p in land and island_of[p] == island)
        ports.append(Port(center_of[spot], spot, toward[(h >> 4) % len(toward)], port_kind(h)))
        served.add(island)
    return ports


def board_art(width, height, side, icons=True, supersample=2):
    """The field as the game draws a board: the tiles with their borders, ports on some of the water along the coast (a
    brown dock toward the land, the ship, the trade's type and its ratio), a number token on each land tile but the
    desert, and with icons each land tile's two icons. Drawn at twice the size and scaled down, so the edges are smooth"""
    s = supersample
    side *= s
    img = board_pattern(width * s, height * s, side)
    draw = ImageDraw.Draw(img)
    tiles = list(board_tiles(width * s, height * s, side))
    border, icon = side * BORDER, round(side * 7 / 15)
    unit = side / 120
    paste = lambda layer, x, y: img.alpha_composite(layer, (round(x), round(y)))

    # Each port: the brown dock toward its land, the ship, the trade's type and its ratio
    for (cx, cy), _, a, kind in port_tiles(tiles, side, width * s, height * s):
        at = lambda angle, d: (cx + d * math.cos(math.radians(angle)), cy + d * math.sin(math.radians(angle)))
        draw.polygon([at(a - 30, side - border / 2), at(a + 30, side - border / 2), at(a + 30, side * 0.75), at(a - 30, side * 0.75)], fill=PORT_BROWN + (255,))
        paste(sprite("Port", icon, PORT_BROWN), cx - icon / 2, cy - icon / 2 + side / 2.5)
        paste(sprite("QuestionMark" if kind == "Generic" else kind, icon, icon_color("Wool" if kind == "Generic" else kind)), cx - icon / 2, cy - icon / 2 - side / 2.5)
        font = ImageFont.truetype(os.path.join(FONTS, "OpenSans-Regular.ttf"), round(side * 8 / 30))
        text = "3:1" if kind == "Generic" else "2:1"
        box = draw.textbbox((0, 0), text, font=font)
        draw.text((cx - 2 * unit - (box[0] + box[2]) / 2, cy - (box[1] + box[3]) / 2), text, font=font, fill=WHITE + (255,))

    # Each land tile's icons, then its number token: a soft shadow, the rim, the face, the number (6 and 8 in red) and its
    # pips (as many as the number's chances out of 36)
    radius = side / 3
    shade = Image.new("RGBA", img.size, (0, 0, 0, 0))
    shade_draw = ImageDraw.Draw(shade)
    tokens, numbers = [], board_numbers(tiles, width * s, height * s, side)
    for (cx, cy), color, land, place in tiles:
        if not land:
            continue
        kind = KIND_OF[color]
        if icons:
            for i in (-1, 1):
                paste(sprite(kind, icon, icon_color(kind)), cx - icon / 2, cy - icon / 2 + i * side / 1.75)
        if kind != "Desert":
            tokens.append(((cx, cy), numbers[place]))
            o = 3 * unit
            shade_draw.ellipse([cx + o - radius - unit, cy + o - radius - unit, cx + o + radius + unit, cy + o + radius + unit], fill=(0, 0, 0, 70))
    img.alpha_composite(shade)
    font = ImageFont.truetype(os.path.join(FONTS, "OpenSans-Bold.ttf"), round(side * 0.35))
    pip, spacing = side / 21, radius / 6
    for (cx, cy), number in tokens:
        draw.ellipse([cx - radius, cy - radius, cx + radius, cy + radius], fill=TOKEN_RIM + (255,))
        face = radius - 2 * unit
        draw.ellipse([cx - face, cy - face, cx + face, cy + face], fill=TOKEN_FACE + (255,))
        ink = (255, 0, 0, 255) if number in RED else (0, 0, 0, 255)
        box = draw.textbbox((0, 0), str(number), font=font)
        draw.text((cx - (box[0] + box[2]) / 2, cy - radius * 0.08 - (box[1] + box[3]) / 2), str(number), font=font, fill=ink)
        pips = 6 - abs(7 - number)
        left, y = cx - (pips - 1) * spacing / 2, cy + radius * 0.64
        for i in range(pips):
            draw.ellipse([left + i * spacing - pip / 2, y - pip / 2, left + i * spacing + pip / 2, y + pip / 2], fill=ink)
    return img.resize((width, height), Image.LANCZOS)


def artwork(fit, width, height, title=True):
    """Discord's artwork and the landing page's share picture: the board under a dark veil, the emblem with a soft light
    behind it, and the name"""
    img = board_art(width, height, min(width, height) // 9)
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
        # A soft dark patch behind the name and the line below it, so the board's numbers don't show through the text
        patch = Image.new("RGBA", (width, height), (0, 0, 0, 0))
        pw, ph, py = (box[2] - box[0]) * 0.62, height * 0.13, ty + height * 0.09
        ImageDraw.Draw(patch).ellipse([width / 2 - pw, py - ph, width / 2 + pw, py + ph], fill=NAVY + (190,))
        img.alpha_composite(patch.filter(ImageFilter.GaussianBlur(height // 30)))
        draw = ImageDraw.Draw(img)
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
    # The landing page's art: the board behind its header (its veil and light come from the page's CSS), the emblem above
    # its name (shown at up to 160 CSS pixels, so three times that), and the picture a shared link shows (1200 by 630, as
    # the link previews ask for)
    site = os.path.join(ROOT, "Website", "img")
    board_art(2400, 1000, 1000 // 10).convert("RGB").save(os.path.join(site, "board.webp"), quality=82, method=6)
    mark = emblem(480, fit)
    check(mark)
    mark.save(os.path.join(site, "emblem.png"), optimize=True)
    artwork(fit, 1200, 630).save(os.path.join(site, "og.jpg"), quality=88, optimize=True, progressive=True)
    if args.art:
        os.makedirs(args.art, exist_ok=True)
        master.save(os.path.join(args.art, "icon-1024.png"))
        # Discord shows an app's icon as a circle or a rounded square: the whole square, the hex well inside either
        full.save(os.path.join(args.art, "discord-app-icon-1024.png"))
        artwork(fit, 1920, 1080).save(os.path.join(args.art, "discord-cover-16x9.png"))
        artwork(fit, 1300, 1100).save(os.path.join(args.art, "discord-cover-13x11.png"))
        artwork(fit, 1920, 1080, title=False).save(os.path.join(args.art, "discord-background-16x9.png"))
    print("written:", ", ".join(f"{folder}/icons/{name}" for folder in ("Web", "Website") for name in PAGE_ICONS),
          "and Website/img/board.webp, emblem.png, og.jpg", "and the Discord art" if args.art else "")


if __name__ == "__main__":
    main()
