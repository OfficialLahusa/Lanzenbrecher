// The moves' effects on the page (effects.js) against the C# client's Particles.cs, BoardOverlay's placement rings and
// GameScreen.CardPosition: the curves, which effects a view plays, where the ends lie, and the flights' lives.
import { test } from "node:test";
import assert from "node:assert/strict";
import {
  bezier, flight, placementRing, newEffects, cardPosition, endpoint, createEffects, flyingColor, FlightSeconds, FlashSeconds,
  PlacementSeconds,
} from "../src/effects.js";
import { Palette, cardColor } from "../src/theme.js";

const close = (a, b, eps = 1e-9) => assert.ok(Math.abs(a - b) < eps, `${a} != ${b}`);
const near = (p, q, eps = 1e-9) => {
  close(p.x, q.x, eps);
  close(p.y, q.y, eps);
};

test("the arc starts and ends at the ends and rises by 0.35 of the distance at its control point", () => {
  const from = { x: 0, y: 100 }, to = { x: 200, y: 100 };
  near(bezier(from, to, 0), from);
  near(bezier(from, to, 1), to);
  // Halfway: a quarter of each end and half the control point, 70 above the line
  near(bezier(from, to, 0.5), { x: 100, y: 100 - 0.5 * 0.35 * 200 });
  // Not symmetric in x and y: a vertical flight bows upward too, not sideways
  near(bezier({ x: 0, y: 0 }, { x: 0, y: 100 }, 0.5), { x: 0, y: 50 - 17.5 });
});

test("a card grows to 1.25 at 45 % of its flight, shrinks to 0.6 and fades over the last 12 %", () => {
  assert.deepEqual(flight(0), { eased: 0, opacity: 1, scale: 0.5 });
  close(flight(0.45).scale, 1.25);
  // On the way up a sine that peaks at 45 %: a third of the way there, and just before the peak
  close(flight(0.3).scale, 0.5 + 0.75 * Math.sin(Math.PI / 3));
  close(flight(0.45 - 1e-12).scale, 1.25, 1e-9);
  close(flight(1).scale, 0.6);
  close(flight(0.5).eased, 0.5);
  close(flight(0.87).opacity, 1);
  close(flight(0.94).opacity, 0.5);
  close(flight(1).opacity, 0);
  // Eased: slow at both ends
  assert.ok(flight(0.1).eased < 0.1 && flight(0.9).eased > 0.9);
});

test("the placement's ring spreads from a fifth of a side (a tile: half) to 2.4 times that and thins out", () => {
  assert.deepEqual(placementRing(0, 100, false), { radius: 20, width: 6, alpha: 0.9 });
  const end = placementRing(1, 100, false);
  close(end.radius, 48);
  close(end.width, 1);
  close(end.alpha, 0);
  close(placementRing(0, 100, true).radius, 50);
  close(placementRing(0.5, 100, false).radius, 20 * (1 + 1.4 * 0.75));
});

test("a view plays the effects of the moves after the last seen history, none at first, none after an undo", () => {
  const effects = Array.from({ length: 8 }, (_, i) => ({ index: 4 + i }));
  assert.deepEqual(newEffects(null, { history: 12, effects }), { play: [], clear: false });
  assert.deepEqual(newEffects(10, { history: 12, effects }).play.map((e) => e.index), [10, 11]);
  assert.deepEqual(newEffects(12, { history: 12, effects }).play, []);
  // More moves than the view carries: the ones it has
  assert.deepEqual(newEffects(1, { history: 12, effects }).play.map((e) => e.index), [4, 5, 6, 7, 8, 9, 10, 11]);
  // An undo or a new game: nothing to play, and what still flies ends
  assert.deepEqual(newEffects(12, { history: 11, effects }), { play: [], clear: true });
  assert.deepEqual(newEffects(5, { history: 0, effects: [] }), { play: [], clear: true });
});

const anchors = {
  viewer: 2,
  seats: [{ x: 1, y: 1 }, { x: 2, y: 2 }, { x: 3, y: 3 }, { x: 4, y: 4 }],
  hand: { x: 50, y: 50 },
  stacks: { Wool: { x: 60, y: 60 } },
  devStacks: { Knight: { x: 70, y: 70 } },
  bank: { Ore: { x: 80, y: 80 } },
  bankDev: { x: 90, y: 90 },
};

