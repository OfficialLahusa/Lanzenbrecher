// The page's own maps from a seed (mapgen.js), for the preview before a game opens: the random numbers, every map of the
// fixture the server checks as well (MapGenerator.GenerateSeededClassic, Tests/SeededMapTests.cs), the board the preview
// draws, and the seed as typed. Run with: npm test

import { test } from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { mulberry32, classicMap, previewBoard, parseSeed, MaxSeed } from "../src/mapgen.js";

const fixture = JSON.parse(readFileSync(new URL("./fixtures/seeded-maps.json", import.meta.url), "utf8"));

test("the random numbers are the server's, bit for bit", () => {
  const next = mulberry32(1);
  assert.deepEqual([next(), next(), next()], [2693262067, 11749833, 2265367787]);
  const last = mulberry32(4294967295);
  assert.deepEqual([last(), last(), last()], [3850105811, 813802916, 3073704848]);
});

test("every map of the fixture is the server's: the land with its numbers and pips, the ports and the robber", () => {
  for (const expected of fixture) {
    const map = classicMap(expected.seed, expected.centerDesert);
    const tiles = map.tiles.filter((t) => t.type !== "Water" && t.type !== "NonPlayable")
      .sort((a, b) => a.x - b.x || a.y - b.y)
      .map((t) => [t.x, t.y, t.type, t.number, t.pips]);
    assert.deepEqual(tiles, expected.tiles, `seed ${expected.seed}`);
    assert.deepEqual(map.ports.map((p) => [p.x, p.y, p.type, p.leftAngle, p.rightAngle]), expected.ports, `seed ${expected.seed}`);
    assert.deepEqual([map.robber.x, map.robber.y], expected.robber, `seed ${expected.seed}`);
  }
});

test("the preview's board has every tile at the client's place, the ports and the robber, and nothing built", () => {
  const board = previewBoard(classicMap(42, true));
  assert.equal(board.sideLength, 120);
  assert.equal(board.tiles.length, 49);
  const flat = (Math.sqrt(3) / 2) * 120;
  const tile = board.tiles.find((t) => t.x === 2 && t.y === 3);
  assert.ok(Math.abs(tile.center[0] - 2 * 2 * flat) < 1e-3 && Math.abs(tile.center[1] - 3 * 1.5 * 120) < 1e-3);
  const even = board.tiles.find((t) => t.x === 2 && t.y === 2);
  assert.ok(Math.abs(even.center[0] - (2 * 2 * flat + flat)) < 1e-3);
  assert.equal(board.ports.length, 9);
  assert.deepEqual(board.robber, board.tiles.find((t) => t.x === 3 && t.y === 3).center);
  assert.deepEqual([board.roads, board.buildings, board.rolled], [[], [], []]);
});

test("a seed is a whole number up to 2^32 - 1, typed with or without spaces", () => {
  assert.equal(MaxSeed, 4294967295);
  assert.equal(parseSeed("42"), 42);
  assert.equal(parseSeed(" 1 234 567 "), 1234567);
  assert.equal(parseSeed("4294967295"), 4294967295);
  assert.equal(parseSeed("4294967296"), null);
  assert.equal(parseSeed("-1"), null);
  assert.equal(parseSeed("12a"), null);
  assert.equal(parseSeed(""), null);
  assert.equal(parseSeed("1.5"), null);
});
