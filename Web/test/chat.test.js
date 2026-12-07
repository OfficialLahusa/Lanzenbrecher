// The room's chat on the page (chat.js): the lines kept, each line's name and colors, where the chat goes in each layout
// (the left column between the seats and the hand at the client's size, a button on a phone or a low window), and when
// Enter opens it. Run with: npm test

import { test } from "node:test";
import assert from "node:assert/strict";
import { mergeLines, chatRow, chatPlacement, MaxLines, opensChat, isFresh } from "../src/chat.js";

const line = (text, extra = {}) => ({ kind: "player", member: "m1", name: "Ada", seat: 0, text, at: "2026-12-08T01:00:00Z", ...extra });

test("new lines come after the old ones, and only the last ones stay", () => {
  assert.deepEqual(mergeLines([line("a")], [line("b"), line("c")]).map((l) => l.text), ["a", "b", "c"]);
  const many = Array.from({ length: MaxLines + 5 }, (_, i) => line(`l${i}`));
  const kept = mergeLines([], many);
  assert.equal(kept.length, MaxLines);
  assert.equal(kept[0].text, "l5");
  assert.equal(kept.at(-1).text, `l${MaxLines + 4}`);
});

test("a player's line is in their seat's color, a watcher's muted, the server's in gold with its own mark", () => {
  assert.deepEqual(chatRow(line("hi")), { name: "Ada", nameColor: "rgb(111, 140, 255)", text: "hi", announcement: false });
  assert.equal(chatRow(line("hi", { seat: 3 })).nameColor, "rgb(254, 168, 1)");
  assert.equal(chatRow(line("hi", { seat: null })).nameColor, "rgb(159, 176, 216)");
  assert.deepEqual(chatRow({ kind: "announcement", member: null, name: "Server", seat: null, text: "Restart at 2:00", at: "" }),
    { name: "Server", nameColor: "rgb(255, 226, 122)", text: "Restart at 2:00", announcement: true });
});

test("at the client's size the chat fills the left column between the seat panels and the hand", () => {
  // 1920x1080 at scale 1: the seats end at 588, the hand starts at 866
  const p = chatPlacement({ layout: "desktop", uiScale: 1, display: [1920, 1080] }, 1);
  assert.deepEqual(p, { mode: "panel", left: 20, top: 600, width: 380, height: 254, scale: 1 });
  // A window at twice the density: the same place in CSS pixels
  assert.deepEqual(chatPlacement({ layout: "desktop", uiScale: 2, display: [3840, 2160] }, 2), p);
  // 2560x1369 at 1.25: the HUD's units are 1.25 device pixels
  const big = chatPlacement({ layout: "desktop", uiScale: 1.25, display: [2560, 1369] }, 1);
  assert.equal(big.mode, "panel");
  assert.equal(big.left, 25);
  assert.equal(big.top, 750);
  assert.equal(big.width, 475);
  assert.equal(big.height, Math.round((1369 / 1.25 - 826) * 1.25));
});

test("where the column is too short, a phone's layouts and a low window get a button instead", () => {
  const low = chatPlacement({ layout: "desktop", uiScale: 1, display: [1600, 900] }, 1);
  assert.equal(low.mode, "button");
  assert.equal(low.left, 20);
  assert.equal(low.top, 600);
  assert.equal(chatPlacement({ layout: "mobile", uiScale: 2, display: [1170, 2532], insets: { top: 20, right: 0, bottom: 0, left: 0 } }, 3).mode, "button");
  assert.equal(chatPlacement({ layout: "wide", uiScale: 2, display: [2532, 1170], insets: { top: 0, right: 0, bottom: 0, left: 0 } }, 3).mode, "button");
});

test("Enter opens the chat unless something else takes the keys", () => {
  assert.equal(opensChat({ key: "Enter" }, { typing: false, menu: false, dialog: false }), true);
  assert.equal(opensChat({ key: "Enter" }, { typing: true, menu: false, dialog: false }), false);
  assert.equal(opensChat({ key: "Enter" }, { typing: false, menu: true, dialog: false }), false);
  assert.equal(opensChat({ key: "Enter" }, { typing: false, menu: false, dialog: true }), false);
  assert.equal(opensChat({ key: "Enter", repeat: true }, { typing: false, menu: false, dialog: false }), false);
  assert.equal(opensChat({ key: "a" }, { typing: false, menu: false, dialog: false }), false);
});

test("only a fresh announcement shows over the screen, not one among the recent lines of a page that comes in", () => {
  const now = Date.parse("2026-12-08T02:00:00Z");
  assert.equal(isFresh({ at: "2026-12-08T01:59:50Z" }, now), true);
  assert.equal(isFresh({ at: "2026-12-08T01:59:40Z" }, now), false);
});