test("a card flies to its stack in the viewer's own hand and to the seat panel of anyone else", () => {
  assert.deepEqual(cardPosition(2, "Wool", anchors), { x: 60, y: 60 });
  assert.deepEqual(cardPosition(2, "dev:Knight", anchors), { x: 70, y: 70 });
  // No stack of the card yet, or a card the viewer can't see: the hand's anchor
  assert.deepEqual(cardPosition(2, "Ore", anchors), { x: 50, y: 50 });
  assert.deepEqual(cardPosition(2, "dev:Monopoly", anchors), { x: 50, y: 50 });
  assert.deepEqual(cardPosition(2, "hidden", anchors), { x: 50, y: 50 });
  // Other seats, also with the same card
  assert.deepEqual(cardPosition(0, "Wool", anchors), { x: 1, y: 1 });
  assert.deepEqual(cardPosition(3, "dev:Knight", anchors), { x: 4, y: 4 });
  // A spectator has no hand: every seat's panel
  assert.deepEqual(cardPosition(2, "Wool", { ...anchors, viewer: null }), { x: 3, y: 3 });
  assert.equal(cardPosition(1, "Wool", { ...anchors, seats: [] }), null);
});

test("the ends of a flight: a seat, the bank's slot of its card or the deck, a point of the board", () => {
  const toHUD = ([x, y]) => ({ x: x / 2, y: y / 2 });
  assert.deepEqual(endpoint({ at: [10, 20] }, "Wool", toHUD, anchors), { x: 5, y: 10 });
  assert.deepEqual(endpoint({ seat: 0 }, "Wool", toHUD, anchors), { x: 1, y: 1 });
  assert.deepEqual(endpoint({ seat: 2 }, "Wool", toHUD, anchors), { x: 60, y: 60 });
  assert.deepEqual(endpoint({ bank: "Ore" }, "Ore", toHUD, anchors), { x: 80, y: 80 });
  assert.deepEqual(endpoint({ bank: "dev" }, "dev:Knight", toHUD, anchors), { x: 90, y: 90 });
  // A slot the HUD didn't draw: the deck's
  assert.deepEqual(endpoint({ bank: "Grain" }, "Grain", toHUD, anchors), { x: 90, y: 90 });
  // Seat 0 is a seat, not a missing one
  assert.deepEqual(endpoint({ seat: 0 }, "hidden", toHUD, { ...anchors, viewer: 0 }), { x: 50, y: 50 });
});

test("the streak and flash colors are the card's", () => {
  assert.deepEqual(flyingColor("Brick"), cardColor("Brick"));
  assert.deepEqual(flyingColor("dev:Monopoly"), Palette.DevelopmentPurple);
  assert.deepEqual(flyingColor("hiddenDev"), Palette.DevelopmentPurple);
  assert.deepEqual(flyingColor("hidden"), { r: 201, g: 214, b: 245, a: 255 });
});

// The effects with ends at fixed points: seat n at (100 n, 0), the bank's slots at (0, 500)
const place = (end) => (end.seat != null ? { x: 100 * end.seat, y: 0 } : end.at ? { x: end.at[0], y: end.at[1] } : { x: 0, y: 500 });

