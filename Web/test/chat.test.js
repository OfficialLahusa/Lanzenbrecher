// The room's chat on the page (chat.js): the lines kept, each line's name and colors, the chat as the log's second tab
// (where it sits in CSS pixels, when each tab is marked for what came while the other was shown), and when Enter opens it.
// Run with: npm test

import { test } from "node:test";
import assert from "node:assert/strict";
import { mergeLines, chatRow, MaxLines, opensChat, rectToCss, Tabs } from "../src/chat.js";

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

test("the chat sits where the log panel's body is, in CSS pixels", () => {
  // The log's body at the client's size (scale 1, density 1), and the same at 1.25 on a screen of density 2
  assert.deepEqual(rectToCss({ x: 1516, y: 74, w: 356, h: 464, scale: 1 }, 1), { left: 1516, top: 74, width: 356, height: 464, scale: 1 });
  assert.deepEqual(rectToCss({ x: 100, y: 40, w: 200, h: 80, scale: 2.5 }, 2), { left: 125, top: 50, width: 250, height: 100, scale: 1.25 });
});

test("the tab not shown is marked for what came: chat lines counted, new log lines as a dot, both cleared when shown", () => {
  let tabs = Tabs.initial();
  assert.deepEqual(tabs, { active: "log", chatUnread: 0, logUnread: false });
  // Chat lines while the log shows: counted; the log's own lines while it shows: nothing to mark
  tabs = Tabs.chatLines(tabs, 2, true);
  tabs = Tabs.logLines(tabs, 3);
  assert.deepEqual(tabs, { active: "log", chatUnread: 2, logUnread: false });
  // Over to the chat: its count goes, log lines now mark the log tab
  tabs = Tabs.show(tabs, "chat");
  assert.equal(tabs.chatUnread, 0);
  // A view without new log lines marks nothing
  assert.equal(Tabs.logLines(tabs, 0).logUnread, false);
  tabs = Tabs.logLines(tabs, 1);
  tabs = Tabs.chatLines(tabs, 1, true);
  assert.deepEqual(tabs, { active: "chat", chatUnread: 0, logUnread: true });
  // Enter on the chat tab shows it again: the log's dot stays
  assert.equal(Tabs.show(tabs, "chat").logUnread, true);
  // On the chat tab but with the phone's sheet closed, lines aren't seen either
  tabs = Tabs.chatLines(tabs, 4, false);
  assert.equal(tabs.chatUnread, 4);
  tabs = Tabs.show(tabs, "log");
  assert.deepEqual(tabs, { active: "log", chatUnread: 4, logUnread: false });
  // The recent lines a page gets when it comes in aren't news
  assert.equal(Tabs.chatLines(Tabs.initial(), 0, true).chatUnread, 0);
});

test("Enter opens the chat unless something else takes the keys", () => {
  assert.equal(opensChat({ key: "Enter" }, { typing: false, menu: false, dialog: false }), true);
  assert.equal(opensChat({ key: "Enter" }, { typing: true, menu: false, dialog: false }), false);
  assert.equal(opensChat({ key: "Enter" }, { typing: false, menu: true, dialog: false }), false);
  assert.equal(opensChat({ key: "Enter" }, { typing: false, menu: false, dialog: true }), false);
  assert.equal(opensChat({ key: "Enter", repeat: true }, { typing: false, menu: false, dialog: false }), false);
  assert.equal(opensChat({ key: "a" }, { typing: false, menu: false, dialog: false }), false);
});
