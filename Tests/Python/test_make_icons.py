"""The board the icon script draws (tools/make_icons.py) behind the landing page, the game's pages, the share picture and
the Discord art. Ports only on water along the coast, each facing land, never two on neighboring tiles, and at least one in
the picture for every island it shows. The land's kinds and the numbers in a board's proportions (4 lumber, 3 brick, 4
wool, 4 grain, 3 ore and a desert in 19 tiles, the 18 numbers from 2 to 12), each less than one tile off in every picture,
counted by the tiles whose centers it shows and by those it shows a part of. A number on every land tile but the desert,
never two red ones (6 and 8) side by side. All of it the same when the script draws at twice the size to scale down.

Skipped when Pillow is not installed.
Run from the repository root:  python -m unittest discover -s Tests/Python -v
"""

import math
import os
import sys
import unittest
from collections import Counter
from unittest import mock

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
# A board's 19 tiles and 18 numbers, as the game has them
BOARD_LAND = {"Lumber": 4, "Brick": 3, "Wool": 4, "Grain": 4, "Ore": 3, "Desert": 1}
BOARD_NUMBERS = {2: 1, 3: 2, 4: 2, 5: 2, 6: 2, 8: 2, 9: 2, 10: 2, 11: 2, 12: 1}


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


def in_part(center, width, height, side):
    """Whether a picture shows a part of a tile: its box, half a tile width to each side of its center and a side's length
    up and down, reaches into the picture"""
    half = side * math.sqrt(3) / 2
    return -half < center[0] < width + half and -side < center[1] < height + side


def views(tiles, width, height, side):
    """The places of the tiles a picture shows by their centers, of those it shows a part of, and of the whole field"""
    return {"centers": {place for center, _, _, place in tiles if shown(center, width, height)},
            "parts": {place for center, _, _, place in tiles if in_part(center, width, height, side)},
            "field": {place for _, _, _, place in tiles}}


class LandAndNumbersTest(unittest.TestCase):
    def setUp(self):
        if IMPORT_ERROR is not None:
            self.skipTest(f"Pillow is not installed: {IMPORT_ERROR}")

    def assertInProportion(self, found, board, context):
        """Nothing but the board's items, each less than one off its share of them, as a board of that many would hold"""
        self.assertLessEqual(set(found), set(board), context)
        total = sum(board.values())
        for item, per_board in board.items():
            share = len(found) * per_board / total
            self.assertLess(abs(found.count(item) - share), 1, (*context, item, found.count(item), round(share, 2)))

    def test_the_tiles_and_numbers_are_a_boards(self):
        self.assertEqual(Counter(make_icons.KIND_OF[color] for color in make_icons.LAND), BOARD_LAND)
        self.assertEqual(Counter(make_icons.NUMBERS), BOARD_NUMBERS)

    def test_every_picture_shows_the_land_in_a_boards_proportions(self):
        for width, height, side in FIELDS:
            tiles = list(make_icons.board_tiles(width, height, side))
            self.assertTrue(all(color == make_icons.WATER for _, color, is_land, _ in tiles if not is_land))
            kind = {place: make_icons.KIND_OF[color] for _, color, is_land, place in tiles if is_land}
            for view, places in views(tiles, width, height, side).items():
                self.assertInProportion([kind[place] for place in places if place in kind], BOARD_LAND, (width, height, view))
            # And so each resource more than once
            seen = [kind[place] for place in views(tiles, width, height, side)["centers"] if place in kind]
            for resource in ("Lumber", "Brick", "Wool", "Grain", "Ore"):
                self.assertGreaterEqual(seen.count(resource), 2, (width, height, resource))

    def assertNumbers(self, width, height, side, exact=("centers", "parts", "field")):
        """A number on every land tile but the desert, no two red ones side by side, and the numbers in a board's
        proportions in the views named (in the others less than two off)"""
        tiles = list(make_icons.board_tiles(width, height, side))
        numbers = make_icons.board_numbers(tiles, width, height, side)
        for _, color, is_land, place in tiles:
            if is_land and make_icons.KIND_OF[color] != "Desert":
                self.assertIn(numbers.get(place), BOARD_NUMBERS, place)
            else:
                self.assertNotIn(place, numbers)
        red = {place for place, number in numbers.items() if number in (6, 8)}
        near = neighbors(tiles, side)
        for place in red:
            self.assertFalse(red & set(near[place]), (width, height, place, sorted(red & set(near[place]))))
        for view, places in views(tiles, width, height, side).items():
            found = [numbers[place] for place in places if place in numbers]
            if view in exact:
                self.assertInProportion(found, BOARD_NUMBERS, (width, height, view))
            else:
                for number, per_board in BOARD_NUMBERS.items():
                    share = len(found) * per_board / sum(BOARD_NUMBERS.values())
                    self.assertLess(abs(found.count(number) - share), 2, (width, height, view, number))

    def test_a_number_on_every_land_tile_but_the_desert_in_a_boards_proportions_and_no_two_red_ones_side_by_side(self):
        # Every picture shows the numbers as a board has them, the red ones too
        for width, height, side in FIELDS:
            self.assertNumbers(width, height, side)

    def test_a_red_number_without_room_among_the_cut_tiles_moves_on_to_the_hidden_ones(self):
        # Pictures where the tiles the edges cut, beside the red numbers inside, have no room for all of their red ones: the
        # rest go to the tiles outside, so the picture still shows every number as a board has them by the tiles' centers
        for width, height, side in [(1214, 1591, 45), (503, 752, 41), (1921, 1248, 132)]:
            self.assertNumbers(width, height, side, exact=("centers", "field"))

    def test_drawn_at_twice_the_size_the_same_land_and_numbers(self):
        for width, height, side in FIELDS:
            tiles = list(make_icons.board_tiles(width, height, side))
            double = list(make_icons.board_tiles(width * 2, height * 2, side * 2))
            self.assertEqual([(place, color) for _, color, _, place in tiles], [(place, color) for _, color, _, place in double])
            self.assertEqual(make_icons.board_numbers(tiles, width, height, side),
                             make_icons.board_numbers(double, width * 2, height * 2, side * 2), (width, height))


class DrawingTest(unittest.TestCase):
    def setUp(self):
        if IMPORT_ERROR is not None:
            self.skipTest(f"Pillow is not installed: {IMPORT_ERROR}")

    def test_the_drawing_takes_the_numbers_and_ports_of_its_own_picture(self):
        # Drawn at twice the size: the numbers and ports for that size are the ones the picture's own size gives
        width, height, side = 640, 480, 50
        drawn, numbers, ports = {}, make_icons.board_numbers, make_icons.port_tiles
        with mock.patch.object(make_icons, "board_numbers", lambda *args: drawn.setdefault("numbers", numbers(*args))), \
                mock.patch.object(make_icons, "port_tiles", lambda *args: drawn.setdefault("ports", ports(*args))):
            make_icons.board_art(width, height, side)
        tiles = list(make_icons.board_tiles(width, height, side))
        self.assertEqual(drawn["numbers"], numbers(tiles, width, height, side))
        self.assertEqual([(p.place, p.angle, p.kind) for p in drawn["ports"]], [(p.place, p.angle, p.kind) for p in ports(tiles, side, width, height)])


if __name__ == "__main__":
    unittest.main()