test("cards start after their delays, fly for 1.1 s and leave a flash at their target for 0.35 s", () => {
  const fx = createEffects();
  fx.play({ flights: [{ card: "Wool", from: { seat: 0 }, to: { seat: 2 }, delay: 0 }, { card: "Ore", from: { seat: 1 }, to: { bank: "Ore" }, delay: 0.5 }], ring: null });
  assert.ok(fx.busy);
  fx.update(0.1, place);
  let frame = fx.frame(place);
  assert.deepEqual(frame.cards.map((c) => c.card), ["Wool"]);
  // The first at a share 0.1/1.1 of its flight, on the arc between its ends, at its size
  const u = 0.1 / FlightSeconds, f = flight(u);
  const center = bezier({ x: 0, y: 0 }, { x: 200, y: 0 }, f.eased);
  near(frame.cards[0].min, { x: center.x - 12 * f.scale, y: center.y - 16 * f.scale }, 1e-9);
  near(frame.cards[0].size, { x: 24 * f.scale, y: 32 * f.scale }, 1e-9);
  assert.equal(frame.cards[0].streak.length, 12);
  // The streak ends at the card and fades behind it
  near(frame.cards[0].streak[0].to, center, 1e-9);
  assert.ok(frame.cards[0].streak[0].alpha > frame.cards[0].streak[11].alpha);
  close(frame.cards[0].streak[0].width, 8);

  fx.update(0.5, place);
  frame = fx.frame(place);
  assert.deepEqual(frame.cards.map((c) => c.card), ["Wool", "Ore"]);
  // Mid-flight the streak covers the last 0.12 of the arc behind the card, its end at the card
  const g = flight(0.6 / FlightSeconds);
  near(frame.cards[0].streak[11].from, bezier({ x: 0, y: 0 }, { x: 200, y: 0 }, g.eased - 0.12), 1e-9);
  near(frame.cards[0].streak[0].to, bezier({ x: 0, y: 0 }, { x: 200, y: 0 }, g.eased), 1e-9);
  // 1.1 s in, the first arrived: a flash at seat 2 in its color
  fx.update(0.5, place);
  frame = fx.frame(place);
  assert.deepEqual(frame.cards.map((c) => c.card), ["Ore"]);
  assert.equal(frame.flashes.length, 1);
  assert.deepEqual(frame.flashes[0].at, { x: 200, y: 0 });
  assert.equal(frame.flashes[0].card, "Wool");
  close(frame.flashes[0].radius, 8);
  close(frame.flashes[0].alpha, 0.9);
  fx.update(FlashSeconds / 2, place);
  close(fx.frame(place).flashes[0].radius, 8 + 13);
  // The second arrives 0.5 s after the first, the first flash is gone by then
  fx.update(0.5 + 1e-6 - FlashSeconds / 2, place);
  frame = fx.frame(place);
  assert.deepEqual(frame.cards, []);
  assert.deepEqual(frame.flashes.map((f) => [f.card, f.at]), [["Ore", { x: 0, y: 500 }]]);
  fx.update(FlashSeconds, place);
  assert.ok(!fx.busy);
});

test("a ring lasts 1.2 s in the board's units, white (no seat) for the robber's tile", () => {
  const fx = createEffects();
  fx.play({ flights: [], ring: { at: [10, 20], seat: 3 } });
  fx.play({ flights: [], ring: { at: [30, 40], seat: null } });
  assert.deepEqual(fx.rings(100).map((r) => [r.at, r.seat, r.radius]), [[[10, 20], 3, 20], [[30, 40], null, 50]]);
  fx.update(PlacementSeconds / 2, place);
  close(fx.rings(100)[0].radius, placementRing(0.5, 100, false).radius);
  // Longer than a card's flight
  fx.update(PlacementSeconds / 2 - 0.05, place);
  assert.equal(fx.rings(100).length, 2);
  fx.update(0.05, place);
  assert.deepEqual(fx.rings(100), []);
  assert.ok(!fx.busy);
});

test("without flying cards a move still rings, an undo ends everything, and an end not laid out skips the card", () => {
  const fx = createEffects();
  fx.flying = false;
  fx.play({ flights: [{ card: "Wool", from: { seat: 0 }, to: { seat: 1 }, delay: 0 }], ring: { at: [0, 0], seat: 1 } });
  assert.deepEqual(fx.frame(place).cards, []);
  assert.equal(fx.rings(100).length, 1);
  fx.clear();
  assert.ok(!fx.busy);

  fx.flying = true;
  fx.play({ flights: [{ card: "Wool", from: { seat: 0 }, to: { seat: 1 }, delay: 0 }], ring: null });
  fx.update(0.2, place);
  const missing = (end) => (end.seat === 1 ? null : place(end));
  assert.deepEqual(fx.frame(missing).cards, []);
  // It still arrives on time, without a flash where nothing is
  fx.update(1, missing);
  assert.deepEqual(fx.frame(missing), { cards: [], flashes: [] });
  assert.ok(!fx.busy);
});

