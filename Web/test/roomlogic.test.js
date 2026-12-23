// The page's room rules (roomlogic.js) against the server's: codes as RoomCodes reads them, the guest's secret as RoomHost
// accepts it, names as Room cleans them, and what the lobby offers each member. Run with: npm test (in Web/)

import { test } from "node:test";
import assert from "node:assert/strict";
import { CodeAlphabet, normalizeCode, newSecret, cleanName, lobbyModel, levelLabel, MaxNameLength, discordLink, linkedCode, within, inviteText, seatPresence, presenceKey, presenceText, presenceShort, roomArt, decisionLabels, staleNotice, maskedCode, maskedLink, openGameText, codeHidden, lobbyCode, hostingNotice } from "../src/roomlogic.js";
import { readFileSync } from "node:fs";

test("a hidden code shows as many stars, in the lobby's title and at the end of its link", () => {
  assert.equal(maskedCode("K7QX4", true), "*****");
  assert.equal(maskedCode("K7QX4", false), "K7QX4");
  assert.equal(maskedLink("https://play.lanzenbrecher.de/K7QX4", "K7QX4", true), "https://play.lanzenbrecher.de/*****");
  assert.equal(maskedLink("https://play.lanzenbrecher.de/K7QX4", "K7QX4", false), "https://play.lanzenbrecher.de/K7QX4");
  // A link that doesn't end in the code stays as it is (nothing else of it is a secret)
  assert.equal(maskedLink("https://play.lanzenbrecher.de/", "K7QX4", true), "https://play.lanzenbrecher.de/");
});

test("a public game's code always shows (the start pages list it anyway), the setting hides the others'", () => {
  assert.equal(codeHidden(true, true), false);
  assert.equal(codeHidden(true, false), true);
  assert.equal(codeHidden(false, true), false);
  assert.equal(codeHidden(false, false), false);
  // A room whose view says nothing of it is no public game
  assert.equal(codeHidden(true, undefined), true);
});

test("the lobby's title and link hide the code by the setting with a button to show it, a public game's show it without one", () => {
  const link = "https://play.lanzenbrecher.de/K7QX4";
  assert.deepEqual(lobbyCode({ code: "K7QX4", public: false }, link, true), { title: "Game #*****", link: "https://play.lanzenbrecher.de/*****", toggle: "Show code" });
  assert.deepEqual(lobbyCode({ code: "K7QX4", public: false }, link, false), { title: "Game #K7QX4", link, toggle: "Hide code" });
  assert.deepEqual(lobbyCode({ code: "K7QX4", public: true }, link, true), { title: "Game #K7QX4", link, toggle: null });
  assert.deepEqual(lobbyCode({ code: "K7QX4", public: true }, link, false), { title: "Game #K7QX4", link, toggle: null });
  assert.deepEqual(lobbyCode({ code: "K7QX4" }, link, true), { title: "Game #*****", link: "https://play.lanzenbrecher.de/*****", toggle: "Show code" });
});

test("an open game on the start page reads how many sit, its bots and the players' decision time, never a name", () => {
  assert.equal(openGameText({ code: "K7QX4", seated: 1, bots: "easy", decisionTime: 0 }), "1 of 4 seats taken. Bots: Easy. Decision time for players: No limit.");
  assert.equal(openGameText({ code: "K7QX4", seated: 3, bots: "hard", decisionTime: 60 }), "3 of 4 seats taken. Bots: Hard. Decision time for players: 1 min.");
  assert.equal(openGameText({ code: "K7QX4", seated: 0, bots: "medium", decisionTime: 15 }), "Nobody sits yet. Bots: Medium. Decision time for players: 15 s.");
});

test("the rooms' art lies in the server's img folder, reached through Discord's proxy in the activity", () => {
  assert.deepEqual(roomArt(false), { board: "/img/board.webp", emblem: "/img/emblem.png" });
  assert.deepEqual(roomArt(true), { board: "/.proxy/img/board.webp", emblem: "/.proxy/img/emblem.png" });
});

