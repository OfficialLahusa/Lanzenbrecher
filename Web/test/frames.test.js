// What each frame redraws and the layers that spare the rest (frames.js): the canvas's pixel scale on a dense phone, which
// frames redraw the board and the HUD and which only the cards in flight, the board's lower layer kept as a bitmap until
// the board or its view changes, the cards' own canvas, and the frame counts of ?perf. Run with: npm test (in Web/)

import { test } from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import {
  renderDpr, MaxRenderDpr, frameWork, AmbientInterval, baseKey, sameKey, keepBoard, createBoardLayer, createFlightsLayer, createFrameStats,
  effectStep, MaxEffectStep, inSpareTime,
} from "../src/frames.js";

test("the canvas takes the device's pixel ratio up to 2: a phone's 3 is drawn at 2, a desktop's as it is", () => {
  assert.equal(MaxRenderDpr, 2);
  assert.equal(renderDpr(3), 2);
  assert.equal(renderDpr(2.625), 2);
  assert.equal(renderDpr(2), 2);
  assert.equal(renderDpr(1.5), 1.5);
  assert.equal(renderDpr(1), 1);
  // A zoomed-out window keeps its ratio below 1
  assert.equal(renderDpr(0.8), 0.8);
  // A browser that gives none, or nonsense, counts as 1
  for (const none of [undefined, null, 0, -2, NaN, Infinity]) assert.equal(renderDpr(none), 1, String(none));
});

test("input and movement redraw everything at once, the cards alone redraw only their own canvas", () => {
  assert.equal(frameWork({ interactive: true }), "main");
  assert.equal(frameWork({ interactive: true, sinceMain: 0 }), "main");
  assert.equal(frameWork({ interactive: true, flights: true, sinceMain: 1 }), "main");
  assert.equal(frameWork({ flights: true, sinceMain: 0 }), "flights");
  assert.equal(frameWork({ flights: true, sinceMain: 1000 }), "flights");
  assert.equal(frameWork({}), null);
  assert.equal(frameWork({ sinceMain: 1000 }), null);
});

test("what moves on its own (a pulse, a spinner, a flash) redraws at most about 60 times a second", () => {
  // A 60 Hz screen's frames pass, every other frame of a 120 Hz screen waits
  assert.equal(frameWork({ ambient: true, sinceMain: 1000 / 60 }), "main");
  assert.equal(frameWork({ ambient: true, sinceMain: 1000 / 120 }), null);
  assert.equal(frameWork({ ambient: true, sinceMain: AmbientInterval }), "main");
  assert.equal(frameWork({ ambient: true, sinceMain: AmbientInterval - 0.01 }), null);
  // A frame the pulse waits out still moves the cards
  assert.equal(frameWork({ ambient: true, flights: true, sinceMain: 1000 / 120 }), "flights");
  // Between the two refresh rates, with room for a 60 Hz screen's late frames
  assert.ok(AmbientInterval > 1000 / 120 && AmbientInterval < 1000 / 60);
});

// A view as the page lays it out, with what the board's lower layer draws and what is drawn over it each frame
const view = () => ({
  display: [780, 1688],
  uiScale: 1.95,
  mapView: { center: [10, 20], size: [300, 650] },
  board: {
    sideLength: 60, borderWidth: 6,
    tiles: [{ type: "Brick", center: [0, 0], number: 6, pips: 5 }], ports: [{ type: "Generic" }], roads: [{ owner: 0 }],
    buildings: [{ type: "Settlement", owner: 0, center: [1, 2] }], robber: [0, 0], rolled: [], rollAge: 3,
  },
});

test("the board's lower layer keeps its key while the board and its view stay the same", () => {
  const v = view();
  assert.ok(sameKey(baseKey(v), baseKey(v)));
  // Every frame copies the board to note the roll's age: the same arrays, the same key
  assert.ok(sameKey(baseKey(v), baseKey({ ...v, board: { ...v.board, rollAge: 4 } })));
  // What the frame draws over the layer is not part of it: buildings, the robber, the last roll
  assert.ok(sameKey(baseKey(v), baseKey({ ...v, board: { ...v.board, buildings: [], robber: [5, 5], rolled: [[1, 1]] } })));
});

