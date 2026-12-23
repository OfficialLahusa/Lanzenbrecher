// The game's frame loop (createGame in main.js) on a fake page with a clock of its own: which moments draw a whole frame.
// While nothing moves, nothing is drawn, on the player's own turn too; what moves on its own (the ghosts' pulse, a thinking
// agent) is drawn about 60 times a second, and a player's countdown whenever its text changes. The server's messages draw
// nothing themselves, the next frame shows them all. Run with: npm test (in Web/)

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
const { UIState, beginFrame, hitArea, layoutSettled, enabledAreas } = await import("../src/input.js");
const { TextRender, gameIcons } = await import("../src/theme.js");
const { tinted } = await import("../src/atlas.js");
const { FlightSeconds, FlashSeconds } = await import("../src/effects.js");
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
  const moves = [], canvas = element(), game = createGame(canvas, (move) => moves.push(move));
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
  return { game, view, canvas, run, moves, drawn: () => count, press: (key) => listeners.keydown({ key, target: null, preventDefault() {} }) };
}

const others = (view) => {
  view.legal = null;
  view.seats.forEach((seat, i) => (seat.acting = i === 1));
};
const player = (name, more = {}) => ({ member: name, name, connected: true, goneFor: null, botPlays: false, ...more });
const playing = (more = {}) => ({ phase: "playing", code: "K3TSD", public: false, decisionTime: 30, graces: { turn: 20, game: 60 },
  seats: [null, player("Bo"), null, player("Ada")], watchers: [], ...more });

// The room's next view of the same position: the server sends a new object with every message
const again = (view, more = {}) => ({ ...structuredClone(view), ...more });

// First, before any other game here has tinted an icon
test("no icon a game shows is left to tint while it plays: gameIcons names them all", () => {
  for (const [sprite, tint] of gameIcons()) tinted(sprite, tint);
  // A sprite tinted while it plays makes a canvas of the atlas's cell, 512 pixels square
  const cells = () => made.filter((e) => e.width === 512 && e.height === 512).length;
  const before = cells();
  const phone = { innerWidth: 390, innerHeight: 844 }, desktop = { innerWidth: 1920, innerHeight: 1080 };
  for (const size of [desktop, phone]) {
    Object.assign(window, size);
    for (let seat = 0; seat < 4; seat++) {
      const { game, view, run } = start((v) => {
        v.actions.player = seat;
        v.hand.development = ["Knight", "RoadBuilding", "YearOfPlenty", "Monopoly", "VictoryPoint"].map((type, i) => ({ type, count: 2, new: type === "Knight" ? 0 : 1 + (i % 2) }));
        v.seats.forEach((s, i) => Object.assign(s, { largestArmy: i === seat, longestRoad: i === (seat + 1) % 4 }));
        v.board.buildings.forEach((b, i) => Object.assign(b, { owner: i % 4, type: (i >> 2) % 2 ? "City" : "Settlement" }));
      });
      run(0.1);
      for (const dialog of ["trade", "offer", "development", "plenty", "monopoly", "discard", "victim"]) {
        UIState.dialog = dialog;
        game.redraw();
        run(0.1);
      }
      UIState.dialog = null;
      const robber = again(view, { stateVersion: ++version });
      robber.legal.placements = robber.board.tiles.slice(0, 3).map((tile, index) => ({ kind: "robber", index, victim: null, setup: false, center: tile.center }));
      game.view(robber);
      run(0.1);
    }
  }
  Object.assign(window, desktop);
  assert.equal(cells(), before);
});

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
  assert.equal(run(0.5), 2);
  // The mouse over panels that stay the same needs no second one
  listeners.keydown({ key: "Shift", target: null, preventDefault() {} });
  assert.equal(run(0.5), 1);
});