test("a player the game waits on counts down the decision time, then the bot moves for them", () => {
  const room = { phase: "playing", decisionTime: 30, graces: { turn: 20, game: 60 },
    seats: [{ member: "a", name: "Ada", connected: true, goneFor: null, botPlays: false }, null, { member: "b", name: "Bo", connected: true, goneFor: null, botPlays: false }, null] };
  const at = 1000;
  // Ada's decision began 12.2 s ago: 18 s left (rounded up); Bo isn't waited on; nobody without a limit
  const presence = seatPresence(room, at, [0], at + 12200, { since: at, seconds: 30 });
  assert.deepEqual(presence[0], { name: "Ada", decideIn: 18 });
  assert.equal(presence[2], null);
  assert.equal(presenceText(presence[0]), "Time to decide 0:18");
  assert.equal(presenceShort(presence[0]), "0:18 left");
  const late = seatPresence(room, at, [0], at + 31000, { since: at, seconds: 30 });
  assert.equal(presenceText(late[0]), "Out of time, a bot finishes the turn");
  assert.equal(presenceShort(late[0]), "Out of time");
  assert.deepEqual(seatPresence({ ...room, decisionTime: 0 }, at, [0], at + 12200, { since: at, seconds: 0 }), [null, null, null, null]);
  // Someone who left counts down to the bot as before, whatever the decision time
  const gone = { ...room, seats: [{ member: "a", name: "Ada", connected: false, goneFor: 5, botPlays: false }, null, null, null] };
  assert.deepEqual(seatPresence(gone, at, [0], at, { since: at, seconds: 30 })[0], { name: "Ada", botIn: 15 });
  assert.deepEqual(decisionLabels, [[0, "No limit"], [15, "15 s"], [30, "30 s"], [60, "1 min"], [120, "2 min"]]);
});

test("a room about to close for want of anything happening says so, counting down", () => {
  assert.equal(staleNotice({ closesIn: null }, 0, 0), null);
  assert.equal(staleNotice({ closesIn: 299.2 }, 1000, 1000), "Nothing has happened here for a while. This game closes in 5:00 unless someone keeps it open.");
  assert.equal(staleNotice({ closesIn: 299.2 }, 1000, 1000 + 60000), "Nothing has happened here for a while. This game closes in 4:00 unless someone keeps it open.");
  assert.equal(staleNotice({ closesIn: 3 }, 1000, 1000 + 9000), "Nothing has happened here for a while. This game closes in 0:00 unless someone keeps it open.");
});

test("an admin watching unseen gets the lobby without anything to do in it", () => {
  const room = { code: "K7QX4", phase: "lobby", you: "z", host: "a", unseen: true, paused: false, bots: "easy", botLevels: ["easy"], locked: false,
    seats: [{ member: "a", name: "Ada", connected: true, discord: false }, null, null, null], watchers: [] };
  const model = lobbyModel(room);
  assert.equal(model.unseen, true);
  assert.equal(model.isHost, false);
  assert.equal(model.mySeat, null);
  assert.equal(model.canWatch, false);
  assert.equal(model.canStart, false);
  assert.ok(model.seats.every((s) => !s.canTake && !s.canKick));
  assert.equal(model.status, "You watch unseen. Nobody here sees you.");
  // A member's lobby as before
  assert.equal(lobbyModel({ ...room, unseen: false, you: "b" }).seats[1].canTake, true);
});

test("the alphabet leaves out the lookalikes, as the server's", () => {
  assert.equal(CodeAlphabet, "23456789ABCDEFGHJKMNPQRSTUVWXYZ");
  for (const c of "0O1IL") assert.ok(!CodeAlphabet.includes(c), c);
});

test("codes are read in either case and only from the alphabet", () => {
  const cases = [["K7QX4", "K7QX4"], ["k7qx4", "K7QX4"], [" K7QX4 ", "K7QX4"], ["K7QX", null], ["K7QX44", null], ["K7QX0", null],
    ["K7QXI", null], ["K7-X4", null], ["", null], [null, null], [undefined, null]];
  for (const [text, code] of cases) assert.equal(normalizeCode(text), code, String(text));
});