test("a view with the same tiles, ports and roads keeps the board's arrays, and only what differs is new", () => {
  const before = view().board, next = structuredClone(before);
  next.robber = [7, 7];
  next.buildings = [];
  const kept = keepBoard(before, next);
  assert.ok(kept.tiles === before.tiles && kept.ports === before.ports && kept.roads === before.roads);
  // The rest is the new view's
  assert.deepEqual([kept.robber, kept.buildings], [[7, 7], []]);
  for (const name of ["tiles", "ports", "roads"]) {
    const changed = structuredClone(before);
    changed[name][0].owner = 3;
    const mixed = keepBoard(before, changed);
    for (const other of ["tiles", "ports", "roads"]) assert.equal(mixed[other], other === name ? changed[name] : before[other], `${other} with new ${name}`);
  }
  // The first view, and a view without a board
  assert.equal(keepBoard(undefined, next), next);
  assert.equal(keepBoard(before, undefined), undefined);
});

test("work for the page's spare time runs one piece per idle moment, in order, and asks for no more after the last", () => {
  const done = [], asked = [];
  inSpareTime([1, 2, 3].map((n) => () => done.push(n)), (work) => asked.push(work));
  assert.deepEqual(done, []);
  for (let i = 1; i <= 3; i++) {
    assert.equal(asked.length, 1);
    asked.shift()();
    assert.equal(done.length, i);
  }
  assert.deepEqual([done, asked], [[1, 2, 3], []]);
  // One piece that fails doesn't keep the others from running
  inSpareTime([() => { throw new Error("no canvas"); }, () => done.push(4)], (work) => asked.push(work));
  assert.throws(() => asked.shift()());
  asked.shift()();
  assert.equal(done.at(-1), 4);
  inSpareTime([], (work) => asked.push(work));
  assert.equal(asked.length, 0);
});

test("a frame moves the cards on by the time since the last one, by a short step after a stall, and not at all after a long gap", () => {
  assert.equal(effectStep(1 / 60), 1 / 60);
  assert.equal(effectStep(0.3), MaxEffectStep);
  assert.equal(effectStep(1), MaxEffectStep);
  assert.equal(effectStep(1.01), null);
  assert.equal(effectStep(-0.1), 0);
  assert.ok(MaxEffectStep >= 1 / 30 && MaxEffectStep < 0.1);
});

test("a new board, a moved or zoomed camera and a resized window each need the layer anew", () => {
  const v = view(), key = baseKey(v);
  const changed = {
    tiles: { ...v, board: { ...v.board, tiles: [...v.board.tiles] } },
    ports: { ...v, board: { ...v.board, ports: [...v.board.ports] } },
    roads: { ...v, board: { ...v.board, roads: [...v.board.roads] } },
    side: { ...v, board: { ...v.board, sideLength: 61 } },
    border: { ...v, board: { ...v.board, borderWidth: 5 } },
    moved: { ...v, mapView: { ...v.mapView, center: [11, 20] } },
    movedY: { ...v, mapView: { ...v.mapView, center: [10, 21] } },
    zoomed: { ...v, mapView: { ...v.mapView, size: [310, 650] } },
    zoomedY: { ...v, mapView: { ...v.mapView, size: [300, 651] } },
    wider: { ...v, display: [781, 1688] },
    taller: { ...v, display: [780, 1689] },
  };
  for (const [name, other] of Object.entries(changed)) assert.equal(sameKey(key, baseKey(other)), false, name);
  assert.equal(sameKey(null, key), false);
  assert.equal(sameKey(key, null), false);
  // Keys of different lengths differ, whichever is longer
  assert.equal(sameKey([1, 2], [1, 2, 3]), false);
  assert.equal(sameKey([1, 2, 3], [1, 2]), false);
  assert.equal(sameKey([], []), true);
  // NaN equals itself, 0 and -0 differ (Object.is)
  assert.equal(sameKey([NaN], [NaN]), true);
  assert.equal(sameKey([0], [-0]), false);
});

// A canvas that records what is done to it, with a context that records its calls (its transform as given, as a context a
// page drew with before)
function fakeCanvas(transform = [1, 0, 0, 1, 0, 0]) {
  const calls = [], listeners = {};
  const ctx = {
    calls,
    transform,
    setTransform(...m) {
      this.transform = m;
      calls.push(["setTransform", ...m]);
    },
    clearRect: (...a) => calls.push(["clearRect", ...a]),
    drawImage: (...a) => calls.push(["drawImage", ...a]),
  };
  const canvas = {
    calls, ctx, sized: 0, contexts: 0,
    _w: 0, _h: 0,
    get width() { return this._w; },
    set width(v) { this._w = v; this.sized++; },
    get height() { return this._h; },
    set height(v) { this._h = v; this.sized++; },
    getContext() {
      this.contexts++;
      return ctx;
    },
    addEventListener: (name, fn) => (listeners[name] = fn),
    fire: (name) => listeners[name]?.(),
  };
  return canvas;
}

