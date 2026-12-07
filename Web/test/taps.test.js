// A finger on the board (input.js): a tap near a building spot or a road takes it, though a finger is far bigger than the
// spot's circle on a phone's board, while the mouse keeps the client's tight areas; the nearest spot wins and the catch
// never reaches a neighbor's. Run with: npm test

import { test } from "node:test";
import assert from "node:assert/strict";
import { hitTest, catchRadius, TouchCatchCss } from "../src/input.js";

const side = 100;
// Two settlement spots one side apart (neighbors on the board), and a road between two others
const a = { kind: "settlement", center: [0, 0] }, b = { kind: "settlement", center: [side, 0] };
const road = { kind: "road", left: [0, 200], right: [side, 200] };

test("the mouse keeps the client's areas: a spot within 0.28 of a side, a road within 0.2", () => {
  assert.equal(hitTest({ x: 27, y: 0 }, [a, b], side), a);
  assert.equal(hitTest({ x: 0, y: 30 }, [a, b], side), null);
  assert.equal(hitTest({ x: 50, y: 219 }, [road], side), road);
  assert.equal(hitTest({ x: 50, y: 222 }, [road], side), null);
});

test("a finger's catch takes a spot further away, the nearest of two, and never more than half a side", () => {
  assert.equal(hitTest({ x: 0, y: 30 }, [a, b], side, 45), a);
  assert.equal(hitTest({ x: 40, y: 20 }, [a, b], side, 45), a);
  assert.equal(hitTest({ x: 60, y: 20 }, [a, b], side, 45), b);
  // However big the finger, the catch stops at half a side, so a tap between two spots takes the nearer one only
  assert.equal(hitTest({ x: 0, y: 55 }, [a, b], side, 500), null);
  assert.equal(hitTest({ x: 50, y: 236 }, [road], side, 45), road);
  assert.equal(hitTest({ x: 50, y: 250 }, [road], side, 45), null);
});

test("the catch is a fingertip in board units: about 22 CSS pixels through the frame's map view", () => {
  assert.equal(TouchCatchCss, 22);
  // A board 400 units wide drawn across 800 device pixels at a density of 2: one CSS pixel is one board unit
  const view = { display: [800, 1600], mapView: { center: [0, 0], size: [400, 800] }, layout: "mobile" };
  assert.equal(catchRadius(view, 2, false), 22);
  // A desktop window with the mouse: no catch beyond the client's
  assert.equal(catchRadius({ ...view, layout: "desktop" }, 2, false), 0);
  // A touch screen in the desktop layout (a tablet): the finger's catch
  assert.equal(catchRadius({ ...view, layout: "desktop" }, 2, true), 22);
  assert.equal(catchRadius({ ...view, layout: "wide" }, 1, false), 11);
});