test("a guest's secret is 32 URL-safe characters from the random bytes", () => {
  const bytes = (n) => Uint8Array.from({ length: n }, (_, i) => (i * 37 + 251) % 256);
  const secret = newSecret(bytes);
  assert.match(secret, /^[A-Za-z0-9_-]{32}$/);
  // The server's rule for a secret
  assert.match(secret, /^[A-Za-z0-9_-]{16,128}$/);
  assert.equal(newSecret(bytes), secret);
  assert.notEqual(newSecret((n) => new Uint8Array(n)), secret);
  // Bytes that give + and / in base64 ("+/v7" for fb fb fb) come out as - and _
  assert.equal(newSecret((n) => new Uint8Array(n).fill(0xfb)), "-_v7".repeat(8));
});

test("names lose control and formatting characters and keep 24 characters", () => {
  assert.equal(cleanName("  Lasse‮\u0007  "), "Lasse");
  assert.equal(cleanName("   "), "");
  assert.equal(cleanName("x".repeat(100)).length, MaxNameLength);
  assert.equal(cleanName(null), "");
  // Characters outside the basic plane count as one, as for the server's 24
  assert.equal([...cleanName("\u{1F600}".repeat(30))].length, MaxNameLength);
});

const room = (over = {}) => ({
  code: "K7QX4", link: "https://play.lanzenbrecher.test/K7QX4", phase: "lobby", you: "a", host: "a", bots: "medium",
  botLevels: ["easy", "medium", "hard"], locked: false, discord: false,
  seats: [{ member: "a", name: "Ada", discord: false, connected: true }, null, { member: "b", name: "Bo", discord: true, connected: false }, null],
  watchers: [{ member: "c", name: "Cy", discord: false, connected: true }],
  ...over,
});

test("the host can start, remove the others and take free seats", () => {
  const m = lobbyModel(room());
  assert.equal(m.isHost, true);
  assert.equal(m.mySeat, 0);
  assert.equal(m.canStart, true);
  assert.equal(m.canWatch, true);
  assert.deepEqual(m.seats.map((s) => s.canTake), [false, true, false, true]);
  assert.deepEqual(m.seats.map((s) => s.canKick), [false, false, true, false]);
  assert.deepEqual(m.seats.map((s) => s.you), [true, false, false, false]);
  assert.deepEqual(m.watchers.map((w) => w.canKick), [true]);
  assert.equal(m.status, "Start when everyone is in. Empty seats get bots.");
});

test("a member who isn't host waits for the host by name and removes nobody", () => {
  const m = lobbyModel(room({ you: "c" }));
  assert.equal(m.isHost, false);
  assert.equal(m.mySeat, null);
  assert.equal(m.canStart, false);
  assert.equal(m.canWatch, false);
  assert.deepEqual(m.seats.map((s) => s.canKick), [false, false, false, false]);
  assert.deepEqual(m.watchers.map((w) => [w.you, w.canKick]), [[true, false]]);
  assert.equal(m.status, "Waiting for Ada to start.");
  // A host who watches is found among the watchers
  assert.equal(lobbyModel(room({ you: "a", host: "c" })).status, "Waiting for Cy to start.");
});

test("nobody seated: no start; during a game: no seats to take and no watching", () => {
  const empty = lobbyModel(room({ seats: [null, null, null, null], watchers: [{ member: "a", name: "Ada", connected: true }] }));
  assert.equal(empty.canStart, false);
  assert.equal(empty.status, "Take a seat to start a game.");
  // A host who watches can't remove themself
  assert.deepEqual(empty.watchers.map((w) => [w.you, w.canKick]), [[true, false]]);
  const playing = lobbyModel(room({ phase: "playing" }));
  assert.equal(playing.canStart, false);
  assert.equal(playing.canWatch, false);
  assert.deepEqual(playing.seats.map((s) => s.canTake), [false, false, false, false]);
  assert.equal(playing.status, "The game is running.");
});

test("bot levels read as words", () => {
  assert.equal(levelLabel("medium"), "Medium");
  assert.equal(levelLabel(""), "");
});