test("a dialog that closes itself while it is drawn gets a frame without it", () => {
  const { game, run } = start();
  // Nothing to take with a Monopoly card: the dialog closes as it draws
  UIState.dialog = "monopoly";
  game.redraw();
  assert.equal(run(0.5), 2);
  assert.equal(UIState.dialog, null);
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

test("the messages of a move draw nothing themselves, and the next frame shows them all at once", () => {
  const room = playing({ decisionTime: 0 }), { game, view, run, drawn } = start(others, room);
  const before = drawn();
  // As the server sends a move: a view, the room and two more views within a few milliseconds
  game.view(again(view, { stateVersion: ++version }));
  game.setActive(true);
  game.room(structuredClone(room));
  game.setActive(true);
  game.view(again(view));
  game.setActive(true);
  game.redraw();
  assert.equal(drawn(), before);
  assert.equal(run(1 / 60), 1);
  assert.equal(run(1), 0);
});

test("a closed connection shows its reason at once, as no frame comes after it, and input after it draws too", () => {
  const { game, run, press, drawn } = start(others);
  let before = drawn();
  game.closed();
  assert.equal(drawn(), before + 1);
  run(0.5);
  before = drawn();
  press("Escape");
  assert.equal(UIState.menu, "main");
  assert.ok(drawn() > before);
  UIState.menu = null;
});

test("a game shown again after the lobby is drawn in the next frame, and nothing while it is hidden", () => {
  const { game, view, run } = start(others);
  game.setActive(false);
  game.view(again(view, { stateVersion: ++version }));
  assert.equal(run(0.5), 0);
  game.setActive(true);
  assert.equal(run(1 / 60), 1);
  run(0.5);
  // Hidden and shown again without anything new: the canvas is drawn anew all the same
  game.setActive(false);
  run(0.5);
  game.setActive(true);
  assert.ok(run(0.5) >= 1);
  // The room says with every message that the game runs, which alone draws nothing
  game.setActive(true);
  assert.equal(run(0.5), 0);
});

test("the room's first word that the game runs shows the canvas, which the start page keeps hidden", () => {
  frames = [];
  const canvas = element();
  canvas.hidden = true;
  const game = createGame(canvas, () => {});
  let count = 0;
  game.onFrame = () => count++;
  game.view(again(JSON.parse(fixture), { stateVersion: ++version }));
  game.setActive(true);
  assert.equal(canvas.hidden, false);
  frames.shift()(now += 1000 / 60);
  assert.equal(count, 1);
});

test("a view that brings the same board copies the kept layer, one with a new road paints it anew", () => {
  const { game, view, canvas, run } = start(others);
  // The layer is the picture copied whole onto the screen's corner
  let layer = null, painted = 0;
  canvas.getContext().drawImage = (picture, ...at) => {
    if (at.length === 2 && at[0] === 0 && at[1] === 0) layer = picture;
  };
  game.redraw();
  run(0.1);
  assert.ok(layer);
  layer.getContext().fillRect = () => painted++;
  game.view(again(view, { stateVersion: ++version }));
  run(0.1);
  assert.equal(painted, 0);
  const built = again(view, { stateVersion: ++version });
  built.board.roads = [...built.board.roads, { ...built.board.roads[0], owner: 2 }];
  game.view(built);
  run(0.1);
  assert.ok(painted > 0);
});

// A game whose cards' canvas counts what a frame draws on it
function flying() {
  const started = start((v) => (v.history = 10));
  const cards = made.findLast((e) => e.style.cssText?.includes("pointer-events:none") && e.style.cssText.includes("position:fixed;left:0;top:0;pointer"));
  let drawn = 0;
  Object.assign(cards.getContext(), { clearRect: () => (drawn = 0), fill: () => drawn++, drawImage: () => drawn++ });
  const fly = (index) => started.game.view(again(started.view, { history: index + 1, effects: [{ index, flights: [{ card: "Wool", from: { seat: 0 }, to: { seat: 1 } }] }] }));
  return { ...started, fly, onScreen: () => drawn > 0 };
}

test("a late frame doesn't cost a card its flight: it starts with its first frame and goes on where it was after a stall", () => {
  const { fly, run, onScreen } = flying();
  fly(10);
  // The page was busy when the card came: the flight takes its full time from the first frame on
  now += 700;
  run(FlightSeconds * 0.7);
  assert.ok(onScreen());
  // A stall in mid-flight moves it on by a short step at most
  now += 700;
  run(1 / 60);
  assert.ok(onScreen());
  run(FlightSeconds * 0.3 + FlashSeconds + 0.1);
  assert.equal(onScreen(), false);
});

test("cards of moves made while the page was hidden don't fly once it shows again", () => {
  const { fly, run, onScreen } = flying();
  // A hidden page gets no frames, the views come all the same
  fly(10);
  now += 5000;
  fly(11);
  run(2 / 60);
  assert.equal(onScreen(), false);
  // The next move's fly again
  fly(12);
  run(2 / 60);
  assert.ok(onScreen());
});

// A finger's tap on a point of the page: the press, the lift and the click the browser sends after them
function tap(canvas, x, y) {
  const event = { clientX: x, clientY: y, button: 0, pointerType: "touch", pointerId: 1, preventDefault() {} };
  for (const name of ["pointerdown", "pointerup", "click"]) canvas.listeners[name](event);
}

test("a tap on a spot sends its move with one frame drawn for it, and the next one shows what it changed", () => {
  const { view, canvas, run, press, moves, drawn } = start();
  press("3");
  run(0.1);
  const city = view.legal.placements.find((p) => p.kind === "city");
  const [x, y] = window.lanzenbrecher.screenOf(city.center);
  // The finger was elsewhere on the board before
  tap(canvas, x + 120, y + 40);
  run(0.5);
  assert.deepEqual(moves, []);
  const before = drawn();
  tap(canvas, x, y);
  assert.deepEqual(moves, [{ kind: "city", index: city.index }]);
  assert.equal(drawn(), before + 1);
  assert.ok(run(1 / 60) === 1);
});

test("input right after a message goes by the new view, not by the one still on the screen", () => {
  const { game, view, canvas, run, press, moves } = start();
  press("3");
  run(0.1);
  const city = view.legal.placements.find((p) => p.kind === "city");
  const [x, y] = window.lanzenbrecher.screenOf(city.center);
  // The turn passed on, and no frame has shown it yet
  const passed = again(view, { stateVersion: ++version });
  others(passed);
  game.view(passed);
  tap(canvas, x, y);
  assert.deepEqual(moves, []);
});

test("a click where the mouse rests goes by the new view too", () => {
  const { game, view, canvas, run, press, moves } = start();
  press("3");
  const city = view.legal.placements.find((p) => p.kind === "city");
  run(0.1);
  const [clientX, clientY] = window.lanzenbrecher.screenOf(city.center);
  canvas.listeners.mousemove({ clientX, clientY });
  run(0.1);
  assert.equal(UIState.hovered?.index, city.index);
  const passed = again(view, { stateVersion: ++version });
  others(passed);
  game.view(passed);
  canvas.listeners.click({ clientX, clientY, button: 0, pointerType: "mouse", preventDefault() {} });
  assert.deepEqual(moves, []);
});

test("a finger's tap where the mouse rests beside a spot catches the spot from as far as a finger does", (t) => {
  // A window whose spots are smaller than a finger, in the client's layout
  t.after(() => Object.assign(window, { innerWidth: 1920, innerHeight: 1080 }));
  Object.assign(window, { innerWidth: 1200, innerHeight: 675 });
  const { view, canvas, run, press, moves } = start();
  press("3");
  const city = view.legal.placements.find((p) => p.kind === "city");
  run(0.1);
  const [x, y] = window.lanzenbrecher.screenOf(city.center);
  // The mouse at work, not the finger of a test before
  canvas.listeners.pointerdown({ clientX: x, clientY: y, button: 0, pointerType: "mouse", pointerId: 1 });
  // The nearest place beside it that the mouse doesn't catch it from
  let beside = x;
  do canvas.listeners.mousemove({ clientX: ++beside, clientY: y });
  while (UIState.hovered && beside < x + 100);
  assert.equal(UIState.hovered, null);
  canvas.listeners.click({ clientX: beside, clientY: y, button: 0, pointerType: "mouse", preventDefault() {} });
  assert.deepEqual(moves, []);
  run(0.1);
  tap(canvas, beside, y);
  assert.deepEqual(moves, [{ kind: "city", index: city.index }]);
});

test("a key right after a message goes by the new view", () => {
  const { game, view, run, press } = start(others);
  press("3");
  assert.equal(UIState.buildMode, null);
  // The turn came to the player, and no frame has shown it yet
  game.view({ ...JSON.parse(fixture), stateVersion: ++version });
  press("3");
  assert.equal(UIState.buildMode, "city");
});

test("a click on a button shows what it did in the next frame, also where nothing moves", () => {
  start();
  // Each button of the idle turn's screen in a game of its own, the mouse resting on it before the click
  let changed = 0;
  for (const { x: clientX, y: clientY } of enabledAreas()) {
    const { canvas, run, moves } = start();
    canvas.listeners.mousemove({ clientX, clientY });
    run(0.5);
    assert.equal(run(0.5), 0);
    canvas.listeners.click({ clientX, clientY, button: 0, pointerType: "mouse", preventDefault() {} });
    if (UIState.dialog || UIState.menu) changed++;
    assert.ok(run(1 / 60) >= 1, `${clientX}, ${clientY}: ${JSON.stringify(moves)}`);
    UIState.dialog = UIState.menu = UIState.buildMode = null;
  }
  assert.ok(changed > 0);
});

test("a dialog's new texts are made over several frames on a slow phone, a few in each", (t) => {
  const { run, press } = start();
  t.after(() => (TextRender.supersample = 1));
  TextRender.supersample = 4;
  // Every canvas takes 3 ms, so a frame's 4 ms are over after the second new text
  let canvases = 0;
  t.mock.method(document, "createElement", () => (canvases++, (now += 3), element()));
  press("t");
  const each = [];
  for (let i = 0; i < 60; i++) {
    canvases = 0;
    run(1 / 60);
    each.push(canvases);
  }
  // The first also makes the two canvases texts are measured and drawn on
  assert.ok(each[0] > 0 && Math.max(...each) <= 4, each.join(" "));
  assert.equal(each.at(-1), 0);
});
