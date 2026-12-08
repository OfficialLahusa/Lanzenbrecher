// The HUD's tooltip texts (hud.js) as the C# client words them: cards in words, a hand's and a seat's development cards,
// and what a click on a board spot does and costs.
import { test } from "node:test";
import assert from "node:assert/strict";
import { cardsText, resourceCardsText, developmentCardsText, ghostTip } from "../src/hud.js";

test("cards in words, one or many", () => {
  assert.equal(cardsText(1, "resource card"), "1 resource card");
  assert.equal(cardsText(9, "resource card"), "9 resource cards");
  assert.equal(cardsText(0, "development card"), "0 development cards");
});

test("a hand's known cards by type in the bank's order, lower case, empty types left out", () => {
  assert.equal(resourceCardsText({ Lumber: 7, Brick: 6, Wool: 0, Grain: 0, Ore: 1, Unknown: 2 }), "7 lumber, 6 brick, 1 ore");
  assert.equal(resourceCardsText({ Lumber: 0, Brick: 0, Wool: 1, Grain: 0, Ore: 0 }), "1 wool");
});

test("a seat's development cards by type, with the ones bought this turn after them", () => {
  assert.equal(developmentCardsText([{ type: "Knight", count: 2, new: 0 }, { type: "YearOfPlenty", count: 1, new: 0 }]), "2 knight cards, 1 year of plenty card");
  assert.equal(developmentCardsText([{ type: "Knight", count: 1, new: 0 }, { type: "VictoryPoint", count: 2, new: 1 }]),
    "1 knight card, 2 victory point cards (bought this turn: 1 victory point card)");
  assert.equal(developmentCardsText([{ type: "RoadBuilding", count: 1, new: 1 }]), "1 road building card (bought this turn: 1 road building card)");
});

test("a spot's tooltip: what a click does, what it costs, whom the robber could rob", () => {
  const legal = { freeRoads: 0 };
  assert.deepEqual(ghostTip([{ kind: "road", setup: false }], legal), { title: "Build a road here", detail: "click to pay", cost: ["Lumber", "Brick"] });
  assert.deepEqual(ghostTip([{ kind: "road", setup: false }], { freeRoads: 2 }), { title: "Place a free road", detail: "click", cost: [] });
  assert.deepEqual(ghostTip([{ kind: "road", setup: true }], legal), { title: "Place your road here", detail: "click", cost: [] });
  assert.deepEqual(ghostTip([{ kind: "settlement", setup: true }], legal), { title: "Place your settlement here", detail: "click", cost: [] });
  assert.deepEqual(ghostTip([{ kind: "settlement", setup: false }], legal),
    { title: "Build a settlement here", detail: "click to pay", cost: ["Lumber", "Brick", "Wool", "Grain"] });
  assert.deepEqual(ghostTip([{ kind: "city" }], legal), { title: "Upgrade to a city", detail: "click to pay", cost: ["Grain", "Grain", "Ore", "Ore", "Ore"] });
  assert.deepEqual(ghostTip([{ kind: "robber", victim: null }], legal), { title: "Move the robber here", detail: "nobody to rob", cost: [] });
  assert.equal(ghostTip([{ kind: "robber", victim: 0 }, { kind: "robber", victim: 2 }], legal).detail, "rob Blue or Green");
  assert.equal(ghostTip([{ kind: "robber", victim: 3 }], legal).detail, "rob Orange");
  // Only a tile without anyone to rob says so
  assert.equal(ghostTip([{ kind: "robber", victim: null }, { kind: "robber", victim: 1 }], legal).detail, "rob Red");
});

test("the network chip hides a room's code by the setting, never a public game's, and only then offers the click", async () => {
  const { networkChipText, chipTogglesCode } = await import("../src/hud.js");
  const { UIState } = await import("../src/input.js");
  const view = { topBar: { network: "Game #K3TSD" } };
  try {
    UIState.hideCode = true;
    UIState.roomPublic = false;
    assert.equal(networkChipText(view), "Game #*****");
    assert.equal(chipTogglesCode(view), true);
    // A public game: the start pages list its code, so the chip shows it and a click changes nothing
    UIState.roomPublic = true;
    assert.equal(networkChipText(view), "Game #K3TSD");
    assert.equal(chipTogglesCode(view), false);
    UIState.hideCode = false;
    UIState.roomPublic = false;
    assert.equal(networkChipText(view), "Game #K3TSD");
    assert.equal(chipTogglesCode(view), true);
    // Without a code there is nothing to hide
    assert.equal(chipTogglesCode({ topBar: { network: "Local game" } }), false);
  } finally {
    UIState.hideCode = false;
    UIState.roomPublic = false;
  }
});

test("the game learns from every room view whether its room is public (main.js, which no test loads, reads it there)", async () => {
  const { readFileSync } = await import("node:fs");
  const main = readFileSync(new URL("../src/main.js", import.meta.url), "utf8");
  const room = main.slice(main.indexOf("    room(view) {"), main.indexOf("    setActive(on) {"));
  assert.ok(room.length > 0, "main.js's room(view) is where it was");
  assert.match(room, /UIState\.roomPublic = view\.public === true;/);
});