test("a game's Discord link launches the activity with its code, and a launch's code is read as a typed one", () => {
  assert.equal(discordLink("1234567890", "K7QX4"), "https://discord.com/activities/1234567890?custom_id=K7QX4");
  assert.equal(discordLink("1234567890", "k7qx4"), "https://discord.com/activities/1234567890?custom_id=K7QX4");
  assert.equal(discordLink(null, "K7QX4"), null);
  assert.equal(discordLink("12345&x=1", "K7QX4"), null);
  assert.equal(discordLink("1234567890", "K7QX"), null);
  assert.equal(linkedCode("k7qx4"), "K7QX4");
  // Links made in the developer portal carry other ids, and most launches none
  for (const other of ["social012025", "", null, undefined]) assert.equal(linkedCode(other), null);
});

test("while new games are paused nobody can start, and everyone in the lobby reads why", () => {
  for (const you of ["a", "c"]) {
    const m = lobbyModel(room({ you, paused: true }));
    assert.equal(m.canStart, false);
    assert.equal(m.status, "Maintenance mode: no new games for now. Please wait or check back later.");
  }
  // A running game goes on
  assert.equal(lobbyModel(room({ phase: "playing", paused: true })).status, "The game is running.");
});

test("a step of Discord's sign-in ends in time: its value, its own error, or after the time an error naming the step", async () => {
  assert.equal(await within(Promise.resolve(5), 200, "the handshake"), 5);
  await assert.rejects(within(Promise.reject(new Error("refused")), 200, "the handshake"), /^Error: refused$/);
  const never = new Promise(() => {});
  await assert.rejects(within(never, 20, "the handshake"), (error) => error.message.includes("(the handshake)") && error.message.includes("start it again"));
  // A late answer after the time changes nothing
  let late;
  const slow = new Promise((resolve) => { late = resolve; });
  const result = within(slow, 20, "the token");
  await assert.rejects(result, /the token/);
  late(7);
});

test("the invite shared in Discord says whether there are seats free, the table is full or the game runs", () => {
  // room(): seats 1 and 3 taken, two free
  assert.equal(inviteText(room()), "Take a seat at my Lanzenbrecher table! 2 seats free, bots play the rest. (game K7QX4)");
  const oneFree = room({ seats: [{ member: "a" }, { member: "b" }, { member: "c" }, null] });
  assert.equal(inviteText(oneFree), "Take a seat at my Lanzenbrecher table! 1 seat free, bots play the rest. (game K7QX4)");
  const full = room({ seats: [{ member: "a" }, { member: "b" }, { member: "c" }, { member: "d" }] });
  assert.equal(inviteText(full), "Come watch my Lanzenbrecher game (K7QX4), the table is full.");
  assert.equal(inviteText(room({ phase: "playing" })), "Watch my Lanzenbrecher game live (K7QX4).");
});

test("a player who left shows the time until a bot takes their seat, shorter while the game waits on them", () => {
  const view = {
    graces: { turn: 20, game: 60 },
    seats: [{ name: "Ada", connected: true, goneFor: null }, { name: "Bo", connected: false, goneFor: 5 }, null,
      { name: "Cy", connected: false, goneFor: 70 }],
  };
  // The view came 3 seconds ago, the game waits on the first seat
  const now = 10000, received = 7000;
  assert.deepEqual(seatPresence(view, received, [0], now), [null, { name: "Bo", botIn: 52 }, null, { name: "Cy", botIn: 0 }]);
  // Waiting on Bo: the turn's grace
  assert.deepEqual(seatPresence(view, received, [1], now)[1], { name: "Bo", botIn: 12 });
  // Two seats discard after a seven: each the turn's grace, not only the first
  assert.deepEqual(seatPresence(view, received, [0, 1], now)[1], { name: "Bo", botIn: 12 });
  // Past it: the bot plays
  assert.deepEqual(seatPresence(view, 0, [1], 20000)[1], { name: "Bo", botIn: 0 });
  // A bot that took the seat keeps it once the game moved on to another seat, whatever the game's grace says
  const taken = { ...view, seats: [view.seats[0], { ...view.seats[1], goneFor: 22, botPlays: true }, null, view.seats[3]] };
  assert.deepEqual(seatPresence(taken, received, [0], now)[1], { name: "Bo", botIn: 0 });
  assert.equal(presenceText({ name: "Bo", botIn: 52 }), "Left, bot takes over in 0:52");
  assert.equal(presenceText({ name: "Bo", botIn: 75 }), "Left, bot takes over in 1:15");
  assert.equal(presenceText({ name: "Bo", botIn: 65 }), "Left, bot takes over in 1:05");
  assert.equal(presenceText({ name: "Bo", botIn: 0 }), "Bot plays until they return");
  // The phone's narrow seat cards
  assert.equal(presenceShort({ name: "Bo", botIn: 52 }), "Left 0:52");
  assert.equal(presenceShort({ name: "Bo", botIn: 0 }), "Bot plays");
});

