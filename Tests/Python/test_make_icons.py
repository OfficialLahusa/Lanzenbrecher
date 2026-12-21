"""The board the icon script draws (tools/make_icons.py) behind the landing page, the game's pages, the share picture and
the Discord art. Ports only on water along the coast, each facing land, never two on neighboring tiles, and at least one in
the picture for every island it shows. The land's kinds in a board's proportions, so every picture shows brick. A number
on every land tile but the desert, never two red ones (6 and 8) side by side. All of it the same when the script draws at
twice the size to scale down.

Skipped when Pillow is not installed.
Run from the repository root:  python -m unittest discover -s Tests/Python -v
"""

import math
import os
import sys
import unittest

REPO = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", ".."))
sys.path.insert(0, os.path.join(REPO, "tools"))

try:
    import make_icons
except ImportError as error:  # pragma: no cover - depends on the environment
    IMPORT_ERROR = error
else:
    IMPORT_ERROR = None

# The fields the script draws: the header's board (width, height, a tile's side), the share picture, Discord's two covers
# and its background (the side as artwork picks it)
FIELDS = [(2400, 1000, 1000 // 10), (1200, 630, 630 // 9), (1920, 1080, 1080 // 9), (1300, 1100, 1100 // 9)]
# And other pictures the script could draw, so the rules hold beyond the cases these four happen to meet
FIELDS += [(800, 600, 60), (640, 480, 50), (1600, 900, 90), (1500, 1500, 110), (3000, 1200, 80), (1000, 1800, 120), (2000, 700, 70)]


class PortsTest(unittest.TestCase):
    def setUp(self):
        if IMPORT_ERROR is not None:
            self.skipTest(f"Pillow is not installed: {IMPORT_ERROR}")

    @staticmethod
    def field(width, height, side):
        tiles = list(make_icons.board_tiles(width, height, side))
        return tiles, make_icons.port_tiles(tiles, side, width, height)

    def test_no_two_ports_lie_on_neighboring_tiles(self):
        for width, height, side in FIELDS:
            _, ports = self.field(width, height, side)
            # Neighbors' centers lie one tile width apart, the next ring's sqrt(3) widths
            dx = side * math.sqrt(3)
            for i, a in enumerate(ports):
                for b in ports[i + 1:]:
                    self.assertGreater(math.dist(a.center, b.center), 1.5 * dx, (width, height, a.place, b.place))

    def test_ports_lie_on_water_along_the_coast_and_face_land(self):
        for width, height, side in FIELDS:
            tiles, ports = self.field(width, height, side)
            land = {place: is_land for _, _, is_land, place in tiles}
            dx = side * math.sqrt(3)
            # Enough of them to read as the game's board, and in every field
            self.assertGreaterEqual(len(ports), 4, (width, height))
            for port in ports:
                self.assertFalse(land[port.place], port)
                x = port.center[0] + dx * math.cos(math.radians(port.angle))
                y = port.center[1] + dx * math.sin(math.radians(port.angle))
                self.assertTrue(make_icons.is_land(x / dx, y / dx), port)
                self.assertIn(port.kind, ["Generic", "Lumber", "Brick", "Wool", "Grain", "Ore"])

    def test_drawn_at_twice_the_size_the_same_ports(self):
        for width, height, side in FIELDS:
            _, ports = self.field(width, height, side)
            _, double = self.field(width * 2, height * 2, side * 2)
            self.assertEqual([(p.place, p.angle, p.kind) for p in ports], [(p.place, p.angle, p.kind) for p in double], (width, height))

    def test_every_island_in_the_picture_has_a_port_in_the_picture(self):
        for width, height, side in FIELDS:
            tiles, ports = self.field(width, height, side)
            dx = side * math.sqrt(3)
            island_of = {}
            for number, island in enumerate(islands(tiles, side)):
                for place in island:
                    island_of[place] = number
            # The island each port in the picture faces: the land tile one tile width away in its direction
            served = set()
            for port in ports:
                # Its ship, trade and ratio reach half a tile from its center, so all of it in the picture
                if not shown(port.center, width, height, side / 2):
                    continue
                x = port.center[0] + dx * math.cos(math.radians(port.angle))
                y = port.center[1] + dx * math.sin(math.radians(port.angle))
                faced = min(tiles, key=lambda t: math.dist(t[0], (x, y)))
                self.assertLess(math.dist(faced[0], (x, y)), dx / 4, port)
                served.add(island_of[faced[3]])
            for number, island in enumerate(islands(tiles, side)):
                # An island with only a tile or two at the picture's edge may have no room for a port inside it
                inside = [place for center, _, _, place in tiles if place in island and shown(center, width, height)]
                if len(inside) >= 3:
                    self.assertIn(number, served, (width, height, sorted(inside)))


def neighbors(tiles, side):
    """Each tile's neighbors by distance: their centers lie one tile width apart, the next ring's sqrt(3) widths"""
    dx = side * math.sqrt(3)
    result = {place: [] for _, _, _, place in tiles}
    for i, (a, _, _, pa) in enumerate(tiles):
        for b, _, _, pb in tiles[i + 1:]:
            if math.dist(a, b) < 1.2 * dx:
                result[pa].append(pb)
                result[pb].append(pa)
    return result


def islands(tiles, side):
    """The land's islands: sets of places joined through neighboring land tiles"""
    land = {place for _, _, is_land, place in tiles if is_land}
    near = neighbors(tiles, side)
    found, seen = [], set()
    for start in sorted(land):
        if start in seen:
            continue
        island, todo = set(), [start]
        while todo:
            place = todo.pop()
            if place in island:
                continue
            island.add(place)
            todo.extend(p for p in near[place] if p in land and p not in island)
        seen |= island
        found.append(island)
    return found


def shown(center, width, height, margin=0):
    """Whether a tile's center lies in the picture, at least the margin inside its edges"""
    return margin <= center[0] <= width - margin and margin <= center[1] <= height - margin


class LandAndNumbersTest(unittest.TestCase):
    def setUp(self):
        if IMPORT_ERROR is not None:
            self.skipTest(f"Pillow is not installed: {IMPORT_ERROR}")

    def test_the_land_in_a_boards_proportions_and_every_picture_shows_each_resource(self):
        bag = {kind: sum(make_icons.KIND_OF[color] == kind for color in make_icons.LAND) for kind in set(make_icons.KIND_OF.values())}
        for width, height, side in FIELDS:
            tiles = list(make_icons.board_tiles(width, height, side))
            kinds = [make_icons.KIND_OF[color] for _, color, is_land, _ in tiles if is_land]
            self.assertTrue(all(color == make_icons.WATER for _, color, is_land, _ in tiles if not is_land))
            # Drawn from full bags of a board's 19 tiles: each kind's count off its share by less than one bag's worth
            for kind, per_bag in bag.items():
                share = len(kinds) * per_bag / len(make_icons.LAND)
                self.assertLessEqual(abs(kinds.count(kind) - share), per_bag, (width, height, kind, kinds.count(kind)))
            seen = [make_icons.KIND_OF[color] for center, color, is_land, _ in tiles if is_land and shown(center, width, height)]
            for kind in ("Lumber", "Brick", "Wool", "Grain", "Ore"):
                self.assertGreaterEqual(seen.count(kind), 2, (width, height, kind))

    def test_a_number_on_every_land_tile_but_the_desert_and_no_two_red_ones_side_by_side(self):
        for width, height, side in FIELDS:
            tiles = list(make_icons.board_tiles(width, height, side))
            numbers = make_icons.board_numbers(tiles)
            for _, color, is_land, place in tiles:
                if is_land and make_icons.KIND_OF[color] != "Desert":
                    self.assertIn(numbers.get(place), set(make_icons.NUMBERS), place)
                else:
                    self.assertNotIn(place, numbers)
            red = {place for place, number in numbers.items() if number in (6, 8)}
            near = neighbors(tiles, side)
            for place in red:
                self.assertFalse(red & set(near[place]), (width, height, place, sorted(red & set(near[place]))))
            # Still red tokens in every picture, about as often as on a board (4 of 18) less the ones moved apart
            shown_red = [place for center, _, _, place in tiles if place in red and shown(center, width, height)]
            self.assertGreaterEqual(len(shown_red), 3, (width, height))
            self.assertGreater(len(red) / len(numbers), 0.12, (width, height))
            # Every number of a board appears, not only some
            self.assertEqual(set(numbers.values()), set(make_icons.NUMBERS), (width, height))

    def test_drawn_at_twice_the_size_the_same_land_and_numbers(self):
        for width, height, side in FIELDS:
            tiles = list(make_icons.board_tiles(width, height, side))
            double = list(make_icons.board_tiles(width * 2, height * 2, side * 2))
            self.assertEqual([(place, color) for _, color, _, place in tiles], [(place, color) for _, color, _, place in double])
            self.assertEqual(make_icons.board_numbers(tiles), make_icons.board_numbers(double), (width, height))


if __name__ == "__main__":
    unittest.main()