test("the layer is painted once and then copied onto the screen at its corner, until its key changes", () => {
  const made = [];
  const layer = createBoardLayer(() => {
    // A context left scaled and moved: the layer paints from the corner all the same
    const c = fakeCanvas([2, 0, 0, 2, 5, 7]);
    made.push(c);
    return c;
  });
  const screen = fakeCanvas().ctx, v = view();
  let painted = 0;
  const paint = (g) => {
    painted++;
    // The layer is painted from its corner, whatever the screen's context does
    assert.deepEqual(g.transform, [1, 0, 0, 1, 0, 0]);
  };
  const copies = () => screen.calls.filter((c) => c[0] === "drawImage");
  assert.equal(layer.draw(screen, v, false, paint), true);
  assert.equal(made.length, 1);
  assert.equal(painted, 1);
  assert.deepEqual([made[0].width, made[0].height], [780, 1688]);
  assert.deepEqual(copies(), [["drawImage", made[0], 0, 0]]);
  // The next frames copy it again without painting
  layer.draw(screen, { ...v, board: { ...v.board, rollAge: 9 } }, false, paint);
  layer.draw(screen, v, false, paint);
  assert.equal(painted, 1);
  assert.equal(copies().length, 3);
  // One canvas for good
  assert.equal(made.length, 1);
  // A new position paints it anew
  layer.draw(screen, { ...v, board: { ...v.board, roads: [] } }, false, paint);
  assert.equal(painted, 2);
  // A resized window too, at its new size
  layer.draw(screen, { ...v, display: [800, 1700] }, false, paint);
  assert.equal(painted, 3);
  assert.deepEqual([made[0].width, made[0].height], [800, 1700]);
  // Back at the first size the position is the same, but the canvas held the other size's pixels
  layer.draw(screen, v, false, paint);
  assert.equal(painted, 4);
});

test("while the board moves the layer is left alone and the board is drawn straight onto the screen", () => {
  const made = [];
  const layer = createBoardLayer(() => {
    const c = fakeCanvas();
    made.push(c);
    return c;
  });
  const screen = fakeCanvas().ctx, v = view();
  let painted = 0;
  assert.equal(layer.draw(screen, v, true, () => painted++), false);
  assert.equal(painted, 0);
  assert.equal(screen.calls.length, 0);
  // At rest again it paints the view it then has
  assert.equal(layer.draw(screen, v, false, () => painted++), true);
  assert.equal(painted, 1);
});

test("without a canvas, or with a lost or restored one, the layer paints anew or lets the screen draw the board itself", () => {
  const none = createBoardLayer(() => null);
  assert.equal(none.draw(fakeCanvas().ctx, view(), false, () => assert.fail("nothing to paint on")), false);
  // A canvas whose context the browser refuses
  const refused = createBoardLayer(() => ({ ...fakeCanvas(), getContext: () => null }));
  assert.equal(refused.draw(fakeCanvas().ctx, view(), false, () => assert.fail("no context")), false);
  // A restored context lost the pixels: the next frame paints again
  let canvas = null;
  const layer = createBoardLayer(() => (canvas = fakeCanvas()));
  const screen = fakeCanvas().ctx, v = view();
  let painted = 0;
  layer.draw(screen, v, false, () => painted++);
  canvas.fire("contextrestored");
  layer.draw(screen, v, false, () => painted++);
  assert.equal(painted, 2);
  // Forgotten (the page hidden): painted anew on the next frame
  layer.clear();
  layer.draw(screen, v, false, () => painted++);
  assert.equal(painted, 3);
  // A window of no size (a hidden frame): the screen draws the board itself, nothing is copied from an empty canvas
  const copies = screen.calls.filter((c) => c[0] === "drawImage").length;
  for (const display of [[0, 0], [0, 1688], [780, 0]]) assert.equal(layer.draw(screen, { ...v, display }, false, () => painted++), false);
  assert.equal(painted, 3);
  assert.equal(screen.calls.filter((c) => c[0] === "drawImage").length, copies);
});

