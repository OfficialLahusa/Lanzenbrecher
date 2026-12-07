"""The ports on the board the icon script draws (tools/make_icons.py) behind the landing page, the game's pages, the share
picture and the Discord art: only on water along the coast, each facing land, never two on neighboring tiles, and the same
choice when the script draws at twice the size to scale down.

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


class PortsTest(unittest.TestCase):
    def setUp(self):
        if IMPORT_ERROR is not None:
            self.skipTest(f"Pillow is not installed: {IMPORT_ERROR}")

    @staticmethod
    def field(width, height, side):
        tiles = list(make_icons.board_tiles(width, height, side))
        return tiles, make_icons.port_tiles(tiles, side)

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


if __name__ == "__main__":
    unittest.main()
