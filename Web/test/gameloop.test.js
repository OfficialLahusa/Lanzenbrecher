// The game's frame loop (createGame in main.js) on a fake page with a clock of its own: which moments draw a whole frame.
// While nothing moves, nothing is drawn, on the player's own turn too; what moves on its own (the ghosts' pulse, a thinking
// agent) is drawn about 60 times a second, and a player's countdown whenever its text changes. Run with: npm test (in Web/)

import { test } from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";

// The page: a clock, the animation frames asked for, the listeners, and canvases that take every call and note the texts
let now = 1000, frames = [], texts = [];
const listeners = {};
const context = () => {
  const own = {
    measureText: (text) => ({ width: 7 * text.length }),
    fillText: (text) => texts.push(text),
    getImageData: () => ({ data: new Uint8ClampedArray(4) }),
    getTransform: () => ({ a: 1, b: 0, c: 0, d: 1, e: 0, f: 0 }),
    createLinearGradient: () => ({ addColorStop() {} }),
    createRadialGradient: () => ({ addColorStop() {} }),
  };
  return new Proxy(own, { get: (target, name) => (name in target ? target[name] : () => {}), set: (target, name, value) => ((target[name] = value), true) });
};
const made = [];
const element = () => {
  const ctx = context();
  const self = {
    style: {}, dataset: {}, width: 0, height: 0, listeners: {},
    getContext: () => ctx, after() {}, appendChild() {}, setAttribute() {},
    addEventListener(name, fn) { this.listeners[name] = fn; },
    getBoundingClientRect: () => ({ left: 0, top: 0 }),
  };
  made.push(self);
  return self;
};
class Element {}
Object.assign(globalThis, {
  Element, HTMLCanvasElement: class {},
  document: { createElement: element, getElementById: () => null, body: Object.assign(element(), {}), fonts: { add() {} } },
  window: { innerWidth: 1920, innerHeight: 1080, devicePixelRatio: 1, addEventListener: (name, fn) => (listeners[name] = fn), localStorage: null },
  location: { hash: "", search: "", hostname: "localhost", pathname: "/", protocol: "http:", host: "localhost" },
  sessionStorage: { getItem: () => null, setItem() {} },
  requestAnimationFrame: (fn) => frames.push(fn),
  getComputedStyle: () => ({ getPropertyValue: () => "0px" }),
  // The page's own start waits for its fonts for good, so only the games made here run
  FontFace: class { load() { return new Promise(() => {}); } },
  Image: class { decode() { return new Promise(() => {}); } },
});
performance.now = () => now;

const { createGame } = await import("../src/main.js");
const { UIState, beginFrame, hitArea, layoutSettled } = await import("../src/input.js");
const { TextRender } = await import("../src/theme.js");
// Texts drawn plainly, so each frame's reach fillText (their bitmaps are drawn once and kept)
TextRender.supersample = 1;
const fixture = readFileSync(new URL("./fixtures/turn-view.json", import.meta.url), "utf8");

// A game with a view on the screen and its whole frames counted; the view's seat 3 is on turn with two cities to build
let version = 1000;
function start(change = () => {}, room = null) {
  frames = [];
  texts = [];
  UIState.mouse = { x: -1, y: -1 };
  const view = { ...JSON.parse(fixture), stateVersion: ++version };
  change(view);
  const canvas = element(), game = createGame(canvas, () => {});
  let count = 0;
  game.onFrame = () => count++;
  if (room) game.room(room);
  game.view(view);
  const run = (seconds, rate = 60) => {
    const before = count;
    for (let i = 0; i < Math.round(seconds * rate); i++) {
      now += 1000 / rate;
      const due = frames;
      frames = [];
      for (const frame of due) frame(now);
    }
    return count - before;
  };
  // The roll's flash, the first texts and the panels' first hover settle
  run(1.5);
  return { game, view, canvas, run, press: (key) => listeners.keydown({ key, target: null, preventDefault() {} }) };
}