test("the cards' canvas is cleared and drawn only while cards fly, and cleared once after the last", () => {
  const canvas = fakeCanvas(), v = view();
  const drawn = [];
  const layer = createFlightsLayer(canvas, (ctx, frame, at) => drawn.push([frame, at]));
  const idle = { cards: [], flashes: [] }, flying = { cards: [{ card: "Brick" }], flashes: [] }, flashing = { cards: [], flashes: [{}] };
  // Nothing flew yet: nothing to clear
  layer.paint(v, idle);
  layer.paint(v, null);
  assert.equal(canvas.calls.length, 0);
  layer.paint(v, flying);
  assert.deepEqual([canvas.width, canvas.height], [780, 1688]);
  assert.deepEqual(canvas.calls, [["setTransform", 1, 0, 0, 1, 0, 0], ["clearRect", 0, 0, 780, 1688], ["setTransform", 1.95, 0, 0, 1.95, 0, 0]]);
  assert.deepEqual(drawn, [[flying, v]]);
  // A flash alone still draws
  canvas.calls.length = 0;
  layer.paint(v, flashing);
  assert.equal(canvas.calls.filter((c) => c[0] === "clearRect").length, 1);
  assert.equal(drawn.length, 2);
  // The last card landed: one clear, no drawing, then nothing
  canvas.calls.length = 0;
  layer.paint(v, idle);
  assert.deepEqual(canvas.calls, [["setTransform", 1, 0, 0, 1, 0, 0], ["clearRect", 0, 0, 780, 1688]]);
  assert.equal(drawn.length, 2);
  canvas.calls.length = 0;
  layer.paint(v, idle);
  assert.equal(canvas.calls.length, 0);
});

test("the cards' canvas follows the window's size without resizing it every frame", () => {
  const canvas = fakeCanvas(), v = view();
  const layer = createFlightsLayer(canvas, () => {});
  const flying = { cards: [{ card: "Ore" }], flashes: [] };
  layer.paint(v, flying);
  layer.paint(v, flying);
  // Setting a size clears and reallocates a canvas: only when it changes
  assert.equal(canvas.sized, 2);
  layer.paint({ ...v, display: [800, 1700] }, flying);
  assert.deepEqual([canvas.width, canvas.height], [800, 1700]);
  assert.equal(canvas.sized, 4);
  // A resize while nothing flies leaves an empty canvas of the new size
  layer.paint(v, { cards: [], flashes: [] });
  layer.paint({ ...v, display: [700, 1500] }, null);
  assert.deepEqual([canvas.width, canvas.height], [700, 1500]);
});

test("the frame counts of ?perf cover the last second: frames of each kind, their mean and worst time, the longest gap", () => {
  const stats = createFrameStats(1000);
  stats.tick(0);
  stats.record("main", 4, 0);
  stats.tick(16);
  stats.record("flights", 1, 16);
  stats.tick(33);
  stats.record("main", 6, 33);
  stats.tick(83);
  stats.record("flights", 3, 83);
  const s = stats.summary(100);
  assert.equal(s.main.count, 2);
  assert.equal(s.main.mean, 5);
  assert.equal(s.main.worst, 6);
  assert.equal(s.flights.count, 2);
  assert.equal(s.flights.mean, 2);
  assert.equal(s.ticks, 4);
  assert.equal(s.longestGap, 50);
  // A second later the old frames are gone, the last within the second stays
  stats.tick(1080);
  const later = stats.summary(1080);
  assert.equal(later.main.count, 0);
  assert.equal(later.main.mean, 0);
  assert.equal(later.flights.count, 1);
  assert.equal(later.ticks, 2);
  assert.equal(later.longestGap, 997);
  assert.equal(createFrameStats().summary(0).main.count, 0);
});

test("the live page reads the device's pixel ratio only through renderDpr", () => {
  const main = readFileSync(new URL("../src/main.js", import.meta.url), "utf8");
  const game = main.slice(main.indexOf("export function createGame"), main.indexOf("function connect("));
  assert.ok(game.length > 1000, "createGame found");
  assert.equal(/devicePixelRatio/.test(game), false, "createGame reads the ratio through deviceScale()");
  assert.match(main, /const deviceScale = \(\) => renderDpr\(window\.devicePixelRatio\)/);
  // The tap's slop is measured in the same pixels as the pointer
  const input = readFileSync(new URL("../src/input.js", import.meta.url), "utf8");
  assert.match(input, /slop: \(\) => renderDpr\(globalThis\.devicePixelRatio\)/);
});
