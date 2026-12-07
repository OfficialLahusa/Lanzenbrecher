// Classic maps from a seed, made on the page as the server makes them (MapGenerator.GenerateSeededClassic): the same seed
// and desert option give the same map, so a page previews a game's map by itself and the server does no work for it. The
// same steps in the same order with the same random numbers (Mulberry32, Common/SeededRandom.cs); a fixture both sides
// check holds them together (Web/test/fixtures/seeded-maps.json).

export const MaxSeed = 4294967295;

// Mulberry32: the next 32 random bits of a seed, as an unsigned number
export function mulberry32(seed) {
  let a = seed | 0;
  return () => {
    a = (a + 0x6d2b79f5) | 0;
    let t = Math.imul(a ^ (a >>> 15), 1 | a);
    t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
    return (t ^ (t >>> 14)) >>> 0;
  };
}

// A number below n from the next 32 bits (exact in floating point: 32 bits times a small n)
const belowOf = (next) => (n) => Math.floor((next() / 4294967296) * n);

const Width = 7, Height = 7;
// Even rows are shifted by half a tile (even-r), as Common.Coordinates
const toCube = (x, y) => {
  const q = x - Math.trunc((y + (y % 2)) / 2);
  return [q, y, -q - y];
};
const fromCube = (q, r) => [q + Math.trunc((r + (r & 1)) / 2), r];
const distance = (a, b) => Math.max(Math.abs(a[0] - b[0]), Math.abs(a[1] - b[1]), Math.abs(a[2] - b[2]));

// Each map position's neighbors on the map (by index y * 7 + x)
const Neighbors = Array.from({ length: Width * Height }, (_, i) => {
  const here = toCube(i % Width, Math.floor(i / Width));
  const list = [];
  for (let j = 0; j < Width * Height; j++) if (distance(here, toCube(j % Width, Math.floor(j / Width))) === 1) list.push(j);
  return list;
});

// The ports' places around the center (cube offsets) and the side they face (Common.Direction.Tile), as MapGenerator's
const PortPlaces = [[-2, -1, 3, 3], [0, -3, 3, 4], [2, -3, 1, 5], [3, -2, -1, 5], [3, 0, -3, 0], [1, 2, -3, 1], [-1, 3, -2, 1], [-3, 3, 0, 2], [-3, 1, 2, 3]];
// A corner's angle (Direction.ToAngle), a port's two corners those of its side and the next
const cornerAngle = (corner) => 150 + corner * 60;

export const pips = (number) => (number == null ? 0 : 6 - Math.abs(7 - number));

function shuffle(list, below) {
  for (let n = list.length - 1; n > 0; n--) {
    const k = below(n + 1);
    [list[k], list[n]] = [list[n], list[k]];
  }
}

// The map of a seed: every map position (by index y * 7 + x) with its type and number, the ports and the robber
export function classicMap(seed, centerDesert = false) {
  const below = belowOf(mulberry32(seed));
  const types = ["Brick", "Brick", "Brick", "Lumber", "Lumber", "Lumber", "Lumber", "Ore", "Ore", "Ore", "Grain", "Grain", "Grain", "Grain",
    "Wool", "Wool", "Wool", "Wool"];
  if (!centerDesert) types.push("Desert");
  const numbers = [2, 3, 3, 4, 4, 5, 5, 6, 6, 8, 8, 9, 9, 10, 10, 11, 11, 12];
  const portTypes = ["Generic", "Generic", "Generic", "Generic", "Lumber", "Brick", "Wool", "Grain", "Ore"];
  shuffle(types, below);
  shuffle(numbers, below);
  shuffle(portTypes, below);

  const tiles = new Array(Width * Height);
  let robber = null;
  const center = toCube(3, 3);
  for (let y = 0; y < Height; y++) {
    for (let x = 0; x < Width; x++) {
      const d = distance(toCube(x, y), center);
      let tile;
      if (centerDesert && d === 0) tile = { x, y, type: "Desert", number: null };
      else if (d < 3) {
        const type = types.shift();
        tile = { x, y, type, number: type === "Desert" ? null : numbers.shift() };
      } else tile = { x, y, type: d < 4 ? "Water" : "NonPlayable", number: null };
      if (tile.type === "Desert") robber = tile;
      tiles[y * Width + x] = tile;
    }
  }

  // No two red numbers (6 and 8) side by side: a red one beside another swaps with a black one that has no other red
  // neighbor, picked at random among them in map order, until none is left
  const isRed = (t) => t.number === 6 || t.number === 8;
  const isBlack = (t) => t.number != null && !isRed(t);
  const hasRedNeighbor = (i, except) => Neighbors[i].some((n) => n !== except && isRed(tiles[n]));
  for (;;) {
    const reds = [];
    for (let i = 0; i < tiles.length; i++) if (isRed(tiles[i]) && hasRedNeighbor(i, -1)) reds.push(i);
    if (reds.length === 0) break;
    const red = reds[below(reds.length)];
    const blacks = [];
    for (let i = 0; i < tiles.length; i++) if (isBlack(tiles[i]) && !hasRedNeighbor(i, red)) blacks.push(i);
    const black = blacks[below(blacks.length)];
    [tiles[red].number, tiles[black].number] = [tiles[black].number, tiles[red].number];
  }
  for (const tile of tiles) tile.pips = pips(tile.number);

  const ports = PortPlaces.map(([q, r, , side], i) => {
    const [x, y] = fromCube(center[0] + q, center[1] + r);
    return { x, y, type: portTypes[i], leftAngle: cornerAngle(side), rightAngle: cornerAngle((side + 1) % 6) };
  });
  return { tiles, ports, robber: { x: robber.x, y: robber.y } };
}

// A tile's center in the client's map coordinates (BoardLayout.TileCenter: tiles 120 on the side)
const Side = 120, Flat = (Math.sqrt(3) / 2) * Side;
const tileCenter = (x, y) => [x * 2 * Flat + (y % 2 === 0 ? Flat : 0), y * 1.5 * Side];

// The map as the page's board drawing takes it (WebView.BoardView), with nothing built and nothing rolled
export function previewBoard(map) {
  return {
    sideLength: Side,
    borderWidth: 20,
    width: Width,
    height: Height,
    tiles: map.tiles.map((t) => ({ x: t.x, y: t.y, type: t.type, number: t.number, pips: t.pips, center: tileCenter(t.x, t.y) })),
    ports: map.ports.map((p) => ({ type: p.type, center: tileCenter(p.x, p.y), leftAngle: p.leftAngle, rightAngle: p.rightAngle })),
    roads: [],
    buildings: [],
    robber: tileCenter(map.robber.x, map.robber.y),
    rolled: [],
  };
}

// A seed as typed: a whole number from 0 to 2^32 - 1, spaces allowed between its digits; null for anything else
export function parseSeed(text) {
  const digits = String(text ?? "").replace(/\s+/g, "");
  if (!/^\d{1,10}$/.test(digits)) return null;
  const seed = Number(digits);
  return seed <= MaxSeed ? seed : null;
}

// A random seed from the browser's random numbers
export function randomSeed() {
  return crypto.getRandomValues(new Uint32Array(1))[0];
}