const others = (view) => {
  view.legal = null;
  view.seats.forEach((seat, i) => (seat.acting = i === 1));
};
const player = (name, more = {}) => ({ member: name, name, connected: true, goneFor: null, botPlays: false, ...more });
const playing = (more = {}) => ({ phase: "playing", code: "K3TSD", public: false, decisionTime: 30, graces: { turn: 20, game: 60 },
  seats: [null, player("Bo"), null, player("Ada")], watchers: [], ...more });

test("on the player's own turn nothing is drawn while nothing moves", () => {
  const { run } = start();
  assert.equal(run(3), 0);
  // On a fast screen neither
  assert.equal(run(3, 144), 0);
});

test("the spots to click pulse about 60 times a second, only while the board shows them", () => {
  const { run, press } = start();
  press("3");
  assert.equal(UIState.buildMode, "city");
  const pulsing = run(1);
  assert.ok(pulsing >= 58 && pulsing <= 61, `${pulsing} frames in a second`);
  const fast = run(1, 144);
  assert.ok(fast > 50 && fast <= 75, `${fast} frames in a second at 144 Hz`);
  // A dialog over the board hides them
  press("t");
  assert.equal(UIState.dialog, "trade");
  run(0.1);
  assert.equal(run(2), 0);
  // Without a build mode there are none
  press("Escape");
  press("Escape");
  UIState.menu = null;
  assert.deepEqual([UIState.dialog, UIState.buildMode], [null, null]);
  run(0.1);
  assert.equal(run(2), 0);
});

test("the setup's and the robber's spots pulse without a build mode, and not under an open offer", () => {
  const robber = start((view) => (view.legal.placements = [{ kind: "robber", index: 5, victim: null, setup: false, center: [600, 500] }]));
  assert.ok(robber.run(1) >= 58);
  const offer = start((view) => {
    view.legal.placements = [{ kind: "settlement", index: 5, setup: true, center: [600, 500] }];
    view.pendingTrade = { offerer: 1, next: 3, give: { Wool: 1 }, get: { Ore: 1 }, responses: ["NotAsked", "NotAsked", "NotAsked", "Waiting"] };
  });
  assert.equal(offer.run(2), 0);
});

test("a thinking agent's clock is drawn about 60 times a second, and nothing once it stopped", () => {
  const { game, view, run } = start((v) => {
    others(v);
    v.banner.thinking = true;
  });
  assert.ok(run(1) >= 58);
  view.banner = { ...view.banner, thinking: false };
  game.view({ ...view });
  run(0.1);
  assert.equal(run(2), 0);
});

test("the roll's flash ends in a frame drawn after its end, however slow the screen", () => {
  // Ten frames a second: the last frame of the flash itself came up to a tenth of a second early
  const { game, view, run } = start();
  const ages = [];
  game.onFrame = (drawn) => ages.push(drawn.board.rollAge);
  game.view({ ...view, stateVersion: ++version, board: { ...view.board, rolled: [[1, 1]] } });
  run(3, 10);
  assert.ok(ages.length > 5, `${ages.length} frames`);
  assert.ok(ages.at(-1) >= 0.9, `the last frame at ${ages.at(-1)} s`);
  assert.ok(ages.filter((age) => age >= 0.9).length <= 2);
});

const countdowns = () => [...new Set(texts.filter((text) => /^(Time to decide|Out of time|Left,)/.test(text)))];

test("another player's time to decide counts down second by second with nothing else moving", () => {
  const { run } = start(others, playing());
  // 1.5 of the 30 seconds went by while the page settled
  assert.equal(countdowns().at(-1), "Time to decide 0:29");
  texts = [];
  assert.equal(run(5), 5);
  assert.deepEqual(countdowns(), ["Time to decide 0:28", "Time to decide 0:27", "Time to decide 0:26", "Time to decide 0:25", "Time to decide 0:24"]);
  // Out of time it says so once and rests
  run(25);
  assert.equal(countdowns().at(-1), "Out of time, a bot finishes the turn");
  assert.equal(run(5), 0);
});

test("the player's own time counts down on an idle turn too, and nothing counts without a limit", () => {
  const own = start(() => {}, playing());
  assert.equal(own.run(5), 5);
  assert.equal(start(() => {}, playing({ decisionTime: 0 })).run(5), 0);
  assert.equal(start(others, playing({ decisionTime: 0 })).run(5), 0);
});