test("the network chip hides a room's code behind as many stars, and shows other texts as they are", async () => {
  const { chipText } = await import("../src/roomlogic.js");
  assert.equal(chipText("Game #K3TSD", false), "Game #K3TSD");
  assert.equal(chipText("Game #K3TSD", true), "Game #*****");
  assert.equal(chipText("Watching game #AB2CD", true), "Watching game #*****");
  assert.equal(chipText("Game #AB2", true), "Game #***");
  assert.equal(chipText("Local game", true), "Local game");
});

test("the end screen's way on: in a room the host's back to the lobby, the others wait for it, elsewhere the admin's rematch", async () => {
  const { endChoice } = await import("../src/roomlogic.js");
  assert.deepEqual(endChoice(room({ phase: "playing" })), { label: "Back to the lobby", enabled: true, note: null });
  assert.deepEqual(endChoice(room({ phase: "playing", you: "b" })),
    { label: "Back to the lobby", enabled: false, note: "The host takes everyone back to the lobby." });
  assert.deepEqual(endChoice(null), { label: "Rematch (new map)", enabled: false, note: null });
});

test("the room's button under the board shows once the end screen is closed, and only after a game", async () => {
  const { endBar } = await import("../src/roomlogic.js");
  assert.equal(endBar(true, true), true);
  assert.equal(endBar(true, false), false);
  assert.equal(endBar(false, true), false);
  assert.equal(endBar(false, false), false);
});

test("a guest who hosts a game already is told its code and what closing it does", () => {
  assert.equal(hostingNotice("K7QX4", false), "You already host game #K7QX4. Closing it ends it for everyone in it.");
  assert.equal(hostingNotice("K7QX4", true), "You already host game #*****. Closing it ends it for everyone in it.");
});

test("the start page takes the hosted game's code from the refusal and offers to close it or go back to it", () => {
  const rooms = readFileSync(new URL("../src/rooms.js", import.meta.url), "utf8");
  assert.match(rooms, /hosting = normalizeCode\(data\.hosting \?\? ""\) \?\? null;/);
  assert.match(rooms, /back\(reason \?\? "The server can't be reached right now\.", hosting\)/);
  assert.match(rooms, /create: true, replace: hosting,/);
  assert.match(rooms, /room: hosting, name: takeName\(name\)/);
  assert.match(rooms, /hosting \? hostingNotice\(hosting, UIState\.hideCode\) : message/);
});

test("a countdown's key changes with what the seat panels show of it, and only then", () => {
  const room = { graces: { turn: 20, game: 60 }, seats: [{ name: "Ada", connected: true }, { name: "Bo", connected: false, goneFor: 3 }, null, { name: "Cy", connected: true }] };
  const at = (ms, waiting = [0]) => presenceKey(seatPresence(room, 0, waiting, ms, { since: 0, seconds: 30 }));
  assert.equal(at(100), at(900));
  assert.notEqual(at(900), at(1100));
  // Another seat with the same time left, and the same number as a decision's time or as the bot's start
  assert.notEqual(at(100, [0]), at(100, [3]));
  assert.notEqual(presenceKey([{ name: "Ada", decideIn: 5 }]), presenceKey([{ name: "Ada", botIn: 5 }]));
  assert.notEqual(presenceKey([{ name: "Ada", botIn: 0 }, null]), presenceKey([null, { name: "Ada", botIn: 0 }]));
  // Outside a room's game, and with nobody to wait for
  assert.equal(presenceKey(null), "");
  assert.equal(presenceKey([null, null, null, null]), presenceKey([null, null, null, null]));
});