test("cards and their flashes keep the cards' canvas busy, rings the board's, each on its own", () => {
  const fx = createEffects();
  assert.deepEqual([fx.flightsBusy, fx.ringsBusy, fx.busy], [false, false, false]);
  fx.play({ flights: [{ card: "Grain", from: { seat: 0 }, to: { seat: 1 }, delay: 0.2 }], ring: null });
  // A card still waiting for its delay counts
  assert.deepEqual([fx.flightsBusy, fx.ringsBusy, fx.busy], [true, false, true]);
  fx.update(0.2 + FlightSeconds, place);
  // Landed: its flash keeps the canvas busy until it faded
  assert.equal(fx.frame(place).cards.length, 0);
  assert.equal(fx.frame(place).flashes.length, 1);
  assert.equal(fx.flightsBusy, true);
  fx.update(FlashSeconds, place);
  assert.equal(fx.flightsBusy, false);
  fx.play({ flights: [], ring: { at: [0, 0], seat: 2 } });
  assert.deepEqual([fx.flightsBusy, fx.ringsBusy, fx.busy], [false, true, true]);
  fx.update(PlacementSeconds, place);
  assert.deepEqual([fx.flightsBusy, fx.ringsBusy, fx.busy], [false, false, false]);
  // Without flying cards only the ring is there
  fx.flying = false;
  fx.play({ flights: [{ card: "Ore", from: { seat: 0 }, to: { seat: 1 }, delay: 0 }], ring: { at: [0, 0], seat: 0 } });
  assert.deepEqual([fx.flightsBusy, fx.ringsBusy], [false, true]);
});

test("a sound plays at its share of the volume and doesn't start again while it plays", async () => {
  const { createSounds, Volumes } = await import("../src/sounds.js");
  const made = [];
  class FakeAudio {
    constructor(src) {
      this.src = src;
      this.paused = true;
      this.ended = false;
      this.plays = 0;
      made.push(this);
    }
    play() {
      this.paused = false;
      this.plays++;
      return Promise.resolve();
    }
  }
  const sounds = createSounds("/.proxy/sounds", FakeAudio);
  assert.deepEqual(made.map((a) => a.src), ["/.proxy/sounds/dice.wav", "/.proxy/sounds/place.wav"]);
  const [dice, placing] = made;
  sounds.volume = 0.5;
  assert.ok(sounds.play("dice"));
  close(dice.volume, Volumes.dice * 0.5);
  // Still rolling: not again; the placing meanwhile plays
  assert.ok(!sounds.play("dice"));
  assert.ok(sounds.play("place"));
  close(placing.volume, 0.4 * 0.5);
  assert.equal(dice.plays, 1);
  // Ended: again, from the start
  dice.ended = true;
  dice.currentTime = 0.7;
  assert.ok(sounds.play("dice"));
  assert.equal(dice.plays, 2);
  assert.equal(dice.currentTime, 0);
  // Off in the settings, or a move without a sound
  sounds.enabled = false;
  placing.paused = true;
  assert.ok(!sounds.play("place"));
  sounds.enabled = true;
  assert.ok(!sounds.play(null));
  assert.ok(!sounds.play("unknown"));
});

test("the page plays the C# client's own sound files, byte for byte, and no others", async () => {
  const { Volumes } = await import("../src/sounds.js");
  const { readFileSync, readdirSync } = await import("node:fs");
  const here = (path) => new URL(path, import.meta.url);
  // Each sound of the page and the client's file it is (Client/Sounds.cs)
  const client = { dice: "dice_rolling.wav", place: "place.wav" };
  assert.deepEqual(Object.keys(Volumes).sort(), Object.keys(client).sort());
  for (const [name, file] of Object.entries(client)) {
    const page = readFileSync(here(`../sounds/${name}.wav`));
    assert.ok(page.equals(readFileSync(here(`../../Client/res/${file}`))), `${name}.wav is not the client's ${file}`);
  }
  assert.deepEqual(readdirSync(here("../sounds/")).sort(), ["dice.wav", "place.wav"]);
});

test("a point of the board lands in HUD units where the map view puts it", async () => {
  const { boardToHUD } = await import("../src/effects.js");
  // A map view of 1000 x 500 board units around (500, 250) on 2000 x 1000 device pixels at UI scale 2: one board unit is
  // two pixels, one HUD unit
  const view = { display: [2000, 1000], mapView: { center: [500, 250], size: [1000, 500] }, uiScale: 2 };
  near(boardToHUD(view, [500, 250]), { x: 500, y: 250 });
  near(boardToHUD(view, [0, 0]), { x: 0, y: 0 });
  // Zoomed in twice around another center, a different scale per axis
  const zoomed = { display: [1600, 900], mapView: { center: [100, 200], size: [400, 300] }, uiScale: 1.25 };
  near(boardToHUD(zoomed, [150, 175]), { x: ((50 + 200) / 400) * 1600 / 1.25, y: ((175 - 50) / 300) * 900 / 1.25 });
});
