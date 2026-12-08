// The admins' list of past games (adminlogic.js): a game's length, its seats with who played them while the log keeps the
// names, its result, how it ended, the save file's name and the moves' lines as the page shows them. Run with: npm test

import { test } from "node:test";
import assert from "node:assert/strict";
import { duration, seatLabels, resultText, endLabel, saveFileName, logRows, cssColor, serverText } from "../src/adminlogic.js";

const game = {
  id: "20261208-001234-abcd", started: "2026-12-08T00:12:34.0000000Z", updated: "2026-12-08T00:55:04.0000000Z",
  ended: "2026-12-08T00:55:04.0000000Z", end: "finished", live: false, seats: ["Human", "MCTS Easy", "Human", "MCTS Easy"],
  bots: "MCTS Easy", rounds: 41, points: [3, 4, 10, 5], winner: 2, moves: 912, room: "K7QX4",
  players: [{ seat: 0, name: "Ada", discord: false }, { seat: 2, name: "Bo", discord: true }],
};

test("a game lasts from its start to its end, or to now while it runs", () => {
  assert.equal(duration(game), "42 min");
  const running = { ...game, ended: null, end: "running", live: true };
  assert.equal(duration(running, Date.parse("2026-12-08T01:17:40Z")), "1 h 05 min");
  assert.equal(duration({ ...game, ended: "2026-12-08T00:13:00Z" }), "under 1 min");
  // A game that went down with the server lasted until its last save
  assert.equal(duration({ ...game, end: "interrupted", ended: null }), "42 min");
});

test("each seat reads as its player while the log keeps the names, otherwise as what played it", () => {
  assert.deepEqual(seatLabels(game), [
    { seat: 0, color: "Blue", who: "Ada", discord: false },
    { seat: 1, color: "Red", who: "MCTS Easy", discord: false },
    { seat: 2, color: "Green", who: "Bo", discord: true },
    { seat: 3, color: "Orange", who: "MCTS Easy", discord: false },
  ]);
  const anonymous = { ...game, players: null, room: null };
  assert.deepEqual(seatLabels(anonymous).map((s) => s.who), ["Player", "MCTS Easy", "Player", "MCTS Easy"]);
  assert.ok(seatLabels(anonymous).every((s) => s.discord === false));
});

test("the result names the winner with their points and the rounds, a game without one its points so far", () => {
  assert.equal(resultText(game), "Green won with 10 in 41 rounds");
  assert.equal(resultText({ ...game, winner: 0, points: [10, 2, 2, 2], rounds: 1 }), "Blue won with 10 in 1 round");
  assert.equal(resultText({ ...game, winner: null, points: [2, 2, 3, 2], rounds: 5, end: "running" }), "Round 5, points 2, 2, 3, 2");
});

test("how a game ended, in words", () => {
  assert.equal(endLabel(game), "Finished");
  assert.equal(endLabel({ ...game, end: "running", live: true }), "Running");
  assert.equal(endLabel({ ...game, end: "abandoned" }), "Left before the end");
  assert.equal(endLabel({ ...game, end: "admin" }), "Closed by an admin");
  assert.equal(endLabel({ ...game, end: "stopped" }), "Server stopped");
  assert.equal(endLabel({ ...game, end: "interrupted" }), "Server went down");
  assert.equal(endLabel({ ...game, end: "something new" }), "something new");
});

test("the save file is named as the server names it", () => {
  assert.equal(saveFileName(game.id), "lanzenbrecher-20261208-001234-abcd.yaml");
});

test("the moves' lines: a round header as a heading, a sentence as its colored parts, separators left out", () => {
  const lines = [
    { separator: true },
    { wrapped: "Round 0", color: [201, 214, 245, 255] },
    { separator: true },
    { segments: [["Blue", [111, 140, 255, 255]], [" placed a settlement", [201, 214, 245, 255]]] },
    { wrapped: "Could not rebuild the log of this game: boom", color: [255, 0, 0, 255] },
  ];
  assert.deepEqual(logRows(lines), [
    { heading: true, parts: [["Round 0", "rgba(201, 214, 245, 1)"]] },
    { heading: false, parts: [["Blue", "rgba(111, 140, 255, 1)"], [" placed a settlement", "rgba(201, 214, 245, 1)"]] },
    { heading: false, parts: [["Could not rebuild the log of this game: boom", "rgba(255, 0, 0, 1)"]] },
  ]);
  assert.equal(cssColor([10, 20, 30, 51]), "rgba(10, 20, 30, 0.2)");
  assert.equal(cssColor(undefined), "inherit");
});

test("the server process in a line: memory, the GC's heap and its committed memory, uptime", () => {
  assert.equal(serverText({ memoryMB: 3172, gcHeapMB: 812, gcCommittedMB: 2048, uptimeMinutes: 164 }), "3.1 GB in use (GC heap 812 MB, 2.0 GB committed), up 2 h 44 min");
  assert.equal(serverText({ memoryMB: 380, gcHeapMB: 40, gcCommittedMB: 120, uptimeMinutes: 5 }), "380 MB in use (GC heap 40 MB, 120 MB committed), up 5 min");
  // And the .NET it runs on, where the server says
  assert.equal(serverText({ memoryMB: 380, gcHeapMB: 40, gcCommittedMB: 120, uptimeMinutes: 5, runtime: "10.0.15" }), "380 MB in use (GC heap 40 MB, 120 MB committed), up 5 min, .NET 10.0.15");
});
