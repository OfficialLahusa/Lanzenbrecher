// The menu's settings (settings.js) as the client keeps its settings.json, Escape's way through the menu (input.js), and
// the dice's roll chart (hud.js) against the client's DrawRollChart.
import { test } from "node:test";
import assert from "node:assert/strict";
import { loadSettings, saveSettings, Defaults, SettingsKey } from "../src/settings.js";
import { UIState, key } from "../src/input.js";
import { expectedRolls, rollChartScale } from "../src/hud.js";

const memory = (entries = {}) => {
  const map = new Map(Object.entries(entries));
  return { getItem: (k) => (map.has(k) ? map.get(k) : null), setItem: (k, v) => map.set(k, String(v)), map };
};

test("settings come back as kept, broken or missing ones as the defaults", () => {
  assert.deepEqual(loadSettings(null), { ...Defaults });
  assert.deepEqual(loadSettings(memory()), { ...Defaults });
  assert.deepEqual(loadSettings(memory({ [SettingsKey]: "{not json" })), { ...Defaults });
  assert.deepEqual(loadSettings(memory({ [SettingsKey]: "null" })), { ...Defaults });
  // A partial entry keeps the rest at the defaults, a volume outside 0 to 100 % is clamped, wrong types ignored
  assert.deepEqual(loadSettings(memory({ [SettingsKey]: JSON.stringify({ sounds: false }) })), { sounds: false, volume: 1, flying: true, hideCode: false });
  assert.equal(loadSettings(memory({ [SettingsKey]: JSON.stringify({ volume: 1.7 }) })).volume, 1);
  assert.equal(loadSettings(memory({ [SettingsKey]: JSON.stringify({ volume: -2 }) })).volume, 0);
  assert.deepEqual(loadSettings(memory({ [SettingsKey]: JSON.stringify({ sounds: "no", flying: 0, volume: "loud" }) })), { ...Defaults });

  const store = memory();
  assert.ok(saveSettings(store, { sounds: false, volume: 0.35, flying: false, hideCode: true }));
  assert.deepEqual(loadSettings(store), { sounds: false, volume: 0.35, flying: false, hideCode: true });
  // A browser that refuses: nothing kept, nothing thrown
  assert.equal(saveSettings({ setItem: () => { throw new Error("full"); } }, Defaults), false);
});

const press = (k, extra = {}) => key({ legal: null }, { key: k, repeat: false, preventDefault() {}, ...extra });

test("Escape opens the menu when there is nothing to cancel, goes back a page in it, and the menu takes the keys", () => {
  Object.assign(UIState, { menu: null, buildMode: null, dialog: null });
  press("Escape");
  assert.equal(UIState.menu, "main");
  press("Escape");
  assert.equal(UIState.menu, null);
  UIState.menu = "settings";
  press("Escape");
  assert.equal(UIState.menu, "main");
  // A build mode is cancelled first, the menu stays shut
  Object.assign(UIState, { menu: null, buildMode: "road" });
  press("Escape");
  assert.equal(UIState.buildMode, null);
  assert.equal(UIState.menu, null);
  // The discard stays open and the menu shut: the rules ask for it
  UIState.dialog = "discard";
  press("Escape");
  assert.equal(UIState.dialog, "discard");
  assert.equal(UIState.menu, null);
  // In the menu other keys do nothing: 1 picks no build mode
  Object.assign(UIState, { dialog: null, menu: "main" });
  key({ legal: { placements: [{ kind: "road", setup: false }], trades: [] } }, { key: "1", repeat: false, preventDefault() {} });
  assert.equal(UIState.buildMode, null);
  UIState.menu = null;
});

test("the roll chart scales to the tallest bar or expected count, the 7 expected a sixth of the rolls", () => {
  close(expectedRolls(7, 36), 6);
  close(expectedRolls(2, 36), 1);
  close(expectedRolls(12, 72), 2);
  close(expectedRolls(6, 36), 5);
  assert.deepEqual(rollChartScale(new Array(11).fill(0)), { rolls: 0, scale: 1 });
  // 12 rolls: the 7 expected 2, but an 8 rolled 5 times is taller
  const counts = [0, 1, 0, 1, 2, 1, 5, 1, 1, 0, 0];
  assert.deepEqual(rollChartScale(counts), { rolls: 12, scale: 5 });
  // 36 rolls with no total above 4: the 7's expected 6
  assert.deepEqual(rollChartScale([1, 2, 3, 4, 4, 4, 4, 4, 4, 3, 3]), { rolls: 36, scale: 6 });
});

function close(a, b, eps = 1e-9) {
  assert.ok(Math.abs(a - b) < eps, `${a} != ${b}`);
}

test("Home centers the board, and the keys' page lists it with the phone's double tap", async () => {
  const { KeyRows, Heights } = await import("../src/menu.js");
  const keys = Object.fromEntries(KeyRows);
  assert.equal(keys["Home"], "Center the board");
  assert.equal(keys["Double tap"], "Center the board on a phone");
  // T opens the bank's trades, or without one the offer to the other players (openTrade)
  assert.equal(keys["T"], "Trade with the bank or the players");
  // The page grows with its rows, down to its Back button
  assert.equal(Heights.keys, 96 + KeyRows.length * 32 + 14 + 46 + 26);
  // The main page has room for the emblem over its title and its four items
  assert.equal(Heights.main, 140 + 64 + 4 * 56);
});