test("a room whose game isn't running counts nothing down", () => {
  const { run } = start(others, playing({ phase: "lobby" }));
  assert.equal(run(5), 0);
  assert.deepEqual(countdowns(), []);
});

test("the countdown follows its text, not the clock's seconds: drawn within a frame of each change", () => {
  now += 370;
  const { game, run } = start(others, playing());
  const begun = now - 1500, at = [];
  game.onFrame = () => at.push((now - begun) / 1000);
  run(4);
  assert.equal(at.length, 4);
  for (const [i, t] of at.entries()) assert.ok(t >= i + 2 - 1e-6 && t < i + 2 + 0.05, `change ${i} drawn at ${t}`);
});

test("a player who left counts down to the bot, and once the bot plays nothing is drawn for them", () => {
  const left = start(others, playing({ decisionTime: 0, seats: [null, null, null, player("Ada", { connected: false, goneFor: 5 })] }));
  assert.equal(left.run(5), 5);
  assert.equal(start(others, playing({ decisionTime: 0, seats: [null, null, null, player("Ada", { connected: false, goneFor: 90, botPlays: true })] })).run(5), 0);
});

test("panels that changed get a second frame for the hover, which goes by the frame before, then nothing", () => {
  const { run, press } = start();
  press("t");
  assert.equal(UIState.dialog, "trade");
  assert.equal(run(0.5), 1);
  // The mouse over panels that stay the same needs no second one
  listeners.keydown({ key: "Shift", target: null, preventDefault() {} });
  assert.equal(run(0.5), 0);
});

test("a dialog that closes itself while it is drawn gets a frame without it", () => {
  const { game, run } = start();
  // Nothing to take with a Monopoly card: the dialog closes as it draws
  UIState.dialog = "monopoly";
  game.redraw();
  assert.equal(UIState.dialog, null);
  assert.equal(run(0.5), 1);
});

test("cards in flight on an idle turn redraw only their own canvas, which is empty after the last one landed", () => {
  const { game, view, run } = start((v) => (v.history = 10));
  // The game's cards' canvas is the one laid over the page, which takes no clicks
  const cards = made.findLast((e) => e.style.cssText?.includes("pointer-events:none") && e.style.cssText.includes("position:fixed;left:0;top:0;pointer"));
  let cleared = 0, drawn = 0;
  Object.assign(cards.getContext(), { clearRect: () => (cleared++, (drawn = 0)), fill: () => drawn++, drawImage: () => drawn++ });
  game.view({ ...view, history: 11, effects: [{ index: 10, flights: [{ card: "Wool", from: { seat: 0 }, to: { seat: 1 } }] }] });
  assert.ok(run(0.3) <= 1, "whole frames while a card flies");
  assert.ok(cleared >= 15 && drawn > 0, `${cleared} frames of the cards, ${drawn} calls in the last`);
  run(3);
  assert.equal(drawn, 0);
  const after = cleared;
  assert.equal(run(1), 0);
  assert.equal(cleared, after);
});

test("a frame's panels are settled only where the frame before had the same ones, of the same size at the same scale", () => {
  const draw = (...panels) => {
    beginFrame();
    for (const [x, y, w, h, scale] of panels) hitArea({ x, y }, { x: w, y: h }, () => {}, scale ?? 1);
    return layoutSettled();
  };
  const a = [10, 20, 100, 40], b = [200, 20, 100, 40];
  draw(a, b);
  assert.equal(draw(a, b), true);
  // As many panels, but the last one moved, grew or came at another scale
  for (const other of [[201, 20, 100, 40], [200, 21, 100, 40], [200, 20, 101, 40], [200, 20, 100, 41], [200, 20, 100, 40, 1.25]]) {
    assert.equal(draw(a, other), false, `${other}`);
    assert.equal(draw(a, other), true);
    draw(a, b);
    draw(a, b);
  }
  // One more, one fewer
  assert.equal(draw(a, b, b), false);
  assert.equal(draw(a, b), false);
  assert.equal(draw(a, b), true);
});
