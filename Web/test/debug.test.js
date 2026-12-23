// The page's switches for tests and comparisons (debug.js): only on this computer's own server or where the server turns
// them on, never through a room's link on the public address. Run with: npm test (in Web/)

import { test } from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { debugSwitches, roomAddress } from "../src/debug.js";

// A page's location as the browser gives it
const at = (href) => {
  const url = new URL(href);
  return { href: url.href, origin: url.origin, hostname: url.hostname, search: url.search, pathname: url.pathname };
};

test("a room's link on the public address carries no switch, whatever it asks for", () => {
  const link = at("https://play.lanzenbrecher.de/K7QX4?selftest&view=https://evil.example/v.json&live&res=https://evil.example/res&ss=64&mobile=10,10");
  const off = debugSwitches(link, {});
  assert.equal(off.allowed, false);
  assert.deepEqual([off.selftest, off.view, off.live, off.res, off.ss, off.mobile, off.window], [null, null, false, null, null, null, null]);
  // Nor in Discord's frame, nor with a config that doesn't say true
  assert.equal(debugSwitches(at("https://123.discordsays.com/?frame_id=1&selftest"), {}).selftest, null);
  assert.equal(debugSwitches(link, { debug: "true" }).allowed, false);
  assert.equal(debugSwitches(link, { debug: 1 }).allowed, false);
});

test("on this computer and on a test server that turns them on, the switches work", () => {
  for (const href of ["http://localhost:8776/?selftest", "http://127.0.0.1:17200/K7QX4?selftest", "http://[::1]:8776/?selftest"]) {
    const on = debugSwitches(at(href), {});
    assert.equal(on.allowed, true, href);
    assert.equal(on.selftest, "mouse", href);
  }
  assert.equal(debugSwitches(at("http://localhost/?selftest=touch"), {}).selftest, "touch");
  // A name that only starts like localhost is someone else's
  assert.equal(debugSwitches(at("http://localhost.evil.example/?selftest"), {}).allowed, false);
  assert.equal(debugSwitches(at("http://127.0.0.1.nip.io/?selftest"), {}).allowed, false);
  // A test server on the LAN with its configuration's switch
  const lan = debugSwitches(at("http://192.168.178.136:17099/?selftest&ss=2"), { debug: true });
  assert.equal(lan.allowed, true);
  assert.equal(lan.selftest, "mouse");
  assert.equal(lan.ss, 2);
  assert.equal(debugSwitches(at("http://192.168.178.136:17099/?selftest"), {}).allowed, false);
});

test("a view and the resources come from the page's own origin only", () => {
  const page = "http://localhost:8776/";
  assert.equal(debugSwitches(at(`${page}?view=ref/hud.json`), {}).view, "http://localhost:8776/ref/hud.json");
  assert.equal(debugSwitches(at(`${page}?view=/ref/hud.json&live`), {}).live, true);
  assert.equal(debugSwitches(at(`${page}?res=/res`), {}).res, "http://localhost:8776/res");
  for (const elsewhere of ["https://evil.example/v.json", "//evil.example/v.json", "http://localhost:8777/v.json", "javascript:alert(1)", "data:application/json,{}"]) {
    const off = debugSwitches(at(`${page}?view=${encodeURIComponent(elsewhere)}&res=${encodeURIComponent(elsewhere)}`), {});
    assert.equal(off.view, null, elsewhere);
    assert.equal(off.res, null, elsewhere);
  }
  // Without a view there is nothing live
  assert.equal(debugSwitches(at(`${page}?live`), {}).live, false);
});

test("the supersampling stays between 1 and 4, a size is two or three numbers", () => {
  const ss = (value) => debugSwitches(at(`http://localhost/?ss=${value}`), {}).ss;
  assert.equal(ss("1"), 1);
  assert.equal(ss("4"), 4);
  assert.equal(ss("2.5"), 2.5);
  assert.equal(ss("64"), 4);
  assert.equal(ss("0"), 1);
  assert.equal(ss("-3"), 1);
  assert.equal(ss("abc"), null);
  assert.equal(ss(""), null);
  assert.equal(debugSwitches(at("http://localhost/"), {}).ss, null);
  const sizes = (query) => debugSwitches(at(`http://localhost/?${query}`), {});
  assert.deepEqual(sizes("mobile=1170,2532").mobile, [1170, 2532]);
  assert.deepEqual(sizes("window=2560,1369,1.25").window, [2560, 1369, 1.25]);
  assert.deepEqual(sizes("window=1920,1080").window, [1920, 1080]);
  assert.equal(sizes("mobile=1170").mobile, null);
  assert.equal(sizes("mobile=a,b").mobile, null);
  assert.equal(sizes("mobile=0,2532").mobile, null);
  assert.equal(sizes("window=1,2,3,4").window, null);
});

test("?perf shows the frame counts only where the other switches work", () => {
  assert.equal(debugSwitches(at("http://localhost:8776/K7QX4?perf"), {}).perf, true);
  assert.equal(debugSwitches(at("http://192.168.178.136:17099/K7QX4?perf"), { debug: true }).perf, true);
  assert.equal(debugSwitches(at("http://localhost:8776/K7QX4"), {}).perf, false);
  assert.equal(debugSwitches(at("https://play.lanzenbrecher.de/K7QX4?perf"), {}).perf, false);
  assert.equal(debugSwitches(at("http://192.168.178.136:17099/K7QX4?perf"), {}).perf, false);
});

test("joining a room leaves its link with nothing but its own flag in the address", () => {
  assert.equal(roomAddress("K7QX4", {}), "/K7QX4");
  assert.equal(roomAddress("K7QX4", { watch: true }), "/K7QX4?watch");
  assert.equal(roomAddress("K7QX4", { ticket: "t", watch: true }), "/K7QX4?unseen");
});

test("the page reads its switches only through debug.js and puts the room's address as roomAddress says", () => {
  const main = readFileSync(new URL("../src/main.js", import.meta.url), "utf8");
  const rooms = readFileSync(new URL("../src/rooms.js", import.meta.url), "utf8");
  for (const name of ["selftest", "view", "live", "res", "ss", "mobile", "window", "perf"])
    assert.doesNotMatch(main, new RegExp(`params\\.(get|has)\\("${name}"\\)|search\\)\\.(get|has)\\("${name}"\\)`), name);
  assert.match(main, /debugSwitches\(location, /);
  assert.match(rooms, /roomAddress\(data\.code, /);
  // Any query other than the room's own flag goes from the address once the room is joined
  assert.match(rooms, /location\.pathname \+ location\.search !== address/);
});
